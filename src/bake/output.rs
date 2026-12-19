//! Unpack the GPU result one atlas at a time and write Unity textures.
use crate::{
    Glim,
    bindings::{LightmapMode, LightmapSettings, Log, is_cancelled},
    meta::{MetaType, write_unity_texture_meta},
    oidn::Oidn,
    raster::{
        Texels, block_average_fill, decompact_combined_sh, decompact_color,
        decompact_directional, dilate_texture, encode_directional, render_normals,
    },
    seams::fix_seams,
};
use glam::Vec4;
use std::{
    io::{self, Write},
    path::PathBuf,
    time::Instant,
};

pub(super) fn load_denoiser(app: &Glim, max_resolution: usize) -> Option<Oidn> {
    let mut oidn = app
        .groups
        .iter()
        .any(|group| group.settings.denoise && !group.settings.discard)
        .then(|| {
            Oidn::load()
                .map_err(|err| {
                    Log::msg("Failed to load Open Image Denoise");
                    Log::msg(&err.to_string());
                })
                .ok()
        })
        .flatten();

    if let Some(oidn) = oidn.as_mut() {
        Log::msg(&format!(
            "Open Image Denoise 2.x loaded with device {:?}",
            oidn.device_type()
        ));

        let size = max_resolution * max_resolution * 4 * size_of::<f32>();

        if !oidn.reserve_buffer(size) {
            Log::msg(&format!("OIDN: failed to reserve {} bytes", size));
        }
    }
    oidn
}

// Reuse the largest group's buffers for every texture, including the shadow mask.
struct Pixels {
    buffer: Vec<Vec4>,
    scratch: Vec<Vec4>,
    mask: Vec<bool>,
}

pub(super) fn write_lightmaps(
    app: &mut Glim,
    texels: &Texels,
    source: &[f32],
    ao: &[f32],
    max_resolution: usize,
    oidn: Option<&Oidn>,
) -> Vec<Vec4> {
    let size = max_resolution * max_resolution;
    let mut pixels = Pixels {
        buffer: vec![Vec4::ZERO; size],
        mask: vec![false; size],
        scratch: vec![Vec4::ZERO; size],
    };
    for group_index in 0..app.groups.len() {
        if app.groups[group_index].settings.discard || is_cancelled() {
            continue;
        }
        Log::msg(&format!(
            "Processing Lightmap {}/{}",
            group_index + 1,
            app.groups.len()
        ));
        Log::progress(group_index as f32 / app.groups.len() as f32);
        let visibility = super::occlusion::prepare(
            app, texels, ao, group_index, &mut pixels.buffer, &mut pixels.mask,
        );
        pixels.write_diffuse(app, texels, source, group_index, oidn, &visibility);
        if matches!(
            app.config.lightmap_mode,
            LightmapMode::DominantDirection | LightmapMode::CombinedSH
        ) {
            pixels.write_direction(app, texels, source, group_index, oidn);
        }
    }
    pixels.buffer
}

enum Target {
    Diffuse { protect: bool },
    Direction,
    Mask,
}

const DILATE_FINAL: usize = 1;

impl Pixels {
    fn denoise(
        &mut self,
        oidn: Option<&Oidn>,
        settings: &LightmapSettings,
        target: Target,
    ) -> Option<f32> {
        if !settings.denoise {
            return None;
        }
        let resolution = settings.width as usize;
        // Extend valid texels before denoising to protect chart edges.
        if settings.dilate {
            dilate_texture(&mut self.buffer, &mut self.mask, resolution, 1);
        }
        let Some(oidn) = oidn else {
            Log::msg("<color=red>Denoise Failed</color>");
            return None;
        };
        let start = Instant::now();
        let (directional, protect, label) = match target {
            Target::Diffuse { protect } => (false, protect, "lightmap"),
            Target::Direction => (true, false, "direction"),
            Target::Mask => (false, false, "mask"),
        };
        if oidn.denoise(
            &mut self.buffer,
            &mut self.scratch,
            resolution,
            resolution,
            directional,
            protect,
        ) {
            Some(start.elapsed().as_secs_f32())
        } else {
            Log::msg(&format!(
                "<color=red>Denoise Failed: keeping original {label}</color>"
            ));
            None
        }
    }

