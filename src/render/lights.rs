//! Light ordering, host updates and emissive triangle uploads.
use crate::{
    Glim,
    bindings::{LIGHT_UPDATE_REQUESTED, Log},
    buffer::Buffer,
    light_tree::{self, LightTriangle},
    lights::{Light, LightType},
    raster::luminance,
    vulkan_context::VulkanContext,
};
use ash::vk::{self, Handle};
use glam::{Vec2, Vec3};
use std::hash::{DefaultHasher, Hash, Hasher};
use std::sync::atomic::Ordering;

fn light_sort_order(light: &Light) -> u8 {
    if light.ty == LightType::Area || light.ty == LightType::Disc {
        1
    } else if light.mixed {
        2
    } else {
        0
    }
}

pub(super) fn initialize_lights(app: &mut Glim) {
    if !app.cpu_lights.is_empty() {
        if !app.config.is_preview {
            // first other lights, then area, then mixed
            // keep the source index, probe occlusion light indices are remapped back to it
            let count = app.cpu_lights.len();

            let mut source_index: Vec<u32> = Vec::with_capacity(count);
            for i in 0..count {
                source_index.push(i as u32);
            }

            let cpu_lights = &app.cpu_lights;
            source_index.sort_unstable_by_key(|&i| light_sort_order(&cpu_lights[i as usize]));

            let mut lights: Vec<Light> = Vec::with_capacity(count);
            for i in 0..count {
                lights.push(app.cpu_lights[source_index[i] as usize]);
            }

            app.cpu_lights = lights;
            app.cpu_lights_source_index = source_index;
        }

        app.upload_lights();
    } else {
        app.gpu_lights = Buffer::empty(
            &app.vk,
            String::from("Lights"),
            std::mem::size_of::<Light>() as vk::DeviceSize,
            vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        );
    }
}

impl Glim {
    pub(super) fn lights_fingerprint(&self) -> u64 {
        let mut h = DefaultHasher::new();
        self.cpu_lights.hash(&mut h);
        h.finish()
    }

    pub(super) fn upload_lights(&mut self) -> bool {
        let fingerprint = self.lights_fingerprint();
        if self.cpu_lights_hash == fingerprint {
            LIGHT_UPDATE_REQUESTED.store(false, Ordering::Release);
            return false;
        }
        if self.cpu_lights.is_empty() {
            self.cpu_lights_hash = fingerprint;
            LIGHT_UPDATE_REQUESTED.store(false, Ordering::Release);
            return true;
        }

        let required = (self.cpu_lights.len() * size_of::<Light>()) as u64;
        if self.gpu_lights_staging.bytes < required {
            // Old device addresses may still be in flight when the list grows.
            if !self.gpu_lights.buffer.is_null() {
                unsafe { self.vk.device.device_wait_idle().unwrap() };
                self.gpu_lights.destroy(&self.vk);
            }
            if !self.gpu_lights_staging.buffer.is_null() {
                self.gpu_lights_staging.destroy(&self.vk);
            }
            let bytes = if self.config.is_preview {
                required.next_power_of_two()
            } else {
                required
            };
            self.gpu_lights_staging = Buffer::empty(
                &self.vk,
                String::from("Lights Staging"),
                bytes,
                vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::TRANSFER_SRC,
                vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT,
            );

            self.gpu_lights = Buffer::empty(
                &self.vk,
                String::from("Lights"),
                bytes,
                vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
                vk::MemoryPropertyFlags::DEVICE_LOCAL,
            );
        }

        let lights: &mut [Light] = unsafe {
            std::slice::from_raw_parts_mut(
                self.gpu_lights_staging.ptr as *mut Light,
                self.cpu_lights.len(),
            )
        };

        unsafe {
            std::ptr::copy_nonoverlapping(
                self.cpu_lights.as_ptr(),
                lights.as_mut_ptr(),
                lights.len(),
            )
        };

        let cmd = self.vk.begin_single_use_cmd();
        unsafe {
            let region = vk::BufferCopy {
                src_offset: 0,
                dst_offset: 0,
                size: required,
            };
            self.vk.device.cmd_copy_buffer(
                cmd,
                self.gpu_lights_staging.buffer,
                self.gpu_lights.buffer,
                &[region],
            );
        }
        self.vk.end_single_use_cmd(cmd);

        self.cpu_lights_hash = fingerprint;

        LIGHT_UPDATE_REQUESTED.store(false, Ordering::Release);
        true
    }
}

