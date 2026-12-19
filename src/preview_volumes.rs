// Copyright 2026 克里斯提亚娜
//! Light-volume accumulation is in world space, independent of camera movement.
use crate::buffer::Buffer;
use crate::compute_shader::ComputeShader;
use crate::preview::PreviewLighting;
use crate::sh::SHProbeL2;
use crate::shader::{
    PreviewPushConstants, RayTracingData, ShaderBindings, ShaderName, load_compute_shader,
    update_compute_shader,
};
use crate::vulkan_context::VulkanContext;
use crate::{Glim, adjust_light_probes, as_bytes};
use ash::vk::{self, Handle};

#[repr(C)]
struct Push {
    rt: RayTracingData,
    sample_index: u32,
    sample_count: u32,
    light_count: u32,
    bounce_count: u32,
    lights: vk::DeviceAddress,
    probes: vk::DeviceAddress,
    lighting: PreviewLighting,
    count: u32,
    batch: u32,
    padding: [u32; 3],
}
const _: () = assert!(size_of::<Push>() == 112 && size_of::<SHProbeL2>() == 160);

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct VolumeInfo {
    pub sequence: u64,
    pub count: u32,
    pub samples: u32,
}

pub struct Volumes {
    grid: Buffer,
    shader: ComputeShader,
    state: Option<(PreviewLighting, u32)>,
    pub info: VolumeInfo,
}

impl Volumes {
    pub fn new() -> Self {
        Self {
            grid: Buffer::null(),
            shader: ComputeShader::null(),
            state: None,
            info: VolumeInfo::default(),
        }
    }

    pub fn bytes(&self) -> u64 {
        self.info.count as u64 * size_of::<SHProbeL2>() as u64
    }

    pub fn invalidate(&mut self) {
        self.info.samples = 0;
    }

    pub fn initialize(&mut self, app: &Glim) {
        if app.probes.is_empty() || app.probes.len() > 8192 || app.config.probe_samples == 0 {
            return;
        }
        let bindings = ShaderBindings {
            tlas: app.tlas.acceleration_structure,
            albedos: &app.albedo_array.views(),
            emissions: &app.emission_array.views(),
            cookies: &app.cookie_array.views(),
            alphas: &app.alphas_array.views(),
            skybox: app.skybox.view(),
            skybox_sampler: app.skybox.sampler(),
            linear_sampler: app.linear_sampler,
            ..Default::default()
        };
        let count = app.probes.len() as u32;
        self.grid = Buffer::new(
            &app.vk,
            "Live light volume".into(),
            &app.probes,
            vk::BufferUsageFlags::TRANSFER_DST
                | vk::BufferUsageFlags::TRANSFER_SRC
                | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        );
        adjust_light_probes(app, &bindings, &self.grid, count, count.div_ceil(64));
        self.shader = load_compute_shader(
            &app.vk,
            ShaderName::PreviewVolume,
            &app.constants,
            &bindings,
            size_of::<Push>(),
        );
        update_compute_shader(&app.vk, &self.shader, &bindings);
        self.info.count = count;
    }

    pub fn record(
        &mut self,
        app: &Glim,
        cmd: vk::CommandBuffer,
        camera: &PreviewPushConstants,
    ) -> bool {
        let count = self.info.count;
        if count == 0 {
            return false;
        }
        let state = Some((camera.lighting, camera.bounce_count));
        if self.state != state {
            self.state = state;
            self.invalidate();
        }
        let sample_count = app.config.probe_samples;
        if self.info.samples >= sample_count {
            return false;
        }
        let batch = (16384 / count)
            .clamp(1, 16)
            .min(sample_count - self.info.samples);
        let push = Push {
            rt: app.rt_data(),
            sample_index: self.info.samples,
            sample_count,
            light_count: camera.light_count,
            bounce_count: camera.bounce_count,
            lights: camera.lights,
            probes: self.grid.gpu_address,
            lighting: camera.lighting,
            count,
            batch,
            padding: [0; 3],
        };
        let device = &app.vk.device;
        let shader = &self.shader;
        let compute = vk::PipelineStageFlags::COMPUTE_SHADER;
        let transfer = vk::PipelineStageFlags::TRANSFER;
        let barrier = vk::BufferMemoryBarrier::default()
            .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .buffer(self.grid.buffer)
            .size(vk::WHOLE_SIZE);
        unsafe {
            device.cmd_pipeline_barrier(
                cmd,
                compute | transfer,
                compute,
                vk::DependencyFlags::empty(),
                &[],
                &[barrier
                    .src_access_mask(
                        vk::AccessFlags::SHADER_WRITE
                            | vk::AccessFlags::TRANSFER_READ
                            | vk::AccessFlags::TRANSFER_WRITE,
                    )
                    .dst_access_mask(vk::AccessFlags::SHADER_READ | vk::AccessFlags::SHADER_WRITE)],
                &[],
            );
            let bind = vk::PipelineBindPoint::COMPUTE;
            device.cmd_bind_pipeline(cmd, bind, shader.pipeline);
            device.cmd_bind_descriptor_sets(
                cmd,
                bind,
                shader.pipeline_layout,
                0,
                &[shader.descriptor_set],
                &[],
            );
            device.cmd_push_constants(
                cmd,
                shader.pipeline_layout,
                vk::ShaderStageFlags::COMPUTE,
                0,
                as_bytes(&push),
            );
            device.cmd_dispatch(cmd, count.div_ceil(64), 1, 1);
            device.cmd_pipeline_barrier(
                cmd,
                compute,
                transfer,
                vk::DependencyFlags::empty(),
                &[],
                &[barrier
                    .src_access_mask(vk::AccessFlags::SHADER_WRITE)
                    .dst_access_mask(vk::AccessFlags::TRANSFER_READ)],
                &[],
            );
        }
        self.info.samples += batch;
        self.info.sequence += 1;
        true
    }

    pub fn copy(&self, vk: &VulkanContext, cmd: vk::CommandBuffer, dst: vk::Buffer, offset: u64) {
        if self.info.samples > 0 {
            let region = vk::BufferCopy::default()
                .dst_offset(offset)
                .size(self.bytes());
            unsafe {
                vk.device
                    .cmd_copy_buffer(cmd, self.grid.buffer, dst, &[region])
            };
        }
    }

    pub fn destroy(&mut self, vk: &VulkanContext) {
        if !self.grid.buffer.is_null() {
            self.grid.destroy(vk);
        }
        if !self.shader.pipeline.is_null() {
            self.shader.destroy(vk);
        }
    }
}
