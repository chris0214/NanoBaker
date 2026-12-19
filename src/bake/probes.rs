//! Probe placement, spherical harmonics and Unity light-index remapping.
use super::gpu::dispatch;
use crate::{
    Glim, as_bytes,
    bindings::{LightprobesReadbackData, Log, is_cancelled},
    buffer::Buffer,
    sh::SHProbeL2,
    shader::{
        RayTracingData, ShaderBindings, ShaderName, load_compute_shader, update_compute_shader,
    },
};
use ash::vk;
use std::time::Instant;

fn remap_light_index(source_index: &[u32], index: i32) -> i32 {
    if index < 0 {
        return -1;
    }

    source_index[index as usize] as i32
}

// moves probes out of geometry and disables jitter near surfaces, runs once before baking
pub(crate) fn adjust_light_probes(
    app: &Glim,
    shader_bindings: &ShaderBindings,
    probes_buffer: &Buffer,
    probes_count: u32,
    groups_x: u32,
) {
    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub sh_probes: vk::DeviceAddress,
        pub probes_count: u32,
    }

    let mut shader = load_compute_shader(
        &app.vk,
        ShaderName::AdjustProbes,
        &app.constants,
        shader_bindings,
        size_of::<PushConstants>(),
    );
    update_compute_shader(&app.vk, &shader, shader_bindings);

    let push = PushConstants {
        rt: app.rt_data(),
        sh_probes: probes_buffer.gpu_address,
        probes_count,
    };

    dispatch(app, &shader, as_bytes(&push), groups_x);

    shader.destroy(&app.vk);
}

pub(super) fn bake_light_probes(
    app: &mut Glim,
    mixed_start: usize,
    mixed_count: usize,
    compaction: &Buffer,
    lightmap_info: &Buffer,
    lightmap: &Buffer,
) {
    if app.probes.is_empty() || app.config.probe_samples == 0 || is_cancelled() {
        return;
    }
    Log::msg("Baking Light Probes");

    let mut probes_buffer = Buffer::new(
        &app.vk,
        String::from("Light Probes"),
        &app.probes,
        vk::BufferUsageFlags::TRANSFER_DST
            | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS
            | vk::BufferUsageFlags::TRANSFER_SRC,
        vk::MemoryPropertyFlags::DEVICE_LOCAL,
    );

    #[repr(C, align(16))]
    pub struct PushConstants {
        pub rt: RayTracingData,

        pub lights_count: u32,
        pub max_samples: u32,
        pub sample_index: u32,
        pub probes_count: u32,

        pub sh_probes: vk::DeviceAddress,
        pub mixed_start: u32,
        pub mixed_end: u32,

        pub compaction: vk::DeviceAddress,
        pub lightmap_info: vk::DeviceAddress,

        pub lights: vk::DeviceAddress,
        pub lightmap: vk::DeviceAddress,

        pub light_tree: vk::DeviceAddress,
        pub primitive_to_leaf: vk::DeviceAddress,
    }

    assert!(size_of::<PushConstants>() <= 128);

    let shader_bindings = ShaderBindings {
        tlas: app.tlas.acceleration_structure,
        albedos: &app.albedo_array.views(),
        emissions: &app.emission_array.views(),
        skybox: app.skybox.view(),
        skybox_sampler: app.skybox.sampler(),
        visibility: vk::ImageView::null(),
        preview_diffuse: vk::ImageView::null(),
        cookies: &app.cookie_array.views(),
        alphas: &app.alphas_array.views(),
        linear_sampler: app.linear_sampler,
    };

    let mut shader = load_compute_shader(
        &app.vk,
        ShaderName::BakeLightProbes,
        &app.constants,
        &shader_bindings,
        size_of::<PushConstants>(),
    );
    update_compute_shader(&app.vk, &shader, &shader_bindings);

    let mut push = PushConstants {
        rt: app.rt_data(),
        lights_count: app.cpu_lights.len() as u32,
        max_samples: app.config.probe_samples,
        sample_index: 0,
        probes_count: app.probes.len() as u32,
        sh_probes: probes_buffer.gpu_address,
        mixed_start: mixed_start as u32,
        mixed_end: (mixed_start + mixed_count) as u32,
        compaction: compaction.gpu_address,
        lightmap_info: lightmap_info.gpu_address,
        lights: app.gpu_lights.gpu_address,
        lightmap: lightmap.gpu_address,
        light_tree: app.light_tree_nodes.gpu_address,
        primitive_to_leaf: app.primitive_to_leaf.gpu_address,
    };

    let probes_count = app.probes.len() as u32;
    let groups_x = (probes_count + 63) / 64;

    if app.config.leak_detection {
        adjust_light_probes(
            app,
            &shader_bindings,
            &probes_buffer,
            probes_count,
            groups_x,
        );
    }

    let start = Instant::now();

    for sample_index in 0..app.config.probe_samples {
        if is_cancelled() {
            break;
        }
        push.sample_index = sample_index;
        Log::progress(push.sample_index as f32 / push.max_samples as f32);
        dispatch(app, &shader, as_bytes(&push), groups_x);
    }

    let elapsed = start.elapsed().as_secs_f32();
    app.benchmarks.push(("Light Probes Bake", elapsed));

    let mut staging = read_probes(app, &probes_buffer);
    shader.destroy(&app.vk);
    staging.destroy(&app.vk);
    probes_buffer.destroy(&app.vk);
}

fn read_probes(app: &Glim, probes_buffer: &Buffer) -> Buffer {
    let staging = Buffer::empty(
        &app.vk,
        "Staging Buffer Light Probes".to_owned(),
        probes_buffer.bytes,
        vk::BufferUsageFlags::TRANSFER_DST,
        vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT,
    );

    let cmd = app.vk.begin_single_use_cmd();
    let region = vk::BufferCopy {
        src_offset: 0,
        dst_offset: 0,
        size: probes_buffer.bytes,
    };
    unsafe {
        app.vk
            .device
            .cmd_copy_buffer(cmd, probes_buffer.buffer, staging.buffer, &[region])
    };
    app.vk.end_single_use_cmd(cmd);

    // probe occlusion light indices point into the sorted gpu lights, remap them to the source light order
    if !app.cpu_lights_source_index.is_empty() {
        let probes = unsafe {
            std::slice::from_raw_parts_mut(staging.ptr as *mut SHProbeL2, app.probes.len())
        };
        let source_index = &app.cpu_lights_source_index;

        for probe in probes {
            probe.occlusion_light0 = remap_light_index(source_index, probe.occlusion_light0);
            probe.occlusion_light1 = remap_light_index(source_index, probe.occlusion_light1);
            probe.occlusion_light2 = remap_light_index(source_index, probe.occlusion_light2);
            probe.occlusion_light3 = remap_light_index(source_index, probe.occlusion_light3);
        }
    }

    let readback_data = LightprobesReadbackData {
        probes: staging.ptr as *const SHProbeL2,
        pixels_count: app.probes.len() as u32,
    };

    (app.config.lightprobes_read_callback)(readback_data);
    staging
}
