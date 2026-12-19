#![allow(unsafe_op_in_unsafe_fn)]

use ash::vk::{self, Handle};
use std::path::PathBuf;

use crate::{
    bake::probes::adjust_light_probes,
    bindings::{CoordinateSystem, GlimConfig, LightmapSettings, Log, LogCallback, LogType},
    buffer::Buffer,
    camera::Camera,
    compute_shader::ComputeShader,
    lights::Light,
    mesh::{GEOMETRIES_VARIANTS, GpuMesh, Mesh, VulkanAs},
    preview::PreviewHost,
    preview_external::ExternalHost,
    render::{initialize_render, preview::screen_rect_fits},
    seams::Seam,
    sh::SHProbeL2,
    shader::{RayTracingData, SpecializationConstants},
    skybox::Skybox,
    texture_array::TextureArray,
    texture2d::Texture2D,
    vulkan_context::{VulkanConfig, VulkanContext},
};
use glam::Vec3;

mod bake;
mod bindings;
mod buffer;
mod camera;
mod compute_shader;
mod cwbvh;
mod finish;
mod light_tree;
mod lights;
mod mesh;
mod meta;
mod oidn;
mod pack;
mod preview;
mod preview_external;
mod preview_filter;
mod preview_metal;
mod preview_reflections;
mod preview_volumes;
mod raster;
mod render;
mod seams;
mod sh;
mod shader;
mod skybox;
mod test;
mod texture2d;
mod texture_array;
mod vulkan_cmd;
mod vulkan_context;
mod vulkan_swapchain;
#[cfg(any(test, feature = "glfw"))]
mod window;

/// Where the interactive preview is displayed
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum PreviewBackend {
    /// frames are read back and polled by the host application (Unity)
    External,
    /// standalone GLFW window with a swapchain
    #[cfg(any(test, feature = "glfw"))]
    Window,
}

#[unsafe(no_mangle)]
pub extern "C" fn default_logger(data: Log) {
    match data.ty {
        LogType::Info => println!("Message: {}", data.message.from()),
        LogType::Error => panic!("Error: {}", data.message.from()),
        LogType::Progress => {
            use std::io::{self, Write};
            print!("\rProgress: {:.1}%\x1B[K", data.progress * 100.0);
            let _ = io::stdout().flush();
        }
    }
}

pub static mut LOG_CALLBACK: LogCallback = default_logger;

pub struct Glim {
    pub config: GlimConfig,
    pub vk: VulkanContext,
    pub preview_host: Option<Box<dyn PreviewHost>>,
    pub preview_atlas: Option<preview_filter::Atlas>,
    finish: bool,
    ao: bake::occlusion::Settings,
    refine_shadows: bool,
    pub preview_metals: Vec<u32>,

    pub meshes: [Mesh; GEOMETRIES_VARIANTS],

    pub cpu_lights: Vec<Light>,
    // cpu_lights[i] was added as light cpu_lights_source_index[i], empty if not sorted
    pub cpu_lights_source_index: Vec<u32>,
    pub cpu_lights_hash: u64,
    pub motion_vertices: u32,
    pub light_cookies: Vec<TexturePixelsData>,
    pub alphas: Vec<TexturePixelsData>,
    pub emissive_triangles_count: u32,
    pub groups: Vec<LightmapGroup>,
    pub seams: Vec<Seam>,

    pub gpu_mesh: GpuMesh,
    pub gpu_lights: Buffer,
    pub gpu_lights_staging: Buffer,

    pub tlas: VulkanAs,
    pub bvh_nodes: Buffer,
    pub bvh_triangles: Buffer,

    pub camera: Camera,

    pub preview_shader: ComputeShader,
    pub init_from_camera_shader: ComputeShader,
    pub preview_initialized: bool,

    pub probes: Vec<SHProbeL2>,

    pub render_target: RenderTarget,
    pub compacted_visibility: Buffer,

    pub constants: SpecializationConstants,

    pub output_dir: PathBuf,

    pub skybox: Skybox,

    pub albedo_array: TextureArray,
    pub emission_array: TextureArray,
    pub cookie_array: TextureArray,
    pub alphas_array: TextureArray,

    pub linear_sampler: vk::Sampler,

