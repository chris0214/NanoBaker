//! GPU work for a single camera frame and its render targets.
use crate::{
    Glim, as_bytes,
    bindings::LightmapSettings,
    camera::InitializePreviewPushConstants,
    lights::Light,
    mesh,
    preview::PreviewHost,
    shader::{
        PreviewPushConstants, ShaderBindings, ShaderName, load_compute_shader,
        update_compute_shader,
    },
    texture2d::Texture2D,
};
use ash::vk::{self, Handle};
use std::mem;

fn update_preview_visibility(
    app: &mut Glim,
    cmd: vk::CommandBuffer,
    preview: &PreviewPushConstants,
) {
    let width = app.config.preview_settings.width;
    let height = app.config.preview_settings.height;

    let shader = &app.init_from_camera_shader;

    let push = InitializePreviewPushConstants {
        rt: app.rt_data(),
        camera_position: app.camera.position,
        fov: app.camera.view_scale(),
        camera_direction: app.camera.forward,
        orthographic: app.camera.orthographic() as u32,
        camera_up: app.camera.up,
        // Initialization mode 3 keeps hit distance for the raw motion display
        // filter. Do not change the irradiance, atlas or legacy frame format.
        atlas_mode: if app.motion_vertices != 0 && preview.atlas_mode == 0 {
            3
        } else {
            app.preview_atlas.is_some() as u32
        },
        resolution: [
            app.config.preview_settings.width,
            app.config.preview_settings.height,
        ],
        atlas: app.preview_atlas.as_ref().map_or(0, |a| a.hits.gpu_address),
        surround_face: preview.surround_face,
        surround_samples: preview.surround_samples,
        _padding: [0; 2],
    };

    let push_bytes = as_bytes(&push);

    let visibility = &mut app.render_target.visibility;
    let diffuse = &mut app.render_target.diffuse;

    let vk = &mut app.vk;
    unsafe {
        if visibility.layout() != vk::ImageLayout::GENERAL {
            let barrier = visibility.barrier(
                vk::ImageLayout::GENERAL,
                vk::AccessFlags::default(),
                vk::AccessFlags::SHADER_WRITE,
            );
            vk.device.cmd_pipeline_barrier(
                cmd,
                vk::PipelineStageFlags::TOP_OF_PIPE,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[barrier],
            );
        }

        if diffuse.layout() != vk::ImageLayout::GENERAL {
            let barrier = diffuse.barrier(
                vk::ImageLayout::GENERAL,
                vk::AccessFlags::TRANSFER_READ | vk::AccessFlags::SHADER_WRITE,
                vk::AccessFlags::SHADER_READ | vk::AccessFlags::SHADER_WRITE,
            );
            vk.device.cmd_pipeline_barrier(
                cmd,
                vk::PipelineStageFlags::TRANSFER | vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[barrier],
            );
        }

        vk.device
            .cmd_bind_pipeline(cmd, vk::PipelineBindPoint::COMPUTE, shader.pipeline);

        vk.device.cmd_bind_descriptor_sets(
            cmd,
            vk::PipelineBindPoint::COMPUTE,
            shader.pipeline_layout,
            0,
            &[shader.descriptor_set],
            &[],
        );

        vk.device.cmd_push_constants(
            cmd,
            shader.pipeline_layout,
            vk::ShaderStageFlags::COMPUTE,
            0,
            &push_bytes,
        );

        let groups_x = (width + 7) / 8;
        let groups_y = (height + 7) / 8;
        vk.device.cmd_dispatch(cmd, groups_x, groups_y, 1);
    }

    app.preview_initialized = true;
}

fn record_preview_lights(app: &Glim, cmd: vk::CommandBuffer) {
    let device = &app.vk.device;
    let lights = app.cpu_lights.as_slice();
    // Light is the packed 80-byte repr(C) shader payload. vkCmdUpdateBuffer
    // copies the source immediately, so no staging allocation is shared.
    const { assert!(size_of::<Light>() == 80) };
    let data = unsafe {
        std::slice::from_raw_parts(lights.as_ptr().cast::<u8>(), mem::size_of_val(lights))
    };
    debug_assert!(!data.is_empty() && data.len() <= 65536);
    let buffer = app.gpu_lights.buffer;
    let barrier = vk::BufferMemoryBarrier::default()
        .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .buffer(buffer)
        .size(vk::WHOLE_SIZE);
    unsafe {
        device.cmd_pipeline_barrier(
            cmd,
            vk::PipelineStageFlags::COMPUTE_SHADER | vk::PipelineStageFlags::TRANSFER,
            vk::PipelineStageFlags::TRANSFER,
            vk::DependencyFlags::empty(),
            &[],
            &[barrier
                .src_access_mask(vk::AccessFlags::SHADER_READ | vk::AccessFlags::TRANSFER_WRITE)
                .dst_access_mask(vk::AccessFlags::TRANSFER_WRITE)],
            &[],
        );
        device.cmd_update_buffer(cmd, buffer, 0, data);
        device.cmd_pipeline_barrier(
            cmd,
            vk::PipelineStageFlags::TRANSFER,
            vk::PipelineStageFlags::COMPUTE_SHADER,
            vk::DependencyFlags::empty(),
            &[],
            &[barrier
                .src_access_mask(vk::AccessFlags::TRANSFER_WRITE)
                .dst_access_mask(vk::AccessFlags::SHADER_READ)],
            &[],
        );
    }
}

