//! Host input, accumulation and presentation. GPU recording lives in camera.rs.
use super::{
    camera::{render_sample_camera, update_render_target},
    clamp_bounces, clamp_samples,
};
use crate::{
    Glim,
    bindings::{LIGHT_UPDATE_READY, LIGHT_UPDATE_REQUESTED, Log},
    lights::Light,
    mesh,
    preview::{
        HostFrame, PreviewHost, PreviewLighting, PreviewStats, apply_host_camera, update_camera,
    },
    shader::{
        PreviewPushConstants, ShaderBindings, ShaderName, load_compute_shader,
        update_compute_shader,
    },
};
use ash::vk::Handle;
use std::{
    io::{self, Write},
    mem,
    sync::atomic::Ordering,
    time::{Duration, Instant},
};

fn bind_preview_shader(app: &mut Glim) {
    let shader_bindings = ShaderBindings {
        tlas: app.tlas.acceleration_structure,
        albedos: &app.albedo_array.views(),
        emissions: &app.emission_array.views(),
        skybox: app.skybox.view(),
        skybox_sampler: app.skybox.sampler(),
        visibility: app.render_target.visibility.view,
        preview_diffuse: app.render_target.diffuse.view(),
        cookies: &app.cookie_array.views(),
        alphas: &app.alphas_array.views(),
        linear_sampler: app.linear_sampler,
    };

    if app.preview_shader.pipeline.is_null() {
        app.preview_shader = load_compute_shader(
            &app.vk,
            ShaderName::Preview,
            &app.constants,
            &shader_bindings,
            size_of::<PreviewPushConstants>(),
        );
    }
    update_compute_shader(&app.vk, &app.preview_shader, &shader_bindings);
}

// The screen path dispatches, bounds-checks and copies the active rectangle,
// including the surround strip. Keep capacity for a 2/3 drag and its return,
// but give large windows' allocations back after a substantial downsize.
pub(crate) fn screen_rect_fits(capacity: [u32; 2], active: [u32; 2]) -> bool {
    capacity
        .iter()
        .zip(active)
        .all(|(&cap, n)| n != 0 && n <= cap && n >= cap.div_ceil(2))
}

fn resize_preview(app: &mut Glim, push: &mut PreviewPushConstants, width: u32, height: u32) {
    app.config.preview_settings.width = width;
    app.config.preview_settings.height = height;
    push.resolution = [width, height];

    if push.atlas_mode == 2
        && [&app.render_target.visibility, &app.render_target.diffuse]
            .iter()
            .all(|t| !t.image.is_null() && screen_rect_fits([t.width, t.height], push.resolution))
    {
        // No descriptor or image lifetime changes. Reinitialize every active
        // pixel before accumulating, even when only the dimensions changed.
        app.preview_initialized = false;
        return;
    }

    unsafe { app.vk.device.device_wait_idle().unwrap() };
    let preview_settings = app.config.preview_settings.clone();
    update_render_target(app, &preview_settings);
    bind_preview_shader(app);
}

fn update_settings(app: &mut Glim, push: &mut PreviewPushConstants, frame: &HostFrame) {
    if let Some(settings) = &frame.settings {
        app.config.throttle_preview_ms = settings.throttle_ms;

        let sample_count = clamp_samples(settings.sample_count.max(1));
        let bounce_count = clamp_bounces(settings.bounce_count);
        if (sample_count, bounce_count) != (push.sample_count, push.bounce_count) {
            app.config.direct_emission_samples = sample_count;
            app.config.bounce_count = bounce_count;
            push.sample_count = sample_count;
            push.bounce_count = bounce_count;
            push.surround_samples = 0;
            app.preview_initialized = false;
        }
    }

    if let Some(lighting) = frame.lighting {
        if lighting != push.lighting {
            push.lighting = lighting;
            push.surround_samples = 0;
            app.preview_initialized = false;
        }
    }
}