    pub benchmarks: Vec<(&'static str, f32)>,

    pub light_tree_nodes: Buffer,
    pub primitive_to_leaf: Buffer,
}

impl Drop for Glim {
    fn drop(&mut self) {
        if let Some(mut host) = self.preview_host.take() {
            unsafe { self.vk.device.device_wait_idle().unwrap() };
            host.destroy(&mut self.vk);
        }

        if let Some(atlas) = &mut self.preview_atlas {
            atlas.destroy(&self.vk);
        }
        self.albedo_array.destroy(&self.vk);
        self.emission_array.destroy(&self.vk);
        self.cookie_array.destroy(&self.vk);
        self.alphas_array.destroy(&self.vk);

        unsafe { self.vk.device.destroy_sampler(self.linear_sampler, None) };

        let rt = &mut self.render_target;

        if !rt.visibility.image().is_null() {
            rt.visibility.destroy(&self.vk);
        }
        if !rt.diffuse.image().is_null() {
            rt.diffuse.destroy(&self.vk);
        }

        if !self.preview_shader.pipeline.is_null() {
            self.preview_shader.destroy(&self.vk);
        }
        self.gpu_mesh.destroy(&self.vk);

        if !self.bvh_nodes.buffer.is_null() {
            self.bvh_nodes.destroy(&self.vk);
        }
        if !self.bvh_triangles.buffer.is_null() {
            self.bvh_triangles.destroy(&self.vk);
        }

        if !self.tlas.acceleration_structure.is_null() {
            self.tlas.destroy(&self.vk);
        }

        if !self.init_from_camera_shader.pipeline.is_null() {
            self.init_from_camera_shader.destroy(&self.vk);
        }

        if !self.gpu_lights.buffer.is_null() {
            self.gpu_lights.destroy(&self.vk);
        }

        if !self.gpu_lights_staging.buffer.is_null() {
            self.gpu_lights_staging.destroy(&self.vk);
        }

        if !self.light_tree_nodes.buffer.is_null() {
            self.light_tree_nodes.destroy(&self.vk);
        }
        if !self.primitive_to_leaf.buffer.is_null() {
            self.primitive_to_leaf.destroy(&self.vk);
        }

        if !self.skybox.view().is_null() {
            self.skybox.destroy(&self.vk);
        }
    }
}

pub struct RenderTarget {
    visibility: Texture2D,
    diffuse: Texture2D,
}

pub struct TexturePixelsData {
    pub pixels: Vec<u8>,
    pub width: u32,
    pub height: u32,
}

pub struct LightmapGroup {
    pub settings: LightmapSettings,
    pub id: u32,
    pub diffuse_guid: String,
    pub directional_guid: String,
    pub shadowmask_guid: String,
    pub albedo_pixels: Vec<u8>,
    pub emission_pixels: Vec<u8>,
}

#[repr(C, align(16))]
#[derive(Clone, Copy)]
pub struct LightmapInfo {
    pub resolution: [u32; 2],
    pub compaction_offset: u32,
    pub table_base: u32,
}

#[inline]
pub fn as_bytes<T>(v: &T) -> &[u8] {
    unsafe { std::slice::from_raw_parts(v as *const T as *const u8, std::mem::size_of::<T>()) }
}

impl LightmapGroup {
    fn new(
        settings: LightmapSettings,
        albedo_pixels: &[u8],   // RGB32
        emission_pixels: &[u8], // RGB111110Float
        diffuse_guid: String,
        directional_guid: String,
        shadowmask_guid: String,
    ) -> LightmapGroup {
        LightmapGroup {
            settings,
            albedo_pixels: albedo_pixels.to_vec(),
            emission_pixels: emission_pixels.to_vec(),
            id: 0,
            diffuse_guid,
            directional_guid,
            shadowmask_guid,
        }
    }
}

fn create_device(
    config: &GlimConfig,
    backend: PreviewBackend,
) -> (VulkanContext, Option<Box<dyn PreviewHost>>) {
    let preview_width = config.preview_settings.width;
    let preview_height = config.preview_settings.height;

    #[cfg(any(test, feature = "glfw"))]
    let use_window = config.is_preview && backend == PreviewBackend::Window;
    #[cfg(not(any(test, feature = "glfw")))]
    let use_window = {
        let _ = backend;
        false
    };

    #[cfg_attr(not(any(test, feature = "glfw")), allow(unused_mut))]
    let mut vulkan_config = VulkanConfig {
        enable_validation_layers: config.vulkan_validation_layers,
        enable_window: use_window,
        window_extensions: Vec::new(),
        device_index: usize::try_from(config.vulkan_device_index).ok(),
    };

    #[cfg(any(test, feature = "glfw"))]
    let window = use_window
        .then(|| window::GlfwHost::new(preview_width, preview_height, &mut vulkan_config));

    let create_surface_callback = |_instance: &ash::Instance| -> vk::SurfaceKHR {
        #[cfg(any(test, feature = "glfw"))]
        if let Some(window) = &window {
            return window.create_surface(_instance);
        }
        unreachable!("surface requested without a window");
    };

    #[cfg_attr(not(any(test, feature = "glfw")), allow(unused_mut))]
    let mut vk = VulkanContext::new(&vulkan_config, create_surface_callback);
    println!("Vulkan Initialized");

    let mut preview_host: Option<Box<dyn PreviewHost>> = None;

    #[cfg(any(test, feature = "glfw"))]
    if let Some(window) = window {
        vk.create_swapchain(preview_width, preview_height);
        preview_host = Some(Box::new(window));
    }

    if config.is_preview && preview_host.is_none() {
        preview_host = Some(Box::new(ExternalHost::new(
            &vk,
            preview_width,
            preview_height,
        )));
    }
    (vk, preview_host)
}

// This order is shared by mesh upload and the four shader geometry offsets.
fn empty_mesh(transparent: bool, no_shadows: bool) -> Mesh {
    Mesh {
        vertices: Vec::new(),
        indices: Vec::new(),
        tangents: Vec::new(),
        main_uvs: Vec::new(),
        original_normals: Vec::new(),
        transparent,
        no_shadows,
    }
}

impl Glim {
    pub fn new(config: GlimConfig, output_dir: PathBuf, backend: PreviewBackend) -> Glim {
        unsafe { LOG_CALLBACK = config.log_callback };

        let (vk, preview_host) = create_device(&config, backend);
        let mut pos = config.camera_position;
        config.coordinate_system.transform(&mut pos);
        let mut camera = Camera {
            position: pos,
            forward: Vec3::Z,
            up: Vec3::Y,
            fov: 60.0,
            ortho_size: 0.0,
        };
        let mut fwd = config.camera_forward;
        config.coordinate_system.transform(&mut fwd);
        camera.set_forward(fwd);

        let init_from_camera_shader = ComputeShader::null();

        let gpu_lights = Buffer::null();

        let render_target = RenderTarget {
            visibility: Texture2D::null(),
            diffuse: Texture2D::null(),
        };

        let constants = SpecializationConstants::default();

        let sampler_info = vk::SamplerCreateInfo::default()
            .mag_filter(vk::Filter::LINEAR)
            .min_filter(vk::Filter::LINEAR)
            .mipmap_mode(vk::SamplerMipmapMode::NEAREST)
            .address_mode_u(vk::SamplerAddressMode::CLAMP_TO_EDGE)
            .address_mode_v(vk::SamplerAddressMode::CLAMP_TO_EDGE)
            .address_mode_w(vk::SamplerAddressMode::CLAMP_TO_EDGE)
            .mip_lod_bias(0.0)
            .anisotropy_enable(false)
            .max_anisotropy(1.0)
            .compare_enable(false)
            .compare_op(vk::CompareOp::ALWAYS)
            .min_lod(0.0)
            .max_lod(0.0)
            .unnormalized_coordinates(false);

        let linear_sampler = unsafe { vk.device.create_sampler(&sampler_info, None).unwrap() };

        let meshes = [
            empty_mesh(false, false),
            empty_mesh(true, false),
            empty_mesh(false, true),
            empty_mesh(true, true),
        ];

        Self {
            vk,
            meshes,
            preview_host,
            config,
            cpu_lights: Vec::new(),
            cpu_lights_source_index: Vec::new(),
            preview_shader: ComputeShader::null(),
            gpu_mesh: GpuMesh::null(),
            tlas: VulkanAs::null(),
            groups: Vec::new(),
            camera,
            init_from_camera_shader,
            preview_initialized: false,
            preview_atlas: None,
            finish: false,
            ao: Default::default(),
            refine_shadows: false,
            preview_metals: Vec::new(),
            gpu_lights,
            render_target,
            probes: Vec::new(),
            seams: Vec::new(),
            emissive_triangles_count: 0,
            constants,
            output_dir,
            skybox: Skybox::null(),
            albedo_array: TextureArray::null(),
            emission_array: TextureArray::null(),
            bvh_nodes: Buffer::null(),
            bvh_triangles: Buffer::null(),
            light_cookies: Vec::new(),
            cookie_array: TextureArray::null(),
            linear_sampler,
            alphas: Vec::new(),
            alphas_array: TextureArray::null(),
            compacted_visibility: Buffer::null(),
            benchmarks: Vec::with_capacity(32),
            gpu_lights_staging: Buffer::null(),
            cpu_lights_hash: 0,
            motion_vertices: 0,
            light_tree_nodes: Buffer::null(),
            primitive_to_leaf: Buffer::null(),
        }
    }

    pub fn add_light_cookie(&mut self, pixels: &[u8], width: u32, height: u32) {
        let cookie = TexturePixelsData {
            pixels: pixels.to_owned(),
            width,
            height,
        };

        self.light_cookies.push(cookie);
    }

    pub fn add_alpha_texture(&mut self, pixels: &[u8], width: u32, height: u32) {
        let alpha = TexturePixelsData {
            pixels: pixels.to_owned(),
            width,
            height,
        };

        self.alphas.push(alpha);
    }

    pub fn rt_data(&self) -> RayTracingData {
        RayTracingData {
            indices: self.gpu_mesh.index_buffer.gpu_address,
            vertices: self.gpu_mesh.vertex_buffer.gpu_address,
            bvh_nodes: self.bvh_nodes.gpu_address,
            bvh_triangles: self.bvh_triangles.gpu_address,
            main_uv: self.gpu_mesh.main_uv_buffer.gpu_address,
            visibility: self.compacted_visibility.gpu_address,
        }
    }
}
