// Copyright (c) 2026 克里斯提亚娜
// Run individual AUDIT_CASE / AUDIT_MODE pairs in separate processes (global preview host).
// The two planes face one another. The camera sees only the plane at z=0.
#[test]
#[ignore = "runs a Vulkan fixture with a case selected by the test runner"]
fn preview_room() {
    use crate::preview::PreviewStats;
    use crate::preview_external::*;
    use std::time::{Duration, Instant};
    let case = std::env::var("AUDIT_CASE").unwrap();
    let optics = case.contains("_opt");
    let panes = if !optics || case.contains("open") {
        0
    } else if case.contains("stack") {
        2
    } else {
        1
    };
    let preview = std::env::var("AUDIT_MODE").unwrap() == "preview";
    let mut c = make_config();
    c.is_preview = preview;
    c.vulkan_validation_layers = false;
    c.hardware_rt = !case.ends_with("_sw");
    c.preview_settings.width = 64;
    c.preview_settings.height = 64;
    c.camera_position = Vec3::Z;
    if case.contains("shift") {
        c.camera_position.x = 0.125;
    }
    c.camera_forward = Vec3::NEG_Z;
    c.bounce_count = if case.starts_with("zero") { 0 } else { 1 };
    let emit = case.starts_with("emit");
    if emit {
        c.bounce_count = 0;
        c.light_tree = !case.contains("notree");
    }
    if case.starts_with("bounce2") {
        c.bounce_count = 2;
    }
    if case.starts_with("bounce5") {
        c.bounce_count = 5;
    }
    c.direct_light_samples = 8;
    const PREVIEW_SAMPLES: u32 = 128;
    c.direct_emission_samples = PREVIEW_SAMPLES;
    c.indirect_samples = 128;
    c.probe_samples = 256;
    c.indirect_intensity = if case.contains("off") {
        0.0
    } else if case.contains("double") {
        2.0
    } else {
        1.0
    };
    c.ao_intensity = if case.contains("ao") { 1.0 } else { 0.0 };
    c.ao_range = 4.0;
    if case.contains("short") {
        c.ao_range = 1.9;
    }
    c.antialiasing = false;
    c.leak_detection = false;
    c.lightmap_mode = LightmapMode::NonDirectional;
    let output = format!("temp/preview-room/{}_{}", case, preview);
    std::fs::create_dir_all(&output).unwrap();
    let app = app_new(c, FfiString::new(&output));
    assert!(!app.is_null());
    let n = 64;
    let mut albedo = vec![255u8; n * n * 4];
    if panes > 0 && !case.contains("clear") {
        for (i, pixel) in albedo.chunks_exact_mut(4).enumerate() {
            if (30..34).contains(&(i % n)) {
                pixel.copy_from_slice(&[128, 192, 255, 255]);
            }
        }
    }
    if case.starts_with("color") {
        for (i, pixel) in albedo.chunks_exact_mut(4).enumerate() {
            if i % n >= n / 2 {
                pixel.copy_from_slice(&[128, 225, 40, 255]);
            }
        }
    }
    if case.starts_with("sky") {
        let pixels = [0.625_f32, 0.25, 0.5, 1.0].repeat(6 * 8 * 8);
        app_set_skybox(app, pixels.as_ptr(), pixels.len() as u32, 8, 8);
    }
    let mut emission = vec![0u8; n * n * 4];
    if emit {
        // Exact encodings for 1 and 2^-13 avoid the upstream test helper.
        let e: u32 = if case.contains("bright") { 15 } else { 2 };
        let rgb = ((e << 6) | (e << 17) | (e << 27)).to_le_bytes();
        for i in 0..n * n {
            if i % n >= n / 2 {
                emission[i * 4..i * 4 + 4].copy_from_slice(&rgb);
            }
        }
    }
    let settings = LightmapSettings {
        width: n as u32,
        height: n as u32,
        denoise: false,
        dilate: false,
        fix_seams: false,
        discard: false,
    };
    app_add_lightmap_group(
        app,
        settings,
        albedo.as_ptr(),
        albedo.len() as u32,
        emission.as_ptr(),
        emission.len() as u32,
        FfiString::new("0"),
        FfiString::new("1"),
        FfiString::new("2"),
    );
    let mut vertices = vec![];
    let mut normals = vec![];
    let mut uvs = vec![];
    for j in 0..2 {
        for (x, y) in [(0., 0.), (1., 0.), (1., 1.), (0., 1.)] {
            vertices.push(Vec3::new(x * 40. - 20., y * 40. - 20., 2. * j as f32));
            normals.push(if j == 0 { Vec3::Z } else { Vec3::NEG_Z });
            uvs.push(Vec2::new(0.025 + 0.5 * j as f32 + 0.45 * x, 0.05 + 0.9 * y));
        }
    }
    let tangents = [[1.0f32, 0., 0., 1.]; 8];
    let mut indices = [0u32, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6];
    let mut index_count = 12;
    if case.contains("flip") {
        indices[..6].copy_from_slice(&[0, 1, 3, 1, 2, 3]);
    } else if case.contains("single") {
        vertices[2].x = 0.0;
        vertices[2].y = 35.0;
        index_count = 3;
    } else if case.starts_with("sky") || (optics && case.starts_with("direct")) {
        index_count = 6;
    }
    app_add_mesh(
        app,
        FfiMesh {
            vertices: vertices.as_ptr(),
            normals: normals.as_ptr(),
            lightmap_uvs: uvs.as_ptr(),
            main_uvs: uvs.as_ptr(),
            tangents: tangents.as_ptr(),
            indices: indices.as_ptr(),
            vertices_length: 8,
            indices_length: index_count,
            lightmap_group: 0,
            backface_gi: false,
            emissive: emit,
            fix_seams: false,
            transparent: false,
            no_shadows: false,
            alpha_index: -1,
            alpha_wrap: false,
            cutoff: 0.5,
            alpha_blend: false,
            alpha_intensity: 1.0,
            transmission: 0.,
            emission_multiplier: 1.,
            shadow_terminator: false,
        },
    );
    // The primary camera sees the receiver at z=0. The light and the
    // opposite wall are behind the panes, as seen from the receiver.
    for layer in 0..panes {
        let z = 1.25 + layer as f32 * 0.25;
        let p = [
            Vec3::new(-48., -48., z),
            Vec3::new(48., -48., z),
            Vec3::new(48., 48., z),
            Vec3::new(-48., 48., z),
        ];
        let norm = [Vec3::NEG_Z; 4];
        let y = 0.05 + 0.5 * layer as f32;
        let uv = [
            Vec2::new(0.478, y),
            Vec2::new(0.522, y),
            Vec2::new(0.522, y + 0.4),
            Vec2::new(0.478, y + 0.4),
        ];
        let tr = if case.contains("alt") {
            [0u32, 3, 1, 1, 3, 2]
        } else {
            [0u32, 2, 1, 0, 3, 2]
        };
        let coverage = if case.contains("half") {
            0.5
        } else if case.contains("fade49") {
            0.49
        } else if case.contains("fade51") {
            0.51
        } else {
            1.0
        };
        app_add_mesh(
            app,
            FfiMesh {
                vertices: p.as_ptr(),
                normals: norm.as_ptr(),
                lightmap_uvs: uv.as_ptr(),
                main_uvs: uv.as_ptr(),
                tangents: tangents.as_ptr(),
                indices: tr.as_ptr(),
                vertices_length: 4,
                indices_length: 6,
                lightmap_group: 0,
                backface_gi: false,
                emissive: false,
                fix_seams: false,
                transparent: true,
                no_shadows: false,
                alpha_index: -1,
                alpha_wrap: false,
                cutoff: 0.5,
                alpha_blend: true,
                alpha_intensity: coverage,
                transmission: if case.contains("fade") {
                    0.0
                } else if case.contains("partial") {
                    0.5
                } else {
                    1.0
                },
                emission_multiplier: 1.,
                shadow_terminator: false,
            },
        );
    }
    // A small back-facing sheet acts as a binary visibility indicator.
    if case.contains("sheet") {
        let z = if case.contains("near") { 0.9995 } else { 0.998 };
        let p = [
            Vec3::new(-0.1, -0.1, z),
            Vec3::new(0., 0.1, z),
            Vec3::new(0.1, -0.1, z),
        ];
        let norm = [Vec3::NEG_Z; 3];
        let uv = [
            Vec2::new(0.48, 0.01),
            Vec2::new(0.50, 0.03),
            Vec2::new(0.52, 0.01),
        ];
        let tr = [0u32, 1, 2];
        let blend = case.contains("alpha");
        app_add_mesh(
            app,
            FfiMesh {
                vertices: p.as_ptr(),
                normals: norm.as_ptr(),
                lightmap_uvs: uv.as_ptr(),
                main_uvs: uv.as_ptr(),
                tangents: tangents.as_ptr(),
                indices: tr.as_ptr(),
                vertices_length: 3,
                indices_length: 3,
                lightmap_group: 0,
                backface_gi: false,
                emissive: false,
                fix_seams: false,
                transparent: blend,
                no_shadows: false,
                alpha_index: -1,
                alpha_wrap: false,
                cutoff: 0.5,
                alpha_blend: blend,
                alpha_intensity: if case.contains("49") { 0.49 } else { 0.51 },
                transmission: 0.,
                emission_multiplier: 1.,
                shadow_terminator: false,
            },
        );
    }
    if emit && !case.contains("open") && !optics {
        let p = [
            Vec3::new(-24., -24., 1.),
            Vec3::new(24., -24., 1.),
            Vec3::new(24., 24., 1.),
            Vec3::new(-24., 24., 1.),
        ];
        let norm = [Vec3::NEG_Z; 4];
        let uv = [
            Vec2::new(0.01, 0.005),
            Vec2::new(0.47, 0.005),
            Vec2::new(0.47, 0.04),
            Vec2::new(0.01, 0.04),
        ];
        let tr = [0u32, 2, 1, 0, 3, 2];
        app_add_mesh(
            app,
            FfiMesh {
                vertices: p.as_ptr(),
                normals: norm.as_ptr(),
                lightmap_uvs: uv.as_ptr(),
                main_uvs: uv.as_ptr(),
                tangents: tangents.as_ptr(),
                indices: tr.as_ptr(),
                vertices_length: 4,
                indices_length: 6,
                lightmap_group: 0,
                backface_gi: false,
                emissive: false,
                fix_seams: false,
                transparent: false,
                no_shadows: false,
                alpha_index: -1,
                alpha_wrap: false,
                cutoff: 0.5,
                alpha_blend: false,
                alpha_intensity: 1.,
                transmission: 0.,
                emission_multiplier: 1.,
                shadow_terminator: false,
            },
        );
    }
    if !emit && !case.starts_with("sky") {
        app_add_light(
            app,
            Light {
                direction: if case.starts_with("direct") {
                    Vec3::NEG_Z
                } else {
                    Vec3::Z
                },
                cast_shadows: optics && case.starts_with("direct"),
                ..Default::default()
            },
        );
    }
    app_add_probe(app, Vec3::Z * 0.5, 0.);
    let mut values = vec![];
    let mut rgb = Vec3::ZERO;
    let mut red_bounds = (f32::INFINITY, f32::NEG_INFINITY);
    if preview {
        let ptr = app as usize;
        let t = std::thread::spawn(move || app_run(ptr as *mut Glim));
        let start = Instant::now();
        if optics {
            let probe = crate::preview_reflections::Probe {
                origin: [0., 0., 0.5],
                near: 0.01,
                far: 100.,
                background: [0.; 3],
                flags: 2,
            };
            while !unsafe { app_preview_set_reflections(&probe, 1) } {
                assert!(start.elapsed() < Duration::from_secs(20));
                std::thread::sleep(Duration::from_millis(1));
            }
        }
        loop {
            let mut stats = PreviewStats::default();
            app_preview_get_stats(&mut stats);
            if stats.sample_index >= PREVIEW_SAMPLES {
                break;
            }
            assert!(start.elapsed() < Duration::from_secs(20));
            std::thread::sleep(Duration::from_millis(5));
        }
        std::thread::sleep(Duration::from_millis(150));
        let mut f = PreviewFrame {
            pixels: std::ptr::null(),
            width: 0,
            height: 0,
            id: 0,
        };
        let mut faces = crate::preview_reflections::ReflectionInfo::default();
        let mut grid = crate::preview_volumes::VolumeInfo::default();
        assert!(app_preview_acquire_volume_frame(
            &mut f,
            std::ptr::null_mut(),
            &mut faces,
            &mut grid
        ));
        assert_eq!((f.width, f.height), (64, 64));
        let read = |i: usize| {
            let px = unsafe { std::slice::from_raw_parts(f.pixels.add(i), 6) };
            let channel = |n: usize| half::f16::from_le_bytes([px[n], px[n + 1]]).to_f32();
            Vec3::new(channel(0), channel(2), channel(4))
        };
        if optics {
            assert_eq!((faces.count, faces.side, faces.samples), (1, 64, PREVIEW_SAMPLES));
            assert_eq!((grid.count, grid.samples), (1, 256));
            let mut reflected = Vec3::ZERO;
            for y in 28..36 {
                for x in 28..36 {
                    reflected += read((5 * 64 * 64 + y * 64 + x) * 8);
                }
            }
            let volume = unsafe {
                f.pixels
                    .add(7 * 64 * 64 * 8)
                    .cast::<crate::sh::SHProbeL2>()
                    .read_unaligned()
            };
            for (kind, v) in [("REFLECT", reflected / 64.), ("VOLUME", volume.l0)] {
                assert!(v.is_finite());
                println!("{kind} {} {} {}", v.x, v.y, v.z);
            }
        }
        let pixels = unsafe { std::slice::from_raw_parts(f.pixels, 64 * 64 * 8) };
        for y in 28..36 {
            for x in 28..36 {
                let i = (y * 64 + x) * 8;
                rgb += read(i);
                let r = half::f16::from_le_bytes([pixels[i], pixels[i + 1]]).to_f32();
                red_bounds = (red_bounds.0.min(r), red_bounds.1.max(r));
                if r < 0.001 && case.starts_with("direct") {
                    println!("DARK_PIXEL {x} {y}");
                }
                values.push(r);
            }
        }
        app_preview_release_frame();
        if optics && case.starts_with("direct") {
            assert!(
                red_bounds.1 - red_bounds.0 < 0.002,
                "pane seam {red_bounds:?}"
            );
        }
        app_request_cancel();
        t.join().unwrap();
    } else {
        app_run(app);
        let img = image::open(format!("{output}/Lightmap-0_Diffuse.exr"))
            .unwrap()
            .to_rgb32f();
        for y in 28..36 {
            for x in 12..20 {
                values.push(img.get_pixel(x, y)[0]);
                rgb += Vec3::from_array(img.get_pixel(x, y).0);
            }
        }
        println!("reference_lit_plane {}", img.get_pixel(48, 32)[0]);
    }
    app_destroy(app);
    rgb /= 64.;
    assert!(rgb.is_finite());
    println!("RGB {} {} {}", rgb.x, rgb.y, rgb.z);
    println!("DARK {}", values.iter().filter(|&&v| v < 0.001).count());
    assert!(values.iter().all(|v| v.is_finite()));
    println!(
        "RESULT {} {} {:.10}",
        case,
        if preview { "preview" } else { "bake" },
        values.iter().sum::<f32>() / 64.
    );
}