fn update_view(
    app: &mut Glim,
    push: &mut PreviewPushConstants,
    frame: &HostFrame,
    screen_view: &mut u64,
    delta_time: f32,
) {
    if let Some((view, _)) = frame.screen {
        push.atlas_mode = 2;
        if push.surround_face != frame.surround_face {
            push.surround_face = frame.surround_face;
            push.surround_samples = 0;
            app.preview_initialized = false;
        }
        if *screen_view != view {
            // Never blend samples from a previous light or camera.
            // apply_host_camera handles actual visibility changes.
            push.sample_index = 0;
            *screen_view = view;
        }
    }
    match &frame.camera {
        Some(camera) => apply_host_camera(app, camera),
        None => update_camera(app, &frame.input, delta_time),
    }
}

fn update_lights(
    app: &mut Glim,
    push: &mut PreviewPushConstants,
    snapshot: Option<Vec<Light>>,
    inline_lights: &mut bool,
) -> bool {
    let has_snapshot = snapshot.is_some();
    if let Some(mut lights) = snapshot {
        for light in &mut lights {
            light.to_renderer_space(app.config.coordinate_system);
        }
        app.cpu_lights = lights;
    }
    let mut lights_changed = false;
    if has_snapshot || LIGHT_UPDATE_REQUESTED.load(Ordering::Acquire) {
        let bytes = mem::size_of_val(app.cpu_lights.as_slice());
        // The editor supplies complete snapshots. Use the current frame's
        // command buffer for small updates, without draining the queue.
        if has_snapshot && bytes > 0 && bytes <= 65536 && bytes as u64 <= app.gpu_lights.bytes {
            let fingerprint = app.lights_fingerprint();
            lights_changed = fingerprint != app.cpu_lights_hash;
            *inline_lights |= lights_changed;
            app.cpu_lights_hash = fingerprint;
            LIGHT_UPDATE_REQUESTED.store(false, Ordering::Release);
        } else {
            lights_changed = app.upload_lights();
            *inline_lights = false;
        }
        push.light_count = app.cpu_lights.len() as u32;
        push.lights = app.gpu_lights.gpu_address;
    }
    lights_changed
}

fn prepare_preview(
    app: &mut Glim,
    host: &mut dyn PreviewHost,
    atlas_size: Option<(u32, u32)>,
) -> PreviewPushConstants {
    let (width, height) = atlas_size.unwrap_or_else(|| host.size(&app.vk));
    app.config.preview_settings.width = width.max(1);
    app.config.preview_settings.height = height.max(1);

    let preview_settings = app.config.preview_settings.clone();
    update_render_target(app, &preview_settings);
    bind_preview_shader(app);

    if let Some(mut atlas) = app.preview_atlas.take() {
        atlas.initialize(app);
        app.preview_atlas = Some(atlas);
    }
    host.prepare_volumes(app);
    PreviewPushConstants {
        rt: app.rt_data(),
        sample_index: 0,
        sample_count: app.config.direct_emission_samples,
        light_count: app.cpu_lights.len() as u32,
        bounce_count: app.config.bounce_count,
        resolution: [
            app.config.preview_settings.width,
            app.config.preview_settings.height,
        ],
        lights: app.gpu_lights.gpu_address,
        lighting: PreviewLighting {
            indirect_intensity: app.config.indirect_intensity,
            ao_intensity: app.config.ao_intensity,
            ao_range: app.config.ao_range,
        },
        atlas_mode: atlas_size.is_some() as u32,
        moments: app
            .preview_atlas
            .as_ref()
            .map_or(0, |a| a.moments.gpu_address),
        surround_face: 0,
        surround_samples: 0,
    }
}

fn update_surround(
    app: &Glim,
    push: &mut PreviewPushConstants,
    lights_changed: bool,
    surround_origin: &mut glam::Vec3,
) {
    // Cube rays are world-aligned. The SceneView pivot calculation has
    // sub-millimetre rounding noise, so compare against the original eye,
    // not the previous tick. Translation and light edits invalidate it.
    if push.surround_face > 0
        && (lights_changed
            || push.surround_samples == 0
            || app.camera.position.distance_squared(*surround_origin) > 1.0e-8)
    {
        push.surround_samples = 0;
        *surround_origin = app.camera.position;
    }
}