    fn write_diffuse(
        &mut self,
        app: &mut Glim,
        texels: &Texels,
        source: &[f32],
        group_index: usize,
        oidn: Option<&Oidn>,
        visibility: &[f32],
    ) {
        let group = &app.groups[group_index];
        let settings = &group.settings;
        let resolution = settings.width as usize;
        let start = Instant::now();
        let offset = if app.config.lightmap_mode == LightmapMode::CombinedSH {
            texels.visibility.len()
        } else {
            0
        };
        decompact_color(&mut self.buffer, texels, &app.gpu_mesh.merged_mesh, group, |i| {
            let base = (i + offset) * 3;
            glam::Vec3::from_slice(&source[base..base + 3])
        });
        let elapsed = start.elapsed().as_secs_f32();
        app.benchmarks.push(("Diffuse Decompact", elapsed));

        let protect = app.finish
            && app.config.lightmap_mode == LightmapMode::NonDirectional
            && app.config.indirect_samples >= 4096;
        if let Some(elapsed) = self.denoise(oidn, settings, Target::Diffuse { protect }) {
            app.benchmarks.push(("Denoise Diffuse", elapsed));
        }
        // Preserve tight contacts even when the diffuse pass needs strong filtering.
        for (pixel, &ao) in self.buffer.iter_mut().zip(visibility) {
            *pixel = (pixel.truncate() * ao).extend(pixel.w);
        }
        let start = Instant::now();
        if settings.dilate {
            dilate_texture(&mut self.buffer, &mut self.mask, resolution, DILATE_FINAL);
        }
        let elapsed = start.elapsed().as_secs_f32();
        app.benchmarks.push(("Diffuse Dilate", elapsed));

        if settings.fix_seams {
            let channels = 3;
            let start = Instant::now();
            fix_seams(
                &mut self.buffer,
                resolution as u32,
                resolution as u32,
                &app.seams,
                app.config.seams_debug,
                group_index as u32,
                channels,
            );
            let elapsed = start.elapsed().as_secs_f32();
            app.benchmarks.push(("Diffuse Fix Seams", elapsed));
        }

        if settings.dilate {
            let start = Instant::now();
            block_average_fill(&mut self.buffer, &mut self.scratch, &self.mask, resolution);
            let elapsed = start.elapsed().as_secs_f32();
            app.benchmarks.push(("Diffuse Block Fill", elapsed));
        }
        self.save_diffuse(app, group_index);
    }

    fn save_diffuse(&self, app: &mut Glim, group_index: usize) {
        let group = &app.groups[group_index];
        let resolution = group.settings.width as usize;
        use exr::prelude::*;
        use half::f16;

        let full_path = app
            .output_dir
            .join(format!("Lightmap-{}_Diffuse.exr", group_index));

        let start = Instant::now();
        let channels = SpecificChannels::rgb(|pos: Vec2<usize>| {
            let x = pos.x();
            let flipped_y = resolution - 1 - pos.y();
            let index = x + flipped_y * resolution;

            (
                f16::from_f32(self.buffer[index].x),
                f16::from_f32(self.buffer[index].y),
                f16::from_f32(self.buffer[index].z),
            )
        });

        let layer = Layer::new(
            (resolution, resolution),
            LayerAttributes::named("diffuse"),
            Encoding::FAST_LOSSLESS,
            channels,
        );

        Image::from_layer(layer)
            .write()
            .to_file(&full_path)
            .unwrap();

        write_unity_texture_meta(MetaType::Diffuse, &full_path, &group.diffuse_guid);

        let elapsed = start.elapsed().as_secs_f32();
        app.benchmarks.push(("Diffuse Save", elapsed));
    }

