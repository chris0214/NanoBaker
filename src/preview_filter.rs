// Copyright 2026 克里斯提亚娜
//! Static visibility, UV chart borders and a display-only noise filter for
//! live lightmaps. Never feed the display estimate back to the path tracer.
use crate::buffer::Buffer;
use crate::compute_shader::ComputeShader;
use crate::raster::{dilate_texture, rasterize_texels};
use crate::shader::{ShaderBindings, ShaderName, load_compute_shader, update_compute_shader};
use crate::vulkan_context::VulkanContext;
use crate::{Glim, Mesh, as_bytes};
use ash::vk::{self, Handle};
use glam::{Vec2, Vec3, Vec4};
use rayon::prelude::*;

const BORDER: u32 = 1 << 31;
const EMPTY: u32 = u32::MAX;

// The first three words describe the surface hit. Word 4 is a 5x5 neighbor
// mask for real texels, 0 for unused space, or BORDER | source for padding.
type Hit = [u32; 4];

#[derive(Clone, Copy)]
struct Guide {
    chart: u32,
    normal: Vec3,
}

fn root(parent: &mut [u32], mut i: u32) -> u32 {
    while parent[i as usize] != i {
        let next = parent[i as usize];
        parent[i as usize] = parent[next as usize];
        i = next;
    }
    i
}

// Split UVs use separate vertex indices. Connected components keep adjacent
// islands (including different renderers with identical normals) apart.
fn charts(mesh: &Mesh) -> Vec<u32> {
    let mut parent: Vec<u32> = (0..mesh.vertices.len() as u32).collect();
    for t in mesh.indices.chunks_exact(3) {
        let mut a = root(&mut parent, t[0]);
        for &v in &t[1..] {
            let b = root(&mut parent, v);
            parent[a.max(b) as usize] = a.min(b);
            a = a.min(b);
        }
    }
    for i in 0..parent.len() {
        parent[i] = root(&mut parent, i as u32);
    }
    parent
}

fn neighbor_mask(surface: &[Guide], side: usize, i: usize) -> u32 {
    let center = surface[i];
    let (x, y) = (i % side, i / side);
    let mut mask = 0;
    for row in y.saturating_sub(2)..=(y + 2).min(side - 1) {
        for col in x.saturating_sub(2)..=(x + 2).min(side - 1) {
            let neighbor = surface[row * side + col];
            if neighbor.chart == center.chart && neighbor.normal.dot(center.normal) > 0.94 {
                mask |= 1 << ((row + 2 - y) * 5 + (col + 2 - x));
            }
        }
    }
    mask | (1 << 12)
}

// The bake's seam finder pairs edges whose world positions and normals
// match. Let edge texels gather from the other chart too. A random texel
// across a thin strip of padding is never a valid seam partner.
fn match_edges(mesh: &Mesh, guides: &[Guide], size: usize) -> Vec<u32> {
    let mut pairs = vec![EMPTY; guides.len()];
    let mut best = vec![f32::MAX; guides.len()];
    let nearest = |uv: Vec2| {
        let p = uv * size as f32 - Vec2::splat(0.5);
        let (x, y) = (p.x.round() as usize, p.y.round() as usize);
        let mut answer = None;
        let mut score = 1.001;
        for row in y.saturating_sub(1)..=y.saturating_add(1).min(size - 1) {
            for col in x.saturating_sub(1)..=x.saturating_add(1).min(size - 1) {
                let j = row * size + col;
                let d = p.distance_squared(Vec2::new(col as f32, row as f32));
                if guides[j].chart != EMPTY && d < score {
                    score = d;
                    answer = Some((j, d));
                }
            }
        }
        answer
    };
    for seam in crate::seams::find_seams(mesh, true) {
        for (a, b) in seam.uv_pairs(size as f32 * 1.5) {
            let (Some((i, da)), Some((j, db))) = (nearest(a), nearest(b)) else {
                continue;
            };
            if i == j || guides[i].normal.dot(guides[j].normal) < 0.94 {
                continue;
            }
            for (from, to) in [(i, j), (j, i)] {
                if da + db < best[from] || (da + db == best[from] && (to as u32) < pairs[from]) {
                    best[from] = da + db;
                    pairs[from] = to as u32;
                }
            }
        }
    }
    pairs
}

