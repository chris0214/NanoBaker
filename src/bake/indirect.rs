//! Propagate incoming light across the configured number of bounces.
use super::gpu::{dispatch, load_pass};
use super::{direct::bake_direct_lights, zero_buffer};
use crate::{
    Glim, as_bytes,
    bindings::{Log, is_cancelled},
    buffer::Buffer,
    shader::{RayTracingData, ShaderName},
};
use ash::vk;
use std::time::Instant;

fn init_bounces(app: &Glim, lightmap: &Buffer, visibility_texels_count: usize) -> Buffer {
    // 2 buffers to keep previous and next bounce diffuse
    let indirect_texels_count = visibility_texels_count * 2;

    let indirect_buffer = Buffer::empty(
        &app.vk,
        "Indirect Buffer".to_owned(),
        (indirect_texels_count * size_of::<f32>() * 3) as u64,
        vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS | vk::BufferUsageFlags::TRANSFER_DST,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );
    zero_buffer(&app.vk, &indirect_buffer);

    let cmd = app.vk.begin_single_use_cmd();
    let region = vk::BufferCopy {
        src_offset: 0,
        dst_offset: 0,
        size: (size_of::<f32>() * 3 * visibility_texels_count) as u64,
    };
    unsafe {
        app.vk
            .device
            .cmd_copy_buffer(cmd, lightmap.buffer, indirect_buffer.buffer, &[region])
    };
    app.vk.end_single_use_cmd(cmd);
    indirect_buffer
}

pub(super) fn bake_indirect(
    app: &mut Glim,
    lightmap: &Buffer,
    visibility_texels_count: usize,
    mixed_start: usize,
    mixed_count: usize,
    compaction_buffer: &Buffer,
    lightmaps_info: &Buffer,
) {
    if app.config.bounce_count == 0 || app.config.indirect_samples == 0 {
        return;
    }
    let mut indirect_buffer = init_bounces(app, lightmap, visibility_texels_count);
    Log::msg(&format!("Baking {} Mixed Lights", mixed_count));
    bake_direct_lights(
        app,
        visibility_texels_count,
        mixed_start,
        mixed_count,
        app.config.direct_light_samples,
        true,
        &indirect_buffer,
    );

    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub compacted_count: u32,
        pub sample_index: u32,
        pub sample_count: u32,
        pub bounce_index: u32,

        pub bounce_buffer: vk::DeviceAddress,
        pub compaction: vk::DeviceAddress,

        pub lightmaps_info: vk::DeviceAddress,
        pub lightmap: vk::DeviceAddress,
    }

    let mut shader = load_pass(app, ShaderName::BakeIndirect, size_of::<PushConstants>());

    let groups_x = (visibility_texels_count as u32 + 63) / 64;

    let mut push = PushConstants {
        rt: app.rt_data(),
        compacted_count: visibility_texels_count as u32,
        sample_index: 0,
        sample_count: app.config.indirect_samples,
        bounce_index: 0,
        bounce_buffer: indirect_buffer.gpu_address,
        compaction: compaction_buffer.gpu_address,
        lightmaps_info: lightmaps_info.gpu_address,
        lightmap: lightmap.gpu_address,
    };

    let bounce_samples: Vec<u32> = (0..app.config.bounce_count)
        .map(|bounce_index| bounce_sample_count(app.config.indirect_samples, bounce_index))
        .collect();
    let total_steps = bounce_samples.iter().sum::<u32>() as f32;
    let mut steps_done = 0u32;

    let start = Instant::now();

    'bounces: for bounce_index in 0..app.config.bounce_count {
        let samples = bounce_samples[bounce_index as usize];
        push.bounce_index = bounce_index;
        push.sample_count = samples;

        let message = format!("Baking Bounce {} ({} samples)", bounce_index + 1, samples);
        Log::msg(&message);

        for sample_index in 0..samples {
            if is_cancelled() {
                break 'bounces;
            }
            push.sample_index = sample_index;
            Log::progress(steps_done as f32 / total_steps);
            steps_done += 1;
            dispatch(app, &shader, as_bytes(&push), groups_x);
        }
    }

    let elapsed = start.elapsed().as_secs_f32();
    app.benchmarks.push(("Bounces Bake", elapsed));

    shader.destroy(&app.vk);
    indirect_buffer.destroy(&app.vk);
}

/// Later bounces carry less energy and are lower frequency, so each one after the first
/// gets half the samples of the previous, never going below `MIN_BOUNCE_SAMPLES`
/// (or the configured count if that is lower).
fn bounce_sample_count(indirect_samples: u32, bounce_index: u32) -> u32 {
    const MIN_BOUNCE_SAMPLES: u32 = 64;
    let floor = indirect_samples.min(MIN_BOUNCE_SAMPLES);
    indirect_samples
        .checked_shr(bounce_index)
        .unwrap_or(0)
        .max(floor)
}