pub(super) fn render_preview(app: &mut Glim) {
    let Some(mut host) = app.preview_host.take() else {
        Log::msg("preview has no host");
        return;
    };

    let atlas_size = app.preview_atlas.is_some().then(|| {
        let size = app.groups[0].settings.width;
        (size, size)
    });
    let mut push = prepare_preview(app, host.as_mut(), atlas_size);
    let mut previous_time = Instant::now();

    let mut bake_start_time = Instant::now();
    let mut bake_complete_printed = false;

    let hardware_rt = app.config.hardware_rt && app.vk.as_device.is_some();

    LIGHT_UPDATE_READY.store(true, Ordering::Release);

    let mut inline_lights = false;
    let mut motion = mesh::motion::Changes::new();
    let mut screen_view = 0;
    let mut surround_origin = app.camera.position;
    loop {
        let mut frame = host.begin_frame(app);
        if !app.preview_initialized { push.surround_samples = 0; }
        if frame.close {
            break;
        }
        if !frame.motion.is_empty() {
            motion.extend(mem::take(&mut frame.motion));
            app.preview_initialized = false;
            push.surround_samples = 0;
        }

        Log::progress(push.sample_index as f32 / push.sample_count as f32);

        let now = Instant::now();
        let delta_time = now.duration_since(previous_time).as_secs_f32();

        update_settings(app, &mut push, &frame);
        if atlas_size.is_none() {
            update_view(app, &mut push, &frame, &mut screen_view, delta_time);
        }
        let lights_changed = update_lights(app, &mut push, frame.lights, &mut inline_lights);

        let (width, height) = atlas_size.unwrap_or_else(|| host.size(&app.vk));
        if width == 0 || height == 0 {
            // minimized
            std::thread::sleep(Duration::from_millis(16));
            previous_time = now;
            continue;
        }

        if (width, height)
            != (
                app.config.preview_settings.width,
                app.config.preview_settings.height,
            )
        {
            resize_preview(app, &mut push, width, height);
            push.surround_samples = 0;
        }

        update_surround(app, &mut push, lights_changed, &mut surround_origin);

        if !app.preview_initialized || lights_changed {
            push.sample_index = 0;
            bake_start_time = Instant::now();
            bake_complete_printed = false;
        }

        // Repainting an unchanged image must not consume another sample.
        // The next request or a lamp update wakes this wait immediately.
        if push.atlas_mode == 2
            && frame
                .screen
                .is_some_and(|(_, step)| push.sample_index >= step.min(push.sample_count))
        {
            host.pace(&app.vk, Duration::from_millis(8));
            continue;
        }

        // render finished
        if push.sample_index >= push.sample_count {
            host.pace(&app.vk, Duration::from_millis(16));
            if !bake_complete_printed {
                io::stdout().flush().unwrap();
                let bake_time = now.duration_since(bake_start_time).as_secs_f32();
                println!("bake complete in {}s", bake_time);
                bake_complete_printed = true;
            }
        }

        if !render_sample_camera(
            app,
            host.as_mut(),
            &mut push,
            inline_lights,
            frame.atlas_denoise,
            &motion,
        ) {
            // output out of date, the size is queried again next iteration
            continue;
        }
        inline_lights = false;
        motion.clear();

        host.end_frame(&PreviewStats {
            sample_index: push.sample_index,
            sample_count: push.sample_count,
            width: app.config.preview_settings.width,
            // The transport's auxiliary rows are not part of the viewport.
            height: app.config.preview_settings.height - push.surround_face,
            light_count: push.light_count,
            hardware_rt,
        });

        // sleep for whatever is left of this iteration's frame time, measured from its own start
        let deadline = now + Duration::from_millis(app.config.throttle_preview_ms as u64);
        host.pace(&app.vk, deadline.saturating_duration_since(Instant::now()));

        previous_time = now;
    }

    unsafe { app.vk.device.device_wait_idle().unwrap() };
    host.destroy(&mut app.vk);
}