fn visibility(app: &Glim, size: usize) -> (Vec<Hit>, Vec<u32>) {
    let mesh = &app.gpu_mesh.merged_mesh;
    let texels = rasterize_texels(
        mesh,
        &app.groups,
        app.config.coverage_min_threshold.clamp(0.0, 1.0),
        app.config.coverage_max_samples.clamp(1, 32),
    );
    let mut hits = vec![[0, 0, u32::MAX, 0]; size * size];
    // Let the same dilation rule as the final bake choose the owner of each
    // border texel. Even the last 2048² index is exact in f32 (22 bits).
    let mut owners = vec![Vec4::ZERO; hits.len()];
    for (t, &coverage) in texels.visibility[..texels.front_count]
        .iter()
        .zip(&texels.coverage)
    {
        let i = (size - 1 - t.y as usize) * size + t.x as usize;
        // The rasterizer orders intersecting triangles by coverage.
        if hits[i][2] == u32::MAX {
            hits[i] = [t.bary.x.to_bits(), t.bary.y.to_bits(), t.primitive_id, 0];
        }
        owners[i].x = i as f32;
        owners[i].w += coverage;
    }
    drop(texels);
    let mut valid = vec![false; hits.len()];
    dilate_texture(&mut owners, &mut valid, size, 2);
    let ids = charts(mesh);
    let guides: Vec<Guide> = hits
        .par_iter()
        .map(|hit| {
            if hit[2] == EMPTY {
                return Guide {
                    chart: EMPTY,
                    normal: Vec3::ZERO,
                };
            }
            let start = hit[2] as usize * 3;
            let tri = &mesh.indices[start..start + 3];
            let n = |k: usize| mesh.vertices[tri[k] as usize].decode_normal();
            let (u, v) = (f32::from_bits(hit[0]), f32::from_bits(hit[1]));
            Guide {
                chart: ids[tri[0] as usize],
                normal: (n(0) * (1.0 - u - v) + n(1) * u + n(2) * v).normalize_or_zero(),
            }
        })
        .collect();
    hits.par_iter_mut().enumerate().for_each(|(i, hit)| {
        hit[3] = if !valid[i] {
            0
        } else if owners[i].w == 0.0 {
            BORDER | owners[i].x as u32
        } else {
            neighbor_mask(&guides, size, i)
        };
    });
    drop(owners);
    drop(valid);
    drop(ids);
    let pairs = if app.groups[0].settings.fix_seams {
        match_edges(mesh, &guides, size)
    } else {
        vec![EMPTY; hits.len()]
    };
    (hits, pairs)
}

#[repr(C)]
struct FilterPush {
    hits: vk::DeviceAddress,
    moments: vk::DeviceAddress,
    pairs: vk::DeviceAddress,
    side: u32,
    samples: u32,
}
const _: () = assert!(size_of::<FilterPush>() == 32);

pub struct Atlas {
    pub hits: Buffer,
    pub moments: Buffer,
    pub denoise: bool,
    pairs: Buffer,
    shader: ComputeShader,
}

impl Atlas {
    pub fn pending() -> Self {
        Self {
            hits: Buffer::null(),
            moments: Buffer::null(),
            pairs: Buffer::null(),
            denoise: true,
            shader: ComputeShader::null(),
        }
    }

    pub fn initialize(&mut self, app: &Glim) {
        let side = app.groups[0].settings.width;
        let (hits, pairs) = visibility(app, side as usize);
        self.pairs = Buffer::new(
            &app.vk,
            "Live lightmap seam links".into(),
            &pairs,
            vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        );
        self.hits = Buffer::new(
            &app.vk,
            "Live lightmap visibility".into(),
            &hits,
            vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        );
        // Two float4s per texel. The first sample replaces all prior moments.
        self.moments = Buffer::empty(
            &app.vk,
            "Live lightmap radiance and moments".into(),
            u64::from(side) * u64::from(side) * 32,
            vk::BufferUsageFlags::STORAGE_BUFFER | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        );
        let bindings = ShaderBindings {
            preview_diffuse: app.render_target.diffuse.view(),
            ..Default::default()
        };
        self.shader = load_compute_shader(
            &app.vk,
            ShaderName::PreviewFilter,
            &app.constants,
            &bindings,
            size_of::<FilterPush>(),
        );
        update_compute_shader(&app.vk, &self.shader, &bindings);
    }

    pub fn record(&self, vk: &VulkanContext, cmd: vk::CommandBuffer, side: u32, samples: u32) {
        let shader = &self.shader;
        let push = FilterPush {
            hits: self.hits.gpu_address,
            moments: self.moments.gpu_address,
            pairs: self.pairs.gpu_address,
            side,
            samples: if self.denoise { samples } else { 0 },
        };
        let compute = vk::PipelineStageFlags::COMPUTE_SHADER;
        let bind = vk::PipelineBindPoint::COMPUTE;
        let barrier = vk::MemoryBarrier::default()
            .src_access_mask(vk::AccessFlags::SHADER_WRITE)
            .dst_access_mask(vk::AccessFlags::SHADER_READ | vk::AccessFlags::SHADER_WRITE);
        unsafe {
            vk.device.cmd_pipeline_barrier(
                cmd,
                compute,
                compute,
                vk::DependencyFlags::empty(),
                &[barrier],
                &[],
                &[],
            );
            vk.device.cmd_bind_pipeline(cmd, bind, shader.pipeline);
            vk.device.cmd_bind_descriptor_sets(
                cmd,
                bind,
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
                as_bytes(&push),
            );
            vk.device
                .cmd_dispatch(cmd, side.div_ceil(8), side.div_ceil(8), 1);
        }
    }

    pub fn destroy(&mut self, vk: &VulkanContext) {
        if !self.shader.pipeline.is_null() {
            self.shader.destroy(vk);
        }
        if !self.hits.buffer.is_null() {
            self.hits.destroy(vk);
        }
        if !self.moments.buffer.is_null() {
            self.moments.destroy(vk);
        }
        if !self.pairs.buffer.is_null() {
            self.pairs.destroy(vk);
        }
    }
}