fn sample_batch(app: &Glim, push: &PreviewPushConstants, moving: bool) -> u32 {
    let width = app.config.preview_settings.width;
    let height = app.config.preview_settings.height;
    // A single path leaves conspicuous noise on the broad penumbra
    // of a low-resolution lightmap. Batch the first few samples in
    // one submission, keeping the same order and total sample count.
    // Bound work by map size, light count and depth for responsiveness.
    if (push.atlas_mode == 1 || moving)
        && push.sample_index == 0
        && app.config.hardware_rt
        && app.vk.as_device.is_some()
    {
        let paths = u64::from(width)
            * u64::from(height)
            * (1 + u64::from(push.light_count))
            * (1 + u64::from(push.bounce_count));
        // Keep the mid-sized viewport useful with five lights and three
        // bounces. Larger viewports still fall back to one sample.
        let budget = if moving {
            960 * 640 * 6 * 4 * 3
        } else {
            512 * 512 * 2 * 3 * 8
        };
        ((budget / paths).clamp(1, if moving { 4 } else { 8 }) as u32).min(push.sample_count)
    } else {
        1
    }
}

fn record_samples(
    app: &Glim,
    cmd: vk::CommandBuffer,
    push: &mut PreviewPushConstants,
    moving: bool,
) {
    let vk = &app.vk.device;
    let width = app.config.preview_settings.width;
    let height = app.config.preview_settings.height;
    let batch = sample_batch(app, push, moving);
    unsafe {
        let shader = &app.preview_shader;
        let groups_x = (width + 7) / 8;
        let groups_y = (height + 7) / 8;

        vk.cmd_bind_pipeline(cmd, vk::PipelineBindPoint::COMPUTE, shader.pipeline);
        vk.cmd_bind_descriptor_sets(
            cmd,
            vk::PipelineBindPoint::COMPUTE,
            shader.pipeline_layout,
            0,
            &[shader.descriptor_set],
            &[],
        );
        for pass in 0..batch {
            if pass != 0 {
                vk.cmd_pipeline_barrier(
                    cmd,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::DependencyFlags::empty(),
                    &[sample_barrier()],
                    &[],
                    &[],
                );
            }
            vk.cmd_push_constants(
                cmd,
                shader.pipeline_layout,
                vk::ShaderStageFlags::COMPUTE,
                0,
                as_bytes(push),
            );
            vk.cmd_dispatch(cmd, groups_x, groups_y, 1);
            push.sample_index += 1;
            if push.surround_face > 0 {
                push.surround_samples = (push.surround_samples + 1).min(push.sample_count.min(32));
            }
        }
    }
}

fn sample_barrier() -> vk::MemoryBarrier<'static> {
    vk::MemoryBarrier::default()
        .src_access_mask(vk::AccessFlags::SHADER_WRITE)
        .dst_access_mask(vk::AccessFlags::SHADER_READ | vk::AccessFlags::SHADER_WRITE)
}

fn prepare_sampling(app: &mut Glim, cmd: vk::CommandBuffer) {
    unsafe {
        let vk = &app.vk.device;

        let diffuse = &mut app.render_target.diffuse;

        // Initialization already leaves diffuse in GENERAL. Subsequent samples
        // transition it back from the previous frame's readback layout.
        let barrier = (diffuse.layout() != vk::ImageLayout::GENERAL).then(|| {
            diffuse.barrier(
                vk::ImageLayout::GENERAL,
                vk::AccessFlags::SHADER_WRITE | vk::AccessFlags::TRANSFER_READ,
                vk::AccessFlags::SHADER_READ | vk::AccessFlags::SHADER_WRITE,
            )
        });
        vk.cmd_pipeline_barrier(
            cmd,
            vk::PipelineStageFlags::COMPUTE_SHADER | vk::PipelineStageFlags::TRANSFER,
            vk::PipelineStageFlags::COMPUTE_SHADER,
            vk::DependencyFlags::empty(),
            &[sample_barrier()],
            &[],
            barrier.as_slice(),
        );
    }
}

fn prepare_readback(app: &mut Glim, cmd: vk::CommandBuffer) {
    let vk = &app.vk.device;
    let diffuse = &mut app.render_target.diffuse;
    unsafe {
        let barrier = diffuse.barrier(
            vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
            vk::AccessFlags::SHADER_WRITE,
            vk::AccessFlags::TRANSFER_READ,
        );
        vk.cmd_pipeline_barrier(
            cmd,
            vk::PipelineStageFlags::COMPUTE_SHADER,
            vk::PipelineStageFlags::TRANSFER,
            vk::DependencyFlags::empty(),
            &[],
            &[],
            &[barrier],
        );
    }
}

