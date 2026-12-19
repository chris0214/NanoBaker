// Copyright 2026 克里斯提亚娜
//! Optional incident radiance at the actual screen hit. The Unity Standard
//! material applies its own Fresnel and visibility terms exactly once.
use crate::shader::{
    PreviewPushConstants, RayTracingData, ShaderBindings, ShaderName, load_compute_shader,
    update_compute_shader,
};
use crate::{
    Glim, as_bytes, buffer::Buffer, compute_shader::ComputeShader, vulkan_context::VulkanContext,
};
use ash::vk::{self, Handle};

// One material offset per exported vertex, in the four native mesh streams.
// Each nonzero offset references two 16-bit side lengths, a UV transform,
// a material plane and an optional linear-tint plane for later reflections.
// Side zero reserves the four transform words for a constant mirror's linear
// tint and padding. It still has one packed material texel.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_preview_metal_data(
    app: *mut Glim,
    data: *const u32,
    count: u32,
) -> bool {
    let Some(app) = (unsafe { app.as_mut() }) else {
        return false;
    };
    let n = app.meshes.iter().map(|m| m.vertices.len()).sum::<usize>();
    if !app.config.is_preview
        || data.is_null()
        || n == 0
        || n >= count as usize
        || count > 64 * 1024 * 1024
    {
        return false;
    }
    let words = unsafe { std::slice::from_raw_parts(data, count as usize) };
    if !valid_maps(words, n) {
        return false;
    }
    app.preview_metals = words.to_vec();
    true
}

pub(crate) fn valid_maps(words: &[u32], n: usize) -> bool {
    if words.is_empty() { return true; } // last metal removed
    if n == 0 || n >= words.len() || words.len() > 64 * 1024 * 1024 { return false; }
    let mut previous = 0;
    for &offset in &words[..n] {
        if offset == 0 || offset == previous {
            continue;
        }
        let start = offset as usize;
        if start < n || start >= words.len() {
            return false;
        }
        let size = ((words[start] & 0xffff) as usize).max(1);
        let tint = (words[start] >> 16) as usize;
        if size > 2048
            || !size.is_power_of_two()
            || tint > 1024
            || (tint != 0 && !tint.is_power_of_two())
            || start + 5 + size * size + tint * tint > words.len()
        {
            return false;
        }
        previous = offset;
    }
    true
}

#[test]
fn material_layout_rejects_truncated_and_out_of_range_maps() {
    // Two triangles may reference the same one-texel tinted mirror.
    let mut words = [2, 2, 0, 0, 0, 0, 0, 0x8080ffff];
    assert!(valid_maps(&[], 2));
    assert!(valid_maps(&words, 2));
    assert!(!valid_maps(&words[..7], 2));
    words[2] = 3;
    assert!(!valid_maps(&words, 2));
    words[2] = 1 << 16;
    assert!(!valid_maps(&words, 2));
    words[2] = 0;
    words[0] = 1;
    assert!(!valid_maps(&words, 2));
    words[0] = u32::MAX;
    assert!(!valid_maps(&words, 2));
}

// The editor supplies a complete albedo atlas and optional metal data. Keep image views and acceleration
// structures intact. Only the render worker touches the Vulkan allocations.
pub(crate) struct Materials {
    pub albedo: Vec<u32>,
    pub maps: Option<Vec<u32>>,
}

impl Materials {
    pub fn apply(self, app: &mut Glim, metal: &mut Metal) {
        let vk = &app.vk;
        unsafe { vk.device.device_wait_idle().unwrap() };
        let mut staging = Buffer::empty(
            vk, "Preview albedo".into(), (self.albedo.len() * 4).min(16 << 20) as u64,
            vk::BufferUsageFlags::TRANSFER_SRC,
            vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT,
        );
        app.albedo_array.textures[0].set_pixels(vk, &self.albedo, &staging);
        staging.destroy(vk);
        if let Some(maps) = self.maps {
            if !metal.maps.buffer.is_null() { metal.maps.destroy(vk); }
            app.preview_metals = maps;
        }
        app.preview_initialized = false;
    }
}

#[repr(C)]
struct Push {
    rt: RayTracingData,
    index: u32,
    samples: u32,
    lights: u32,
    bounces: u32,
    light_ptr: u64,
    pixels: u64,
    lighting: crate::preview::PreviewLighting,
    flags: u32,
    eye: [f32; 3],
    width: u32,
    materials: u64,
    height: u32,
    pad: u32,
}
const _: () = assert!(size_of::<Push>() == 128);

pub struct Metal {
    shader: ComputeShader,
    maps: Buffer,
    pixels: Buffer,
    pub bytes: u64,
    view: vk::ImageView,
    extent: [u32; 2],
}
impl Metal {
    pub fn new() -> Self {
        Self {
            shader: ComputeShader::null(),
            maps: Buffer::null(),
            pixels: Buffer::null(),
            bytes: 0,
            view: vk::ImageView::null(),
            extent: [0; 2],
        }
    }
    pub fn material_address(&self) -> vk::DeviceAddress {
        if self.maps.buffer.is_null() { 0 } else { self.maps.gpu_address }
    }

