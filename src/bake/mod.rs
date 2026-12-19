//! Bake order and shared GPU buffers. Export finishes before shadow masks and probes.
mod direct;
mod gpu;
mod indirect;
pub(crate) mod occlusion;
mod output;
pub(super) mod probes;
mod shadowmask;

use crate::{
    Glim, LightmapInfo,
    bindings::{LightmapMode, Log},
    buffer::Buffer,
    lights::LightType,
    raster::{Texels, build_compaction, rasterize_texels},
    vulkan_context::VulkanContext,
};
use ash::vk;
use direct::{bake_direct_emission, bake_direct_lights, init_samples};
use indirect::bake_indirect;
use probes::bake_light_probes;
use shadowmask::bake_shadowmasks;
use std::mem;

fn zero_buffer(vk: &VulkanContext, buffer: &Buffer) {
    let cmd = vk.begin_single_use_cmd();

    unsafe {
        vk.device
            .cmd_fill_buffer(cmd, buffer.buffer, 0, buffer.bytes, 0);
    }

    vk.end_single_use_cmd(cmd);
}

// The sorted light list is shared by the direct, indirect and probe passes.
fn bake_lights(app: &mut Glim, texels_count: usize, source: &Buffer) -> (usize, usize) {
    let mut mixed_start = 0;
    let mut area_start = 0;
    let mut area_count = 0;
    let mut mixed_count = 0;

    for i in 0..app.cpu_lights.len() {
        let light = &app.cpu_lights[i];

        if light.ty == LightType::Area || light.ty == LightType::Disc {
            if area_count == 0 {
                area_start = i;
            }
            area_count += 1;
        }

        if light.mixed {
            if mixed_count == 0 {
                mixed_start = i;
            }
            mixed_count += 1;
        }
    }

    let count = app.cpu_lights.len() - area_count - mixed_count;
    Log::msg(&format!("Baking {} Direct Lights", count));
    bake_direct_lights(
        app,
        texels_count,
        0,
        count,
        app.config.direct_light_samples,
        false,
        source,
    );

    Log::msg(&format!("Baking {} Area Lights", area_count));
    bake_direct_lights(
        app,
        texels_count,
        area_start,
        area_count,
        app.config.direct_emission_samples,
        false,
        source,
    );
    (mixed_start, mixed_count)
}

fn readback(app: &Glim, source: &Buffer) -> Buffer {
    let readback_buffer = Buffer::empty(
        &app.vk,
        "Readback Buffer".to_owned(),
        source.bytes,
        vk::BufferUsageFlags::TRANSFER_SRC
            | vk::BufferUsageFlags::TRANSFER_DST
            | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
        vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT,
    );

    unsafe {
        let cmd = app.vk.begin_single_use_cmd();

        let region = vk::BufferCopy {
            src_offset: 0,
            dst_offset: 0,
            size: source.bytes,
        };

        app.vk
            .device
            .cmd_copy_buffer(cmd, source.buffer, readback_buffer.buffer, &[region]);

        app.vk.end_single_use_cmd(cmd);
    }
    readback_buffer
}

fn upload_layout(app: &mut Glim, texels: &Texels) -> (Buffer, Buffer) {
    let texels_count = texels.visibility.len();
    let compaction = build_compaction(texels, &app.gpu_mesh.merged_mesh, &app.groups);

    app.constants.backface_texel_start = texels.front_count as u32;

    let lightmaps_info = {
        let group_count = app.groups.len();
        let mut infos = Vec::with_capacity(group_count * 2);
        for i in 0..group_count * 2 {
            let group = &app.groups[i % group_count].settings;
            infos.push(LightmapInfo {
                resolution: [group.width, group.height],
                compaction_offset: compaction.offsets[i],
                table_base: compaction.table_bases[i],
            });
        }

        Buffer::new(
            &app.vk,
            "Lightmap Info".into(),
            &infos,
            vk::BufferUsageFlags::TRANSFER_DST
                | vk::BufferUsageFlags::TRANSFER_SRC
                | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        )
    };

    let compaction_buffer = Buffer::new(
        &app.vk,
        "Compaction Buffer".to_owned(),
        &compaction.words,
        vk::BufferUsageFlags::TRANSFER_DST
            | vk::BufferUsageFlags::TRANSFER_SRC
            | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );

    drop(compaction);

    Log::msg(&format!(
        "Created {} texels for baking ({} front, {} back face).",
        texels_count,
        texels.front_count,
        texels_count - texels.front_count
    ));

    let visibility_buffer = Buffer::new(
        &app.vk,
        String::from("Visibility Buffer"),
        &texels.visibility,
        vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );
    app.compacted_visibility = visibility_buffer;
    (lightmaps_info, compaction_buffer)
}

pub(crate) fn render_lightmaps(app: &mut Glim) {
    let mut max_resolution = 1;
    for g in &app.groups {
        max_resolution = max_resolution.max(g.settings.width as usize);
    }

    let texels = rasterize_texels(
        &app.gpu_mesh.merged_mesh,
        &app.groups,
        app.config.coverage_min_threshold.clamp(0.0, 1.0),
        app.config.coverage_max_samples.clamp(1, 32),
    );
    let texels_count = texels.visibility.len();

    let (mut lightmaps_info, mut compaction_buffer) = upload_layout(app, &texels);
    let lightmap_texels_channels = match app.config.lightmap_mode {
        LightmapMode::NonDirectional => 3,
        LightmapMode::DominantDirection => 6,
        LightmapMode::CombinedSH => 9,
    };

    let mut lightmap_texels = Buffer::empty(
        &app.vk,
        "Lightmap Texels".to_owned(),
        (texels_count * mem::size_of::<f32>() * lightmap_texels_channels) as u64,
        vk::BufferUsageFlags::TRANSFER_DST
            | vk::BufferUsageFlags::TRANSFER_SRC
            | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );
    zero_buffer(&app.vk, &lightmap_texels);

    init_samples(app, texels_count);

    bake_direct_emission(app, texels_count, &lightmap_texels);

    let (mixed_start, mixed_count) = bake_lights(app, texels_count, &lightmap_texels);
    bake_indirect(
        app,
        &lightmap_texels,
        texels_count,
        mixed_start,
        mixed_count,
        &compaction_buffer,
        &lightmaps_info,
    );

    let ao = occlusion::trace(app, texels.front_count);
    let mut readback_buffer = readback(app, &lightmap_texels);
    let readback_buffer_slice: &[f32] = unsafe {
        std::slice::from_raw_parts(
            readback_buffer.ptr as *const f32,
            lightmap_texels_channels * texels_count,
        )
    };
    let oidn = output::load_denoiser(app, max_resolution);
    let mut buffer = output::write_lightmaps(
        app,
        &texels,
        readback_buffer_slice,
        &ao,
        max_resolution,
        oidn.as_ref(),
    );
    drop(ao);
    readback_buffer.destroy(&app.vk);
    drop(readback_buffer);

    bake_shadowmasks(app, &texels, &mut buffer);

    drop(buffer);

    bake_light_probes(
        app,
        mixed_start,
        mixed_count,
        &compaction_buffer,
        &lightmaps_info,
        &lightmap_texels,
    );

    app.compacted_visibility.destroy(&app.vk);

    compaction_buffer.destroy(&app.vk);
    lightmaps_info.destroy(&app.vk);
    lightmap_texels.destroy(&app.vk);

    Log::msg(&format!("Benchmarks: {:?}", app.benchmarks));
}