pub(super) fn render_sample_camera(
    app: &mut Glim,
    host: &mut dyn PreviewHost,
    push: &mut PreviewPushConstants,
    inline_lights: bool,
    atlas_denoise: bool,
    motion: &mesh::motion::Changes,
) -> bool {
    let width = app.config.preview_settings.width;
    let height = app.config.preview_settings.height;

    let Some(cmd) = host.acquire(&mut app.vk, width, height) else {
        return false;
    };

    let begin_info = vk::CommandBufferBeginInfo {
        flags: vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT,
        ..Default::default()
    };

    let mut changed = false;

    unsafe {
        let vk = &app.vk.device;
        vk.reset_command_buffer(cmd, vk::CommandBufferResetFlags::empty())
            .unwrap();

        vk.begin_command_buffer(cmd, &begin_info).unwrap();

        if inline_lights {
            record_preview_lights(app, cmd);
        }
        if !motion.is_empty() {
            mesh::motion::record(app, cmd, motion);
        }

        // Lamp motion resets accumulation only. With a fixed camera the first
        // hit, seed and sky are unchanged. Sample zero overwrites all hit RGB.
        if !app.preview_initialized {
            // The previous frame may still be reading the visibility image.
            vk.cmd_pipeline_barrier(
                cmd,
                vk::PipelineStageFlags::COMPUTE_SHADER | vk::PipelineStageFlags::TRANSFER,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[],
            );
            update_preview_visibility(app, cmd, push);
            changed = true;
        }
    }
    prepare_sampling(app, cmd);
    if push.sample_index < push.sample_count {
        let moving = !motion.is_empty() && push.atlas_mode == 0;
        record_samples(app, cmd, push, moving);
        changed = true;
    }
    // A display toggle can re-filter a finished preview without starting
    // another trace or changing the accumulated lighting.
    if let Some(atlas) = &mut app.preview_atlas {
        if changed || atlas.denoise != atlas_denoise {
            atlas.denoise = atlas_denoise;
            atlas.record(&app.vk, cmd, width, push.sample_index);
            changed = true;
        }
    }

    prepare_readback(app, cmd);

    host.record_reflections(app, cmd, push);
    host.record_output(
        &app.vk,
        cmd,
        app.render_target.diffuse.image(),
        width,
        height,
        changed,
    );

    unsafe { app.vk.device.end_command_buffer(cmd).unwrap() };

    host.submit(&mut app.vk, cmd, width, height)
}

pub(super) fn update_render_target(app: &mut Glim, settings: &LightmapSettings) {
    let (width, height) = if app.config.is_preview {
        (
            app.config.preview_settings.width,
            app.config.preview_settings.height,
        )
    } else {
        (settings.width, settings.height)
    };

    let diffuse = &mut app.render_target.diffuse;
    let visibility = &mut app.render_target.visibility;

    if !diffuse.image().is_null() {
        diffuse.destroy(&app.vk);
    }
    if !visibility.image().is_null() {
        visibility.destroy(&app.vk);
    }

    let diffuse = Texture2D::new(
        &app.vk,
        width,
        height,
        vk::Format::R32G32B32A32_SFLOAT,
        vk::ImageUsageFlags::STORAGE
            | vk::ImageUsageFlags::TRANSFER_SRC
            | vk::ImageUsageFlags::TRANSFER_DST,
        String::from("RT Diffuse"),
    );

    let visibility = {
        let vk = &mut app.vk;

        let visibility = Texture2D::new(
            vk,
            width,
            height,
            vk::Format::R32G32B32A32_SFLOAT,
            vk::ImageUsageFlags::STORAGE
                | vk::ImageUsageFlags::TRANSFER_SRC
                | vk::ImageUsageFlags::TRANSFER_DST
                | vk::ImageUsageFlags::SAMPLED,
            String::from("RT Visibility"),
        );

        let shader_bindings = ShaderBindings {
            tlas: app.tlas.acceleration_structure,
            albedos: &app.albedo_array.views(),
            emissions: &app.emission_array.views(),
            skybox: app.skybox.view(),
            skybox_sampler: app.skybox.sampler(),
            visibility: visibility.view,
            preview_diffuse: diffuse.view(),
            alphas: &app.alphas_array.views(),
            cookies: &app.cookie_array.views(),
            linear_sampler: app.linear_sampler,
        };

        if app.init_from_camera_shader.pipeline.is_null() {
            app.init_from_camera_shader = load_compute_shader(
                &app.vk,
                ShaderName::InitializePreview,
                &app.constants,
                &shader_bindings,
                size_of::<InitializePreviewPushConstants>(),
            );
        }

        update_compute_shader(&app.vk, &app.init_from_camera_shader, &shader_bindings);

        visibility
    };

    app.render_target.diffuse = diffuse;
    app.render_target.visibility = visibility;

    app.preview_initialized = false;
}
