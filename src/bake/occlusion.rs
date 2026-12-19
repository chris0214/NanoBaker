// Copyright 2026 克里斯提亚娜
//! Independent surface visibility. Never feed the extra contrast back into the bounce cache.
use super::{
    gpu::{dispatch, load_pass},
    output::save_tga,
    readback,
};
use crate::{
    Glim, as_bytes,
    bindings::{FfiString, Log, is_cancelled},
    buffer::Buffer,
    meta::{MetaType, write_unity_texture_meta},
    raster::{Texels, decompact_color, dilate_texture},
    shader::{RayTracingData, ShaderName},
};
use ash::vk;
use glam::{Vec3, Vec4};

#[derive(Default)]
pub(crate) struct Settings {
    pub samples: u32,
    pub falloff: f32,
    merge: bool,
    guids: Vec<String>,
}

/// Configure before app_run. No changes to the existing GlimConfig ABI.
/// # Safety
/// The caller owns the live app and keeps the UTF-8 GUID list valid for this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_set_surface_ao(
    app: *mut Glim,
    samples: u32,
    falloff: f32,
    merge: u32,
    ids: FfiString,
) {
    let Some(app) = (unsafe { app.as_mut() }) else {
        return;
    };
    app.ao = Settings {
        samples: samples.clamp(1, 4096),
        falloff: falloff.clamp(0.1, 8.0),
        merge: merge != 0,
        guids: ids
            .to_string()
            .split_terminator(',')
            .map(String::from)
            .collect(),
    };
}

#[repr(C, align(16))]
struct Push {
    rt: RayTracingData,
    visibility: vk::DeviceAddress,
    count: u32,
    sample_index: u32,
}

pub(super) fn trace(app: &Glim, count: usize) -> Vec<f32> {
    if app.ao.samples == 0 || count == 0 || is_cancelled() {
        return Vec::new();
    }
    Log::msg(&format!("Surface AO: {} samples", app.ao.samples));
    let mut output = Buffer::empty(
        &app.vk,
        "Surface AO".into(),
        (count * size_of::<f32>()) as u64,
        vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS | vk::BufferUsageFlags::TRANSFER_SRC,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );
    let mut pass = load_pass(app, ShaderName::BakeAO, size_of::<Push>());
    let mut push = Push {
        rt: app.rt_data(),
        visibility: output.gpu_address,
        count: count as u32,
        sample_index: 0,
    };
    for i in 0..app.ao.samples {
        if is_cancelled() {
            break;
        }
        push.sample_index = i;
        Log::progress(i as f32 / app.ao.samples as f32);
        dispatch(app, &pass, as_bytes(&push), push.count.div_ceil(64));
    }
    pass.destroy(&app.vk);
    if is_cancelled() {
        output.destroy(&app.vk);
        return Vec::new();
    }
    let mut host = readback(app, &output);
    output.destroy(&app.vk);
    let values = unsafe { std::slice::from_raw_parts(host.ptr as *const f32, count) }.to_vec();
    host.destroy(&app.vk);
    values
}

// Reuse the diffuse buffers. Only one scalar per pixel survives until diffuse compositing.
pub(super) fn prepare(
    app: &Glim,
    texels: &Texels,
    values: &[f32],
    index: usize,
    buffer: &mut [Vec4],
    mask: &mut [bool],
) -> Vec<f32> {
    if values.is_empty() {
        return Vec::new();
    }
    let group = &app.groups[index];
    let side = group.settings.width as usize;
    let buffer = &mut buffer[..side * side];
    decompact_color(buffer, texels, &app.gpu_mesh.merged_mesh, group, |i| {
        Vec3::splat(values[i])
    });
    if group.settings.dilate {
        dilate_texture(buffer, mask, side, 2);
    } else {
        for (m, p) in mask.iter_mut().zip(buffer.iter()) {
            *m = p.w > 0.0;
        }
    }
    for (p, covered) in buffer.iter_mut().zip(mask.iter()) {
        if !*covered {
            *p = Vec4::ONE;
        }
    }
    if let Some(guid) = app.ao.guids.get(index) {
        let path = app.output_dir.join(format!("Lightmap-{index}_AO.tga"));
        if let Err(err) = save_tga(&path, side, side, buffer, false) {
            Log::error(&format!("Failed to save AO: {err}"));
        } else {
            write_unity_texture_meta(MetaType::Occlusion, &path, guid);
        }
    }
    if app.ao.merge {
        buffer.iter().map(|p| p.x).collect()
    } else {
        Vec::new()
    }
}
