// Copyright 2026 克里斯提亚娜
//! Camera-independent reflection probes. One immutable probe layout per preview.
//! Each output slot contains both the camera and its matching probe faces.
use crate::buffer::Buffer;
use crate::compute_shader::ComputeShader;
use crate::preview::PreviewLighting;
use crate::shader::{
    PreviewPushConstants, RayTracingData, ShaderBindings, ShaderName, load_compute_shader,
    update_compute_shader,
};
use crate::vulkan_context::VulkanContext;
use crate::{Glim, as_bytes};
use ash::vk::{self, Handle};

pub const MAX_PROBES: usize = 6;
// A single high resolution probe still costs less than the existing six-probe cap.
const SHARP_PROBE: u32 = 4;
const MAX_SAMPLES: u32 = 256;
const DETAIL_PROBE: u32 = 8;
// In units of a 64px RGBA16F cube: base (1), float history (2),
// fine output (16) and sixteen RGB+count float accumulators (32).
const FINE_START: u64 = 3;
const FINE_STRIDE: u64 = 16;
const FINE_STORAGE: u64 = FINE_START + FINE_STRIDE * 3;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Probe {
    pub origin: [f32; 3],
    pub near: f32,
    pub background: [f32; 3],
    pub far: f32,
    pub flags: u32,
}

#[repr(C)]
struct ProbePush {
    rt: RayTracingData,
    sampling: u32,
    light_count: u32,
    materials: vk::DeviceAddress,
    lights: vk::DeviceAddress,
    pixels: vk::DeviceAddress,
    lighting: PreviewLighting,
    flags: u32,
    origin: [f32; 3],
    near: f32,
    background: [f32; 3],
    far: f32,
}

const _: () = assert!(size_of::<ProbePush>() == 128 && size_of::<Probe>() == 36);

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct ReflectionInfo {
    pub sequence: u64,
    pub count: u32,
    pub side: u32,
    pub samples: u32,
}

pub struct Reflections {
    probes: Vec<Probe>,
    base_side: u32,
    detail: bool,
    pixels: Buffer,
    shader: ComputeShader,
    state: Option<(PreviewLighting, u32, u32)>,
    pub info: ReflectionInfo,
}

impl Reflections {
    pub fn new() -> Self {
        Self {
            probes: Vec::new(),
            base_side: 0,
            detail: false,
            pixels: Buffer::null(),
            shader: ComputeShader::null(),
            state: None,
            info: ReflectionInfo::default(),
        }
    }

    pub fn configure(&mut self, probes: Vec<Probe>) {
        debug_assert!(self.probes.is_empty());
        self.detail = probes.len() > 1 && probes.iter().all(|p| p.flags & DETAIL_PROBE != 0);
        self.base_side = if probes.len() == 1 && probes[0].flags & SHARP_PROBE != 0 {
            128
        } else {
            64
        };
        self.info.side = self.base_side;
        self.probes = probes;
    }

    pub fn invalidate(&mut self) {
        self.info.side = self.base_side;
        self.info.samples = 0;
    }

    pub fn bytes(&self) -> u64 {
        self.base_bytes() * if self.detail { FINE_STRIDE } else { 1 }
    }

    fn base_bytes(&self) -> u64 {
        self.probes.len() as u64 * self.probe_bytes()
    }

    // Volumes follow the published faces. The metal slot reserves capacity
    // for the largest publication, independent of the current sampling step.
    pub fn published_bytes(&self) -> u64 {
        self.base_bytes()
            * if self.info.side > self.base_side {
                FINE_STRIDE
            } else {
                1
            }
    }

    fn probe_bytes(&self) -> u64 {
        u64::from(self.base_side).pow(2) * 6 * 8
    }

    fn initialize(&mut self, app: &Glim) {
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
        self.shader = load_compute_shader(
            &app.vk,
            ShaderName::PreviewReflection,
            &app.constants,
            &bindings,
            size_of::<ProbePush>(),
        );
        update_compute_shader(&app.vk, &self.shader, &bindings);
        self.pixels = Buffer::empty(
            &app.vk,
            "Live reflection probes".into(),
            // Keep the packed transfer layout. Two private uint2 planes per
            // probe store RGB32F history so late samples survive rounding.
            self.base_bytes() * if self.detail { FINE_STORAGE } else { 3 },
            vk::BufferUsageFlags::TRANSFER_SRC | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        );
        self.info.count = self.probes.len() as u32;
    }