    fn write_direction(
        &mut self,
        app: &Glim,
        texels: &Texels,
        source: &[f32],
        group_index: usize,
        oidn: Option<&Oidn>,
    ) {
        let group = &app.groups[group_index];
        let settings = &group.settings;
        let resolution = settings.width as usize;
        let directional = app.config.lightmap_mode == LightmapMode::DominantDirection;
        const TANGENT_SPACE: bool = false;
        if directional {
            decompact_directional(
                &mut self.buffer,
                texels,
                source,
                &app.gpu_mesh.merged_mesh,
                group,
                TANGENT_SPACE,
            );
        } else {
            decompact_combined_sh(
                &mut self.buffer,
                texels,
                source,
                &app.gpu_mesh.merged_mesh,
                group,
            );
        }
        self.denoise(
            oidn,
            settings,
            if directional {
                Target::Direction
            } else {
                Target::Mask
            },
        );
        if directional {
            render_normals(&mut self.scratch, texels, &app.gpu_mesh.merged_mesh, group);
        }
        if settings.dilate {
            dilate_texture(&mut self.buffer, &mut self.mask, resolution, DILATE_FINAL);
            if directional {
                dilate_texture(&mut self.scratch, &mut self.mask, resolution, DILATE_FINAL);
            }
        }
        if directional {
            encode_directional(&mut self.buffer, &self.scratch, TANGENT_SPACE);
        }
        if settings.fix_seams {
            let channels = if directional { 4 } else { 3 };
            fix_seams(
                &mut self.buffer,
                resolution as u32,
                resolution as u32,
                &app.seams,
                app.config.seams_debug,
                group_index as u32,
                channels,
            );
        }
        if settings.dilate {
            block_average_fill(&mut self.buffer, &mut self.scratch, &self.mask, resolution);
        }
        let full_path = app
            .output_dir
            .join(format!("Lightmap-{}_Directional.tga", group_index));
        save_tga(
            &full_path,
            resolution,
            resolution,
            &self.buffer,
            directional,
        )
        .unwrap();
        write_unity_texture_meta(MetaType::Directional, &full_path, &group.directional_guid);
    }
}

pub(super) fn save_tga(
    path: &PathBuf,
    w: usize,
    h: usize,
    pixels: &[Vec4],
    alpha: bool,
) -> io::Result<()> {
    use std::fs::File;
    use std::io::BufWriter;

    let mut file = BufWriter::new(File::create(path)?);

    let bits = match alpha {
        true => 32,
        false => 24,
    };

    // TGA header (18 bytes)
    let header: [u8; 18] = [
        0, // ID length
        0, // Color map type
        2, // Image type: uncompressed true-color
        0,
        0,
        0,
        0,
        0, // Color map spec (unused)
        0,
        0, // X origin
        0,
        0, // Y origin
        (w & 0xFF) as u8,
        ((w >> 8) & 0xFF) as u8, // Width
        (h & 0xFF) as u8,
        ((h >> 8) & 0xFF) as u8,         // Height
        bits,                            // Bits per pixel (32 = RGBA)
        if alpha { 0x28 } else { 0x20 }, // top-left origin
    ];
    file.write_all(&header)?;

    if alpha {
        let mut row = vec![0u8; w * 4];
        for y in 0..h {
            for x in 0..w {
                let flipped_y = h - 1 - y;
                let index = x + flipped_y * w;
                let r = (pixels[index].x.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
                let g = (pixels[index].y.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
                let b = (pixels[index].z.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
                let a = (pixels[index].w.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;

                let out = x * 4;
                row[out + 0] = b;
                row[out + 1] = g;
                row[out + 2] = r;
                row[out + 3] = a;
            }
            file.write_all(&row)?;
        }
    } else {
        let mut row = vec![0u8; w * 3];
        for y in 0..h {
            for x in 0..w {
                let flipped_y = h - 1 - y;
                let index = x + flipped_y * w;
                let r = (pixels[index].x.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
                let g = (pixels[index].y.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
                let b = (pixels[index].z.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;

                let out = x * 3;
                row[out + 0] = b;
                row[out + 1] = g;
                row[out + 2] = r;
            }
            file.write_all(&row)?;
        }
    }

    Ok(())
}
