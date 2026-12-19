//! Shared scene setup. Both preview and bake use the same uploads and specialization constants.
mod camera;
mod lights;
pub(super) mod preview;
mod textures;

use crate::{
    Glim,
    bake::render_lightmaps,
    bindings::Log,
    buffer::Buffer,
    mesh::{self, GEOMETRIES_VARIANTS, GpuMesh, create_tlas},
    shader::SpecializationConstants,
    skybox::Skybox,
};
use ash::vk::{self, Handle};
use glam::Vec3;

fn clamp_samples(samples: u32) -> u32 {
    const MAX_SAMPLES: u32 = 65536;
    samples.clamp(0, MAX_SAMPLES)
}

fn clamp_bounces(bounces: u32) -> u32 {
    const MAX_DIMENSIONS: u32 = 256;
    // 2 dimensions for direct + 2 per bounce
    const MAX_BOUNCES: u32 = (MAX_DIMENSIONS - 2) / 2;
    bounces.clamp(0, MAX_BOUNCES)
}

pub(super) fn initialize_render(app: &mut Glim) {
    for mesh in &app.meshes {
        let message = format!(
            "Geometries Group Transparent: {}, Cast Shadows: {}, Vertices: {} Triangles: {}",
            mesh.transparent,
            !mesh.no_shadows,
            mesh.vertices.len(),
            mesh.indices.len() / 3,
        );
        Log::msg(&message);
    }

    // Read emissive texels before texture upload releases their CPU copies.
    lights::extract_emissive_triangles(app);

    // clamp samples and bounces to supported limits
    app.config.probe_samples = clamp_samples(app.config.probe_samples);
    app.config.direct_emission_samples = clamp_samples(app.config.direct_emission_samples);
    app.config.direct_light_samples = clamp_samples(app.config.direct_light_samples);
    app.config.indirect_samples = clamp_samples(app.config.indirect_samples);
    app.config.bounce_count = clamp_bounces(app.config.bounce_count);

    lights::initialize_lights(app);
    let use_ray_query = app.config.hardware_rt && app.vk.as_device.is_some();
    upload_geometry(app, use_ray_query);
    if app.skybox.view().is_null() {
        app.skybox = Skybox::solid(&app.vk, 4, 4, Vec3::new(0.0, 0.0, 0.0));
    }
    textures::upload_textures(app);
    configure_shaders(app, use_ray_query);

    if app.config.is_preview {
        preview::render_preview(app);
    } else {
        render_lightmaps(app)
    }
    unsafe {
        app.vk.device.device_wait_idle().unwrap();
    }
}

fn upload_geometry(app: &mut Glim, use_ray_query: bool) {
    app.gpu_mesh = GpuMesh::new(
        &app.vk,
        &app.meshes,
        use_ray_query,
        &mut app.seams,
        &app.config,
        app.motion_vertices > 0,
    );

    match &app.gpu_mesh.acceleration_structure {
        mesh::AccelerationStructureType::RayQuery(vulkan_as) => {
            app.tlas = create_tlas(&app.vk, &vulkan_as)
        }
        mesh::AccelerationStructureType::BVH { cwbvh } => {
            app.bvh_nodes = Buffer::new(
                &app.vk,
                String::from("BVH Nodes"),
                &cwbvh.nodes,
                vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
                vk::MemoryPropertyFlags::DEVICE_LOCAL,
            );
            app.bvh_triangles = Buffer::new(
                &app.vk,
                String::from("BVH Triangles"),
                &cwbvh.triangles,
                vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::SHADER_DEVICE_ADDRESS,
                vk::MemoryPropertyFlags::DEVICE_LOCAL,
            );
        }
    }
}

fn configure_shaders(app: &mut Glim, use_ray_query: bool) {
    let config = &app.config;

    let mut geometries_offsets = [0; GEOMETRIES_VARIANTS];
    let mut offset = 0;
    for i in 0..GEOMETRIES_VARIANTS {
        geometries_offsets[i] = offset as u32;
        let tri_count = app.meshes[i].indices.len() / 3;
        offset += tri_count;
    }

    app.constants = SpecializationConstants {
        hardware_rt: use_ray_query as u32,
        light_falloff_type: config.light_falloff as u32,
        jitter_barycentrics: app.config.antialiasing as u32,
        emissive_triangles_count: app.emissive_triangles_count,
        ao_samples: app.ao.samples,
        lightmap_group_count: app.groups.len() as u32,
        lightmap_mode: config.lightmap_mode as u32,
        coordinate_system: app.config.coordinate_system as u32,
        skybox_intensity: config.skybox_intensity,
        indirect_intensity: config.indirect_intensity,
        lightprobe_deringing: config.lightprobe_deringing,
        emissive_multiplier: app.config.emissive_multiplier,
        ao_intensity: config.ao_intensity,
        ao_range: config.ao_range,
        backface_texel_start: u32::MAX,
        ao_falloff: app.ao.falloff,
        geometries_0_offset: geometries_offsets[0],
        geometries_1_offset: geometries_offsets[1],
        geometries_2_offset: geometries_offsets[2],
        geometries_3_offset: geometries_offsets[3],
    };
}
