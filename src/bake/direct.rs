//! Camera-independent texel adjustment and direct lighting passes.
use super::gpu::{dispatch, load_pass};
use crate::{
    Glim, as_bytes,
    bindings::{Log, is_cancelled},
    buffer::Buffer,
    shader::{RayTracingData, ShaderName},
};
use ash::vk;
use std::time::Instant;

pub(super) fn init_samples(app: &Glim, visibility_texels_count: usize) {
    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub visibility: vk::DeviceAddress,
        pub compacted_count: u32,
        pub leak_detection: u32,
    }

    let mut shader = load_pass(app, ShaderName::AdjustSamples, size_of::<PushConstants>());

    let push = PushConstants {
        rt: app.rt_data(),
        visibility: app.compacted_visibility.gpu_address,
        compacted_count: visibility_texels_count as u32,
        leak_detection: app.config.leak_detection as u32,
    };

    let groups_x = (visibility_texels_count as u32 + 63) / 64;

    dispatch(app, &shader, as_bytes(&push), groups_x);

    shader.destroy(&app.vk);
}

pub(super) fn bake_direct_emission(
    app: &mut Glim,
    visibility_texels_count: usize,
    lightmap: &Buffer,
) {
    if is_cancelled() {
        return;
    }

    if app.config.direct_emission_samples == 0 {
        return;
    }

    Log::msg("Baking Direct Emission");

    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub compacted_count: u32,
        pub sample_index: u32,
        pub max_samples: u32,
        pub pad0: u32,

        pub lightmap: vk::DeviceAddress,
        pub light_tree: vk::DeviceAddress,
        pub primitive_to_leaf: vk::DeviceAddress,
    }

    let mut shader = load_pass(
        app,
        ShaderName::BakeDirectEmission,
        size_of::<PushConstants>(),
    );

    let mut push = PushConstants {
        rt: app.rt_data(),
        compacted_count: visibility_texels_count as u32,
        sample_index: 0,
        max_samples: app.config.direct_emission_samples,
        pad0: 0,
        lightmap: lightmap.gpu_address,
        light_tree: app.light_tree_nodes.gpu_address,
        primitive_to_leaf: app.primitive_to_leaf.gpu_address,
    };

    let groups_x = (visibility_texels_count as u32 + 63) / 64;

    let start = Instant::now();

    for sample_index in 0..push.max_samples {
        if is_cancelled() {
            break;
        }
        push.sample_index = sample_index;

        Log::progress(push.sample_index as f32 / push.max_samples as f32);

        dispatch(app, &shader, as_bytes(&push), groups_x);
    }

    let elapsed = start.elapsed().as_secs_f32();
    app.benchmarks.push(("Direct Emission Bake", elapsed));

    shader.destroy(&app.vk);
}

/// # Safety
/// Call only on a live app before the bake starts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_refine_shadows(app: *mut Glim) {
    if let Some(app) = unsafe { app.as_mut() } {
        app.refine_shadows = true;
    }
}

pub(super) fn bake_direct_lights(
    app: &mut Glim,
    visibility_texels_count: usize,
    lights_start: usize,
    lights_count: usize,
    samples: u32,
    mixed: bool,
    lightmap: &Buffer,
) {
    if lights_count == 0 || samples == 0 {
        return;
    }

    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub texel_count: u32,
        pub sample_index: u32,
        pub max_samples: u32,
        pub mixed: u32,

        pub lightmap: vk::DeviceAddress,
        pub refine_shadows: u32,
        pub pad1: u32,

        pub lights: vk::DeviceAddress,
        pub lights_start: u32,
        pub lights_end: u32,
    }

    let mut shader = load_pass(app, ShaderName::BakeDirectLight, size_of::<PushConstants>());

    let mut push = PushConstants {
        rt: app.rt_data(),
        texel_count: visibility_texels_count as u32,
        sample_index: 0,
        max_samples: samples,
        mixed: mixed as u32,
        lightmap: lightmap.gpu_address,
        refine_shadows: app.refine_shadows as u32,
        pad1: 0,
        lights: app.gpu_lights.gpu_address,
        lights_start: lights_start as u32,
        lights_end: (lights_start + lights_count) as u32,
    };

    let groups_x = (visibility_texels_count as u32 + 63) / 64;

    let start = Instant::now();

    for sample_index in 0..samples {
        if is_cancelled() {
            break;
        }
        push.sample_index = sample_index;
        Log::progress(push.sample_index as f32 / push.max_samples as f32);
        dispatch(app, &shader, as_bytes(&push), groups_x);
    }

    let elapsed = start.elapsed().as_secs_f32();
    app.benchmarks.push(("Direct Lights Bake", elapsed));

    shader.destroy(&app.vk);
}