    pub fn record(
        &mut self,
        app: &Glim,
        cmd: vk::CommandBuffer,
        camera: &PreviewPushConstants,
        materials: vk::DeviceAddress,
    ) -> bool {
        if self.probes.is_empty() {
            return false;
        }
        let sample_count = camera.sample_count.clamp(1, MAX_SAMPLES);
        let refine = self.detail && sample_count == MAX_SAMPLES;
        let state = Some((camera.lighting, camera.bounce_count, sample_count));
        if state != self.state {
            self.state = state;
            self.invalidate();
        }
        if self.info.samples >= sample_count {
            return false;
        }
        if self.shader.pipeline.is_null() {
            self.initialize(app);
        }
        let device = &app.vk.device;
        let bind = vk::PipelineBindPoint::COMPUTE;
        let stage = vk::PipelineStageFlags::COMPUTE_SHADER;
        let access = vk::AccessFlags::SHADER_READ | vk::AccessFlags::SHADER_WRITE;
        let barrier = vk::BufferMemoryBarrier::default()
            .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .buffer(self.pixels.buffer)
            .size(vk::WHOLE_SIZE);
        unsafe {
            // A previous command may still be reading the last accumulated faces.
            device.cmd_pipeline_barrier(
                cmd,
                stage | vk::PipelineStageFlags::TRANSFER,
                stage,
                vk::DependencyFlags::empty(),
                &[],
                &[barrier
                    .src_access_mask(vk::AccessFlags::SHADER_WRITE | vk::AccessFlags::TRANSFER_READ)
                    .dst_access_mask(access)],
                &[],
            );
            device.cmd_bind_pipeline(cmd, bind, self.shader.pipeline);
            device.cmd_bind_descriptor_sets(
                cmd,
                bind,
                self.shader.pipeline_layout,
                0,
                &[self.shader.descriptor_set],
                &[],
            );
            for (index, probe) in self.probes.iter().enumerate() {
                let mut origin = glam::Vec3::from_array(probe.origin);
                app.config.coordinate_system.transform(&mut origin);
                let push = ProbePush {
                    rt: app.rt_data(),
                    sampling: self.info.samples
                        | ((sample_count - 1) << 8)
                        | (camera.bounce_count.min(65535) << 16),
                    light_count: camera.light_count,
                    materials,
                    lights: camera.lights,
                    pixels: self.pixels.gpu_address + index as u64 * self.probe_bytes(),
                    lighting: camera.lighting,
                    // From this probe's packed base to its two history planes,
                    // measured in whole cubemaps. Shader flags occupy bits 0..7.
                    flags: (self.base_side << 16)
                        | ((self.info.count + index as u32) << 8)
                        | if refine {
                            (self.info.count << 4) | DETAIL_PROBE
                        } else {
                            0
                        }
                        | if materials != 0 { 4 } else { 0 }
                        | (probe.flags & 3),
                    origin: origin.to_array(),
                    near: probe.near,
                    background: probe.background,
                    far: probe.far,
                };
                device.cmd_push_constants(
                    cmd,
                    self.shader.pipeline_layout,
                    vk::ShaderStageFlags::COMPUTE,
                    0,
                    as_bytes(&push),
                );
                let groups = self.base_side.div_ceil(8);
                device.cmd_dispatch(cmd, groups, groups, 6);
            }
            device.cmd_pipeline_barrier(
                cmd,
                stage,
                vk::PipelineStageFlags::TRANSFER,
                vk::DependencyFlags::empty(),
                &[],
                &[barrier
                    .src_access_mask(vk::AccessFlags::SHADER_WRITE)
                    .dst_access_mask(vk::AccessFlags::TRANSFER_READ)],
                &[],
            );
        }
        self.info.samples += 1;
        if refine && self.info.samples == sample_count {
            self.info.side = self.base_side * 4;
        }
        // Gloss prefiltering and Unity uploads only need a new sequence on
        // presentation frames. Always publish the first and final samples.
        if self.info.samples <= 32
            || self.info.samples % 8 == 0
            || self.info.samples == sample_count
        {
            self.info.sequence += 1;
        }
        true
    }

    pub fn copy(&self, vk: &VulkanContext, cmd: vk::CommandBuffer, dst: vk::Buffer, offset: u64) {
        if self.info.count == 0 {
            return;
        }
        let region = vk::BufferCopy::default()
            .src_offset(if self.info.side > self.base_side {
                self.base_bytes() * FINE_START
            } else {
                0
            })
            .dst_offset(offset)
            .size(self.published_bytes());
        unsafe {
            vk.device
                .cmd_copy_buffer(cmd, self.pixels.buffer, dst, &[region])
        };
    }

    pub fn destroy(&mut self, vk: &VulkanContext) {
        if !self.pixels.buffer.is_null() {
            self.pixels.destroy(vk);
        }
        if !self.shader.pipeline.is_null() {
            self.shader.destroy(vk);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn probe(flags: u32) -> Probe {
        Probe {
            origin: [0.0; 3],
            near: 0.05,
            background: [0.0; 3],
            far: 100.0,
            flags,
        }
    }

    #[test]
    fn volume_offset_tracks_published_size_on_reset() {
        let mut r = Reflections::new();
        r.configure(vec![probe(DETAIL_PROBE); MAX_PROBES]);
        let quick = (MAX_PROBES as u64) * 6 * 64 * 64 * 8;
        assert_eq!(r.published_bytes(), quick);
        assert_eq!(r.bytes(), quick * 16);
        r.info.side = 256;
        r.info.samples = 256;
        assert_eq!(r.published_bytes(), r.bytes());
        r.invalidate();
        assert_eq!(r.info.samples, 0);
        assert_eq!(r.published_bytes(), quick);
        assert_eq!(r.bytes(), quick * 16);
    }

    #[test]
    fn legacy_and_mixed_resolutions_stay_compact() {
        for (inputs, size) in [
            (vec![probe(SHARP_PROBE)], 128),
            (vec![probe(DETAIL_PROBE), probe(0)], 64),
            (vec![probe(0); MAX_PROBES], 64),
        ] {
            let mut r = Reflections::new();
            r.configure(inputs);
            assert_eq!(r.info.side, size);
            assert_eq!(r.bytes(), r.published_bytes());
        }
    }
}
