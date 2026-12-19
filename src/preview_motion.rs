// Copyright 2026 克里斯提亚娜
//! Affine mesh edits share the preview sample's command buffer and revision.
use super::{AccelerationStructureType, Vertex, VulkanAs, encode_normal_octahedron};
use crate::{Glim, vulkan_context::VulkanContext};
use ash::vk;
use glam::Mat4;
use std::collections::BTreeMap;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Motion {
    pub first: u32,
    pub count: u32,
    pub delta: [f32; 16],
}
pub type Changes = BTreeMap<u32, Motion>;

impl VulkanAs {
    fn record_pose(&self, ctx: &VulkanContext, cmd: vk::CommandBuffer) {
        let Some(plan) = &self.live else { return };
        let top = plan.instances.is_some();
        // Keep the tiny top-level build. Only refit the touched triangle
        // structures, whose vertex/index ranges stay fixed for this session.
        let mut info = vk::AccelerationStructureBuildGeometryInfoKHR::default()
            .ty(if top { vk::AccelerationStructureTypeKHR::TOP_LEVEL }
                else { vk::AccelerationStructureTypeKHR::BOTTOM_LEVEL })
            .flags(if top { vk::BuildAccelerationStructureFlagsKHR::PREFER_FAST_TRACE }
                else { vk::BuildAccelerationStructureFlagsKHR::PREFER_FAST_BUILD })
            .mode(vk::BuildAccelerationStructureModeKHR::BUILD)
            .dst_acceleration_structure(self.acceleration_structure)
            .scratch_data(vk::DeviceOrHostAddressKHR { device_address: plan.scratch.2 })
            .geometries(&plan.geometries);
        if !top {
            info.flags |= vk::BuildAccelerationStructureFlagsKHR::ALLOW_UPDATE;
            info.mode = vk::BuildAccelerationStructureModeKHR::UPDATE;
            info.src_acceleration_structure = self.acceleration_structure;
        }
        unsafe {
            ctx.as_device.as_ref().unwrap().cmd_build_acceleration_structures(cmd, &[info], &[&plan.ranges]);
        }
    }
}

pub fn record(app: &Glim, cmd: vk::CommandBuffer, changes: &Changes) {
    let mesh = &app.gpu_mesh;
    let AccelerationStructureType::RayQuery(blases) = &mesh.acceleration_structure else { return };
    let device = &app.vk.device;
    let build = vk::PipelineStageFlags::ACCELERATION_STRUCTURE_BUILD_KHR;
    let compute = vk::PipelineStageFlags::COMPUTE_SHADER;
    let transfer = vk::PipelineStageFlags::TRANSFER;
    let read = vk::AccessFlags::ACCELERATION_STRUCTURE_READ_KHR;
    let write = vk::AccessFlags::ACCELERATION_STRUCTURE_WRITE_KHR;
    let sync = |src, dst, from, to| unsafe {
        let barrier = vk::MemoryBarrier::default().src_access_mask(from).dst_access_mask(to);
        device.cmd_pipeline_barrier(cmd, src, dst, vk::DependencyFlags::empty(), &[barrier], &[], &[]);
    };
    sync(build | compute | transfer, transfer | build,
        read | write | vk::AccessFlags::SHADER_READ | vk::AccessFlags::TRANSFER_WRITE,
        vk::AccessFlags::TRANSFER_WRITE | write | read);

    // The immutable, originally exported stream avoids rounding drift on repeated edits.
    // Work in renderer space; Unity and the native scene have opposite Z axes.
    let mut touched = [false; 2];
    let split = app.meshes[0].vertices.len() + app.meshes[1].vertices.len();
    const { assert!(size_of::<Vertex>() == 32 && size_of::<Motion>() == 72); }
    let mut temp = Vec::with_capacity(2048);
    for edit in changes.values() {
        let start = edit.first as usize;
        let end = start + edit.count as usize;
        let source = &mesh.merged_mesh.vertices[start..end];
        touched[0] |= start < split;
        touched[1] |= end > split;
        let delta = Mat4::from_cols_array(&edit.delta);
        let linear = glam::Mat3::from_mat4(delta);
        let normal_matrix = (linear != glam::Mat3::IDENTITY).then(|| linear.inverse().transpose());
        let mut offset = (start * size_of::<Vertex>()) as u64;
        for chunk in source.chunks(2048) {
            temp.clear();
            for &original in chunk {
                let mut v = original;
                v.position = delta.transform_point3(original.position);
                if let Some(normals) = normal_matrix {
                    let n = (normals * original.decode_normal()).normalize_or_zero();
                    v.normal_octahedron = encode_normal_octahedron(n);
                }
                temp.push(v);
            }
            let len = size_of_val(temp.as_slice());
            unsafe {
                let bytes = std::slice::from_raw_parts(temp.as_ptr().cast::<u8>(), len);
                device.cmd_update_buffer(cmd, mesh.vertex_buffer.buffer, offset, bytes);
            }
            offset += len as u64;
        }
    }
    sync(transfer, build | compute, vk::AccessFlags::TRANSFER_WRITE, vk::AccessFlags::SHADER_READ);
    for (blas, changed) in blases.iter().zip(touched) {
        if changed { blas.record_pose(&app.vk, cmd); }
    }
    sync(build, build, write, read);
    app.tlas.record_pose(&app.vk, cmd);
    sync(build, compute, write, read);
}
