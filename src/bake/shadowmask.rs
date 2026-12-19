//! Mixed-light occlusion and shadow-mask export.
use super::gpu::{dispatch, load_pass};
use super::{output::save_tga, zero_buffer};
use crate::{
    Glim, as_bytes,
    bindings::{Log, is_cancelled},
    buffer::Buffer,
    meta::{MetaType, write_unity_texture_meta},
    raster::{Texels, decompact_shadowmask, dilate_shadowmask},
    shader::{RayTracingData, ShaderName},
};
use ash::vk;
use glam::Vec4;
use std::time::Instant;

pub(super) fn bake_shadowmasks(app: &mut Glim, texels: &Texels, buffer: &mut [Vec4]) {
    if is_cancelled() {
        return;
    }

    let requires_shadowmask = app
        .cpu_lights
        .iter()
        .any(|light| light.occlusion_channel != u8::MAX);

    if !requires_shadowmask {
        return;
    }

    let visibility_texels_count = texels.front_count;

    let mut shadowmask_buffer = Buffer::empty(
        &app.vk,
        "Indirect Buffer".to_owned(),
        (visibility_texels_count * size_of::<f32>() * 4) as u64,
        vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS
            | vk::BufferUsageFlags::TRANSFER_SRC
            | vk::BufferUsageFlags::TRANSFER_DST,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );
    zero_buffer(&app.vk, &shadowmask_buffer);

    trace_shadowmasks(app, &shadowmask_buffer, visibility_texels_count);
    let mut readback_buffer = super::readback(app, &shadowmask_buffer);
    shadowmask_buffer.destroy(&app.vk);
    drop(shadowmask_buffer);

    let readback_buffer_slice: &[f32] = unsafe {
        std::slice::from_raw_parts(
            readback_buffer.ptr as *const f32,
            visibility_texels_count * 4,
        )
    };
    save_shadowmasks(app, texels, buffer, readback_buffer_slice);
    readback_buffer.destroy(&app.vk);
}

fn trace_shadowmasks(app: &mut Glim, shadowmask_buffer: &Buffer, visibility_texels_count: usize) {
    Log::msg("Baking Shadowmasks");

    // hard shadows only need enough samples for anti-aliasing, soft shadows sample the
    // light radius/angle and are not denoised, so use at least the direct light sample count
    const SHADOWMASK_MIN_SAMPLES: u32 = 32;
    let soft_shadows = app.cpu_lights.iter().any(|l| {
        l.occlusion_channel != u8::MAX && l.cast_shadows && l.shadow_radius_or_angle > 0.0
    });
    let shadowmask_samples = if soft_shadows {
        app.config.direct_light_samples.max(SHADOWMASK_MIN_SAMPLES)
    } else {
        SHADOWMASK_MIN_SAMPLES
    };

    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub lights_start: u32,
        pub lights_count: u32,
        pub compacted_count: u32,
        pub pad0: u32,

        pub pixels: vk::DeviceAddress,
        pub sample_index: u32,
        pub sample_count: u32,

        pub lights: vk::DeviceAddress,
        pub pad1: u32,
        pub pad2: u32,
    }

    let mut shader = load_pass(app, ShaderName::ShadowMask, size_of::<PushConstants>());

    let groups_x = (visibility_texels_count as u32 + 63) / 64;

    let mut push = PushConstants {
        rt: app.rt_data(),
        lights_start: 0,
        lights_count: app.cpu_lights.len() as u32,
        compacted_count: visibility_texels_count as u32,
        pad0: 0,
        pixels: shadowmask_buffer.gpu_address,
        sample_index: 0,
        sample_count: shadowmask_samples,
        lights: app.gpu_lights.gpu_address,
        pad1: 0,
        pad2: 0,
    };

    let start = Instant::now();

    for sample_index in 0..shadowmask_samples {
        push.sample_index = sample_index;
        dispatch(app, &shader, as_bytes(&push), groups_x);
    }

    let elapsed = start.elapsed().as_secs_f32();
    app.benchmarks.push(("Shadow Mask Bake", elapsed));

    shader.destroy(&app.vk);
}
fn save_shadowmasks(app: &Glim, texels: &Texels, buffer: &mut [Vec4], source: &[f32]) {
    let mut buffer_coverage = vec![0.0f32; buffer.len()];

    for group_index in 0..app.groups.len() {
        let group = &app.groups[group_index];
        let settings = &group.settings;
        let resolution = settings.width as usize;

        if settings.discard {
            continue;
        }

        decompact_shadowmask(
            buffer,
            &mut buffer_coverage,
            texels,
            source,
            &app.gpu_mesh.merged_mesh,
            group,
        );

        dilate_shadowmask(buffer, &mut buffer_coverage, resolution, 8);

        let path = app
            .output_dir
            .join(format!("Lightmap-{}_ShadowMask.tga", group_index));

        if let Err(err) = save_tga(&path, resolution, resolution, buffer, true) {
            Log::error(&format!("Failed to save shadowmask: {}", err));
            break;
        }

        write_unity_texture_meta(MetaType::Shadowmask, &path, &group.shadowmask_guid);
    }
}