    pub fn record(&mut self, app: &Glim, cmd: vk::CommandBuffer, camera: &PreviewPushConstants) {
        self.bytes = 0;
        if camera.atlas_mode != 2
            || camera.surround_face == 0
            || camera.sample_index == 0
            || app.preview_metals.is_empty()
        {
            return;
        }
        let width = camera.resolution[0];
        let height = camera.resolution[1] - camera.surround_face;
        let vk = &app.vk;
        let access = vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS;
        let local = vk::MemoryPropertyFlags::DEVICE_LOCAL;
        if self.maps.buffer.is_null() {
            self.maps = Buffer::new(
                vk,
                "Metal inputs".into(),
                &app.preview_metals,
                access | vk::BufferUsageFlags::TRANSFER_DST,
                local,
            );
        }
        let image = &app.render_target.visibility;
        let extent = [image.width, image.height];
        if self.view != image.view || self.extent != extent {
            let bindings = ShaderBindings {
                tlas: app.tlas.acceleration_structure,
                visibility: image.view,
                albedos: &app.albedo_array.views(),
                emissions: &app.emission_array.views(),
                cookies: &app.cookie_array.views(),
                alphas: &app.alphas_array.views(),
                skybox: app.skybox.view(),
                skybox_sampler: app.skybox.sampler(),
                linear_sampler: app.linear_sampler,
                ..Default::default()
            };
            if self.shader.pipeline.is_null() {
                self.shader = load_compute_shader(
                    vk,
                    ShaderName::PreviewMetal,
                    &app.constants,
                    &bindings,
                    size_of::<Push>(),
                );
            }
            update_compute_shader(vk, &self.shader, &bindings);
            self.view = image.view;
            self.extent = extent;
        }
        self.bytes = u64::from(width) * u64::from(height) * 4;
        // Retain a float accumulator on the device. Only the packed RGBE
        // display is transferred. Screen mode waits for its last readback.
        if self.pixels.bytes < 4 * self.bytes {
            if !self.pixels.buffer.is_null() {
                self.pixels.destroy(vk);
            }
            self.pixels = Buffer::empty(
                vk,
                "Per-pixel metal".into(),
                self.bytes * 4,
                access | vk::BufferUsageFlags::TRANSFER_SRC,
                local,
            );
        }
        let push = Push {
            rt: app.rt_data(),
            index: camera.sample_index - 1,
            samples: camera.sample_count,
            lights: camera.light_count,
            bounces: camera.bounce_count,
            light_ptr: camera.lights,
            pixels: self.pixels.gpu_address,
            lighting: camera.lighting,
            flags: 3,
            eye: app.camera.position.to_array(),
            width,
            materials: self.maps.gpu_address,
            height,
            pad: 0,
        };
        let bind = vk::PipelineBindPoint::COMPUTE;
        let compute = vk::PipelineStageFlags::COMPUTE_SHADER;
        let transfer = vk::PipelineStageFlags::TRANSFER;
        let barrier = vk::BufferMemoryBarrier::default()
            .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .buffer(self.pixels.buffer)
            .size(vk::WHOLE_SIZE);
        unsafe {
            let dev = &vk.device;
            dev.cmd_pipeline_barrier(
                cmd,
                compute | transfer,
                compute,
                vk::DependencyFlags::empty(),
                &[],
                &[barrier
                    .src_access_mask(vk::AccessFlags::SHADER_WRITE | vk::AccessFlags::TRANSFER_READ)
                    .dst_access_mask(vk::AccessFlags::SHADER_WRITE | vk::AccessFlags::SHADER_READ)],
                &[],
            );
            dev.cmd_bind_pipeline(cmd, bind, self.shader.pipeline);
            dev.cmd_bind_descriptor_sets(
                cmd,
                bind,
                self.shader.pipeline_layout,
                0,
                &[self.shader.descriptor_set],
                &[],
            );
            dev.cmd_push_constants(
                cmd,
                self.shader.pipeline_layout,
                vk::ShaderStageFlags::COMPUTE,
                0,
                as_bytes(&push),
            );
            dev.cmd_dispatch(cmd, width.div_ceil(8), height.div_ceil(8), 1);
            dev.cmd_pipeline_barrier(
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
    }
    pub fn copy(&self, vk: &VulkanContext, cmd: vk::CommandBuffer, dst: vk::Buffer, offset: u64) {
        if self.bytes == 0 {
            return;
        }
        let region = vk::BufferCopy::default()
            .dst_offset(offset)
            .size(self.bytes);
        unsafe {
            vk.device
                .cmd_copy_buffer(cmd, self.pixels.buffer, dst, &[region])
        };
    }
    pub fn destroy(&mut self, vk: &VulkanContext) {
        if !self.shader.pipeline.is_null() {
            self.shader.destroy(vk)
        }
        for b in [&mut self.maps, &mut self.pixels] {
            if !b.buffer.is_null() {
                b.destroy(vk)
            }
        }
    }
}