fn decode_r11g11b10(packed: u32) -> Vec3 {
    use half::f16;
    let decode = |bits: u32| {
        let v = f16::from_bits(bits as u16).to_f32();
        if v.is_finite() { v } else { 0.0 }
    };
    Vec3::new(
        decode((packed & 0x7ff) << 4),
        decode(((packed >> 11) & 0x7ff) << 4),
        decode(((packed >> 22) & 0x3ff) << 5),
    )
}

pub(super) fn extract_emissive_triangles(app: &mut Glim) {
    fn sample_emission(uv: Vec2, w: u32, h: u32, pixels: &[u8]) -> Vec3 {
        let x = (uv.x * w as f32).clamp(0.0, (w - 1) as f32) as usize;
        let y = (uv.y * h as f32).clamp(0.0, (h - 1) as f32) as usize;
        let index = (y * w as usize + x) * 4;

        let packed = u32::from_le_bytes([
            pixels[index],
            pixels[index + 1],
            pixels[index + 2],
            pixels[index + 3],
        ]);

        decode_r11g11b10(packed)
    }

    let mut light_triangles: Vec<LightTriangle> = Vec::new();
    let mut primitive_base: u32 = 0;

    if app.config.light_tree {
        for mesh in &app.meshes {
            let triangle_count = mesh.indices.len() / 3;

            for (local_id, tri) in mesh.indices.chunks_exact(3).enumerate() {
                let v0 = &mesh.vertices[tri[0] as usize];
                let v1 = &mesh.vertices[tri[1] as usize];
                let v2 = &mesh.vertices[tri[2] as usize];

                if !v0.emissive() {
                    continue;
                }

                let group = &app.groups[v0.group() as usize];
                let (w, h) = (group.settings.width, group.settings.height);
                let pixels = &group.emission_pixels;

                let (uv0, uv1, uv2) = (v0.uv, v1.uv, v2.uv);
                let uvs = [
                    (uv0 + uv1 + uv2) / 3.0,
                    uv0,
                    uv1,
                    uv2,
                    (uv0 + uv1) * 0.5,
                    (uv1 + uv2) * 0.5,
                    (uv2 + uv0) * 0.5,
                ];
                let average: Vec3 = uvs
                    .iter()
                    .map(|&uv| sample_emission(uv, w, h, pixels))
                    .sum::<Vec3>()
                    / uvs.len() as f32
                    * mesh.emission_multiplier(local_id);

                light_triangles.extend(LightTriangle::new(
                    primitive_base + local_id as u32,
                    [v0.position, v1.position, v2.position],
                    luminance(average),
                    v0.backface_gi(),
                ));
            }

            primitive_base += triangle_count as u32;
        }
    }

    let tree = light_tree::build(&light_triangles, primitive_base as usize);

    if app.config.light_tree {
        Log::msg(&format!(
            "Light tree: {} emissive triangles, {} nodes",
            light_triangles.len(),
            tree.nodes.len()
        ));
    }

    let light_tree_nodes = upload_buffer_or_empty(&app.vk, "Light Tree Nodes", &tree.nodes, 64);
    let primitive_to_leaf = upload_buffer_or_empty(
        &app.vk,
        "Light Tree Primitive To Leaf",
        &tree.primitive_to_leaf,
        32,
    );

    app.light_tree_nodes = light_tree_nodes;
    app.primitive_to_leaf = primitive_to_leaf;
    app.emissive_triangles_count = light_triangles.len() as u32;
}

fn upload_buffer_or_empty<T>(
    vk: &VulkanContext,
    name: &str,
    data: &[T],
    empty_size: vk::DeviceSize,
) -> Buffer {
    let usage = vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS;
    let local = vk::MemoryPropertyFlags::DEVICE_LOCAL;
    if data.is_empty() {
        Buffer::empty(vk, name.to_string(), empty_size, usage, local)
    } else {
        Buffer::new(vk, name.to_string(), data, usage, local)
    }
}
