//! Preview host without a window, the image is read back into host visible buffers and
//! the embedding application (Unity) polls for new frames and supplies the camera.
//! Works with any graphics API on the consumer side since only CPU memory is shared.
//!
//! Frames are linear HDR RGBA16F so the consumer can run its own post processing on them.

use std::sync::{Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant};

use ash::vk::{self, Handle};

use crate::bindings::is_cancelled;
use crate::buffer::Buffer;
use crate::lights::Light;
use crate::mesh::motion::{Changes, Motion};
use crate::preview_reflections::{MAX_PROBES, Probe, ReflectionInfo, Reflections};
use crate::preview_volumes::{VolumeInfo, Volumes};
use crate::preview::{
    HostFrame, PreviewCamera, PreviewHost, PreviewInput, PreviewLighting, PreviewSettings, PreviewStats,
};
use crate::texture2d::Texture2D;
use crate::vulkan_context::VulkanContext;

const FRAMES_IN_FLIGHT: usize = 2;
// one published (or locked by the consumer) + one being written.
// if the consumer still holds an older frame while a newer one is published, both are taken and
// that iteration's readback is skipped, rare since the consumer copy takes ~1ms
const READBACK_SLOTS: usize = 2;
const MAX_SIZE: u32 = 8192;
const FORMAT: vk::Format = vk::Format::R16G16B16A16_SFLOAT;
const BYTES_PER_PIXEL: u64 = 8;

// Timestamps follow the pixels, not the latest request or the stats counter.
// All intervals are successive wall times, not GPU timestamp queries.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct PreviewTiming {
    revision: u64,
    pending_us: u64,
    prepare_us: u64,
    record_us: u64,
    completion_us: u64,
    pickup_us: u64,
    sample: u32,
}

fn elapsed_us(start: Instant) -> u64 {
    start.elapsed().as_micros() as u64
}

#[derive(Clone, Copy)]
struct Published {
    atlas_version: u64,
    metal_offset: usize,
    view: u64,
    slot: usize,
    ptr: usize,
    width: u32,
    height: u32,
    id: u64,
    timing: PreviewTiming,
    published: Instant,
    reflections: ReflectionInfo,
    volumes: VolumeInfo,
}

struct Shared {
    screen: Option<(u64, u32)>,
    screen_revision: u64,
    surround_face: u32,
    keys: u32,
    looking: bool,
    look_delta: [f32; 2],

    requested_size: (u32, u32),
    settings: Option<PreviewSettings>,
    lighting: Option<PreviewLighting>,
    atlas_denoise: bool,
    lights: Option<Vec<Light>>,
    motion: Changes,
    motion_vertices: u32,
    material_layout: (usize, usize),
    materials: Option<crate::preview_metal::Materials>,
    request: Option<(u64, Instant)>,
    probes: Option<Vec<Probe>>,
    probes_configured: bool,
    camera: Option<PreviewCamera>,

    accepting: bool,
    latest: Option<Published>,
    locked: Option<usize>,
    locked_metal: usize,
    locked_atlas_version: u64,
    consumed_id: u64,

    stats: PreviewStats,
}

static LIGHT_CHANGED: Condvar = Condvar::new();
static SHARED: Mutex<Shared> = Mutex::new(Shared {
    screen: None,
    screen_revision: 0,
    surround_face: 0,
    keys: 0,
    looking: false,
    look_delta: [0.0; 2],
    requested_size: (0, 0),
    settings: None,
    lighting: None,
    atlas_denoise: true,
    lights: None,
    motion: Changes::new(),
    motion_vertices: 0,
    material_layout: (0, 0),
    materials: None,
    request: None,
    probes: None,
    probes_configured: false,
    camera: None,
    accepting: false,
    latest: None,
    locked: None,
    locked_metal: 0,
    locked_atlas_version: 0,
    consumed_id: 0,
    stats: PreviewStats {
        sample_index: 0,
        sample_count: 0,
        width: 0,
        height: 0,
        light_count: 0,
        hardware_rt: false,
    },
});

fn shared() -> MutexGuard<'static, Shared> {
    SHARED.lock().unwrap_or_else(|e| e.into_inner())
}

#[repr(C)]
pub struct PreviewFrame {
    /// tightly packed R16G16B16A16 float, linear, first row is the top of the image
    pub pixels: *const u8,
    pub width: u32,
    pub height: u32,
    pub id: u64,
}

/// Sets the held keys and adds the mouse delta, deltas accumulate until the render thread consumes them
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_set_input(input: PreviewInput) {
    let mut s = shared();
    s.keys = input.keys;
    s.looking = input.looking;
    s.look_delta[0] += input.look_delta_x;
    s.look_delta[1] += input.look_delta_y;
}

/// Sample count, bounces and throttle, the accumulation restarts only if samples or bounces changed
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_set_atlas_denoise(enabled: bool) {
    shared().atlas_denoise = enabled;
}

#[unsafe(no_mangle)]
pub extern "C" fn app_preview_set_settings(settings: PreviewSettings) {
    shared().settings = Some(settings);
}

/// Keep the original settings ABI for existing hosts. Publish both halves of an
/// editor update under one lock so a frame never mixes old and new controls.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_set_live_settings(settings: PreviewSettings, lighting: PreviewLighting) {
    let mut s = shared();
    s.settings = Some(settings);
    s.lighting = Some(lighting);
}

/// Copy a complete light list while the host's memory is pinned. An empty list
/// turns off the last light. Only the render thread touches the active Glim.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_preview_set_lights(lights: *const Light, count: u32) -> bool {
    unsafe { app_preview_send_lights(lights, count, 0) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_preview_send_lights(lights: *const Light, count: u32, revision: u64) -> bool {
    let start = Instant::now();
    let mut s = shared();
    if !s.accepting || (count != 0 && lights.is_null()) {
        return false;
    }
    let pending = s.lights.get_or_insert_with(Vec::new);
    pending.clear();
    if count != 0 {
        pending.extend_from_slice(unsafe { std::slice::from_raw_parts(lights, count as usize) });
    }
    s.request = Some((revision, start));
    LIGHT_CHANGED.notify_one();
    true
}

// Only opt in once all submeshes have been appended, before app_render.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_enable_preview_motion(app: *mut crate::Glim, count: u32) {
    let Some(app) = (unsafe { app.as_mut() }) else { return };
    if app.config.is_preview && app.config.hardware_rt && app.vk.as_device.is_some()
        && app.meshes.iter().map(|m| m.vertices.len()).sum::<usize>() == count as usize {
        app.motion_vertices = count;
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_preview_send_motion(data: *const Motion, count: u32, revision: u64) -> bool {
    let start = Instant::now();
    let mut s = shared();
    // A screen request is paired with the same revision as its mesh edits.
    // begin_frame holds the sampler at step zero until that request arrives.
    if !s.accepting || data.is_null() || count == 0 || count > s.motion_vertices {
        return false;
    }
    let changes = unsafe { std::slice::from_raw_parts(data, count as usize) };
    if changes.iter().any(|v| v.count == 0 || v.first >= s.motion_vertices
        || v.count > s.motion_vertices - v.first || !v.delta.iter().all(|x| x.is_finite())) {
        return false;
    }
    // Coalesce each submesh independently, even when selection changes between frames.
    for &v in changes { s.motion.insert(v.first, v); }
    s.request = Some((revision, start));
    LIGHT_CHANGED.notify_one();
    true
}

/// # Safety
/// Both arrays must stay readable for the supplied word counts during this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_preview_send_materials(
    pixels: *const u32, count: u32, maps: *const u32, words: u32, replace_maps: u8, revision: u64,
) -> bool {
    use crate::preview_metal::{Materials, valid_maps};
    let start = Instant::now();
    let layout = shared().material_layout;
    if count == 0 || count as usize != layout.0 || pixels.is_null() || words > 64 * 1024 * 1024
        || (words != 0 && maps.is_null()) {
        return false;
    }
    let maps = if words == 0 { &[][..] } else {
        unsafe { std::slice::from_raw_parts(maps, words as usize) }
    };
    if !valid_maps(maps, layout.1) { return false; }
    let albedo = unsafe { std::slice::from_raw_parts(pixels, layout.0) }.to_vec();
    let maps = (replace_maps != 0).then(|| maps.to_vec());
    let mut s = shared();
    if !s.accepting || s.material_layout != layout { return false; }
    // A later diffuse edit may arrive before the renderer consumed a metal edit.
    let maps = maps.or_else(|| s.materials.take().and_then(|edit| edit.maps));
    s.materials = Some(Materials { albedo, maps });
    s.request = Some((revision, start));
    LIGHT_CHANGED.notify_one();
    true
}

/// A single layout per session keeps the probe indices and buffer addresses stable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn app_preview_set_reflections(probes: *const Probe, count: u32) -> bool {
    if count == 0 || count as usize > MAX_PROBES || probes.is_null() {
        return false;
    }
    let mut s = shared();
    if !s.accepting || s.probes_configured {
        return false;
    }
    s.probes = Some(unsafe { std::slice::from_raw_parts(probes, count as usize) }.to_vec());
    s.probes_configured = true;
    true
}

/// Camera the preview renders from, kept until replaced. The accumulation restarts when it changes.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_set_camera(camera: PreviewCamera) {
    shared().camera = Some(camera);
}

/// Opt-in for a camera-only session. The caller issues a new nonzero
/// generation on camera, light, size or integrator changes and asks for
/// the next independent path only after presenting the previous one.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_request_irradiance(
    camera: PreviewCamera, width: u32, height: u32, view: u64, step: u32, revision: u64,
) {
    app_preview_request_surround(camera, width, height, view, step, revision, 0);
}

/// The first height rows are the original view. The optional bottom strip
/// holds six renderer-world cube faces, with ray distance in alpha.
/// The light, pose, and sample are published atomically with the main image.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_request_surround(
    camera: PreviewCamera, width: u32, height: u32, view: u64, step: u32, revision: u64, face: u32,
) {
    if view == 0 || step == 0 || !(1..=MAX_SIZE).contains(&width) || !(1..=MAX_SIZE).contains(&height)
        || face > width / 6 || face > MAX_SIZE - height || (face != 0 && camera.ortho_size > 0.0) {
        return;
    }
    let mut s = shared();
    if !s.accepting || (s.screen == Some((view, step)) && s.screen_revision == revision) {
        return;
    }
    s.camera = Some(camera);
    s.requested_size = (width, height + face);
    s.surround_face = face;
    s.screen = Some((view, step));
    s.screen_revision = revision;
    LIGHT_CHANGED.notify_one();
}

#[unsafe(no_mangle)]
pub extern "C" fn app_preview_resize(width: u32, height: u32) {
    let mut s = shared();
    // A strip and its viewport must always be resized by the same request.
    if s.surround_face == 0 {
        s.requested_size = (width.min(MAX_SIZE), height.min(MAX_SIZE));
    }
}

/// Returns true and locks the frame if there's one newer than the last acquired.
/// `app_preview_release_frame` must be called once done reading `pixels`.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_acquire_frame(out: *mut PreviewFrame) -> bool {
    app_preview_acquire_timed_frame(out, std::ptr::null_mut())
}

#[unsafe(no_mangle)]
pub extern "C" fn app_preview_acquire_timed_frame(out: *mut PreviewFrame, timing: *mut PreviewTiming) -> bool {
    app_preview_acquire_reflected_frame(out, timing, std::ptr::null_mut())
}

/// Reflection data starts immediately after width * height RGBA16F camera pixels
/// and shares the camera slot, frame lock, fence and exact lamp revision.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_acquire_reflected_frame(
    out: *mut PreviewFrame, timing: *mut PreviewTiming, reflections: *mut ReflectionInfo,
) -> bool {
    app_preview_acquire_volume_frame(out, timing, reflections, std::ptr::null_mut())
}

/// SH probes follow reflection faces. All three buffers belong to the same locked slot.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_acquire_volume_frame(
    out: *mut PreviewFrame, timing: *mut PreviewTiming, reflections: *mut ReflectionInfo,
    volumes: *mut VolumeInfo,
) -> bool {
    if out.is_null() {
        return false;
    }

    let mut s = shared();
    if !s.accepting || s.locked.is_some() {
        return false;
    }

    let Some(latest) = s.latest else {
        return false;
    };

    if latest.id == s.consumed_id || s.screen.is_some_and(|(id, _)|
        id != latest.view || latest.timing.revision != s.screen_revision) {
        return false;
    }

    s.locked = Some(latest.slot);
    s.locked_metal = if latest.metal_offset == 0 { 0 } else { latest.ptr + latest.metal_offset };
    s.consumed_id = latest.id;
    s.locked_atlas_version = latest.atlas_version;

    unsafe {
        if !volumes.is_null() {
            *volumes = latest.volumes;
        }
        if !reflections.is_null() {
            *reflections = latest.reflections;
        }
        if !timing.is_null() {
            *timing = PreviewTiming {
                pickup_us: elapsed_us(latest.published),
                ..latest.timing
            };
        }
        *out = PreviewFrame {
            pixels: latest.ptr as *const u8,
            width: latest.width,
            height: latest.height,
            id: latest.id,
        };
    }

    true
}

// Version of the locked lightmap only. Zero forces a full upload. Kept out
// of the public PreviewFrame layout for older hosts and camera consumers.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_atlas_version(id: u64) -> u64 {
    let s = shared();
    if s.locked.is_some() && s.consumed_id == id { s.locked_atlas_version } else { 0 }
}

#[unsafe(no_mangle)]
pub extern "C" fn app_preview_release_frame() {
    shared().locked = None;
}

// Only valid for the lifetime of the matching acquired frame. The ordinary
// camera, probe and volume offsets stay unchanged for older clients.
#[unsafe(no_mangle)]
pub extern "C" fn app_preview_metal_frame(id: u64) -> *const u8 {
    let s = shared();
    if s.locked.is_some() && s.consumed_id == id {
        return s.locked_metal as *const u8;
    }
    std::ptr::null()
}

#[unsafe(no_mangle)]
pub extern "C" fn app_preview_get_stats(out: *mut PreviewStats) {
    if out.is_null() {
        return;
    }
    unsafe { *out = shared().stats };
}

struct Frame {
    cmd: vk::CommandBuffer,
    fence: vk::Fence,
    readback: Option<usize>,
}

struct Slot {
    atlas_version: u64,
    metal_offset: usize,
    view: u64,
    buffer: Buffer,
    width: u32,
    height: u32,
    id: u64,
    timing: PreviewTiming,
    submitted: Instant,
    reflections: ReflectionInfo,
    volumes: VolumeInfo,
}

pub struct ExternalHost {
    metal: crate::preview_metal::Metal,
    screen: Option<(u64, u32)>,
    screen_size: (u32, u32),
    frames: Vec<Frame>,
    frame_index: usize,
    slots: Vec<Slot>,
    // RGBA16F conversion target, the blit converts from RGBA32F
    image: Texture2D,
    readback_memory: vk::MemoryPropertyFlags,
    default_size: (u32, u32),
    dirty: bool,
    versioned_atlas: bool,
    atlas_version: u64,
    next_id: u64,
    timing: PreviewTiming,
    picked: Instant,
    recording: Instant,
    first_light_frame: bool,
    editing_large_atlas: bool,
    reflections: Reflections,
    volumes: Volumes,
}

impl ExternalHost {
    pub fn new(vk: &VulkanContext, width: u32, height: u32) -> Self {
        {
            let mut s = shared();
            s.keys = 0;
            s.looking = false;
            s.look_delta = [0.0; 2];
            s.requested_size = (0, 0);
            s.settings = None;
            s.lighting = None;
            s.lights = None;
            s.motion.clear();
            s.motion_vertices = 0;
            s.material_layout = (0, 0);
            s.materials = None;
            s.request = None;
            s.probes = None;
            s.probes_configured = false;
            s.camera = None;
            s.screen = None;
            s.screen_revision = 0;
            s.surround_face = 0;
            s.latest = None;
            s.locked = None;
            s.consumed_id = 0;
            s.stats = PreviewStats::default();
            s.accepting = true;
        }

        let allocate_info = vk::CommandBufferAllocateInfo::default()
            .command_pool(vk.command_pool)
            .level(vk::CommandBufferLevel::PRIMARY)
            .command_buffer_count(FRAMES_IN_FLIGHT as u32);
        let cmds = unsafe { vk.device.allocate_command_buffers(&allocate_info) }.unwrap();

        let frames = cmds
            .into_iter()
            .map(|cmd| {
                let info = vk::FenceCreateInfo {
                    flags: vk::FenceCreateFlags::SIGNALED,
                    ..Default::default()
                };
                let fence = unsafe { vk.device.create_fence(&info, None) }.unwrap();
                Frame {
                    cmd,
                    fence,
                    readback: None,
                }
            })
            .collect();

        let slots = (0..READBACK_SLOTS)
            .map(|_| Slot {
                atlas_version: 0,
                metal_offset: 0,
                view: 0,
                buffer: Buffer::null(),
                width: 0,
                height: 0,
                id: 0,
                timing: PreviewTiming::default(),
                submitted: Instant::now(),
                reflections: ReflectionInfo::default(),
                volumes: VolumeInfo::default(),
            })
            .collect();

        // cached memory makes the CPU copy on the consumer side a lot faster
        let cached = vk::MemoryPropertyFlags::HOST_VISIBLE
            | vk::MemoryPropertyFlags::HOST_COHERENT
            | vk::MemoryPropertyFlags::HOST_CACHED;
        let readback_memory = if vk.supports_memory_properties(cached) {
            cached
        } else {
            vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT
        };

        Self {
            screen: None,
            screen_size: (0, 0),
            frames,
            frame_index: 0,
            slots,
            image: Texture2D::null(),
            readback_memory,
            default_size: (width.max(1), height.max(1)),
            dirty: true,
            versioned_atlas: false,
            atlas_version: 0,
            next_id: 0,
            timing: PreviewTiming::default(),
            picked: Instant::now(),
            recording: Instant::now(),
            first_light_frame: false,
            editing_large_atlas: false,
            reflections: Reflections::new(),
            metal: crate::preview_metal::Metal::new(),
            volumes: Volumes::new(),
        }
    }

    fn find_free_slot(&self, s: &Shared) -> Option<usize> {
        (0..self.slots.len()).find(|&i| {
            s.latest.map(|l| l.slot) != Some(i)
                && s.locked != Some(i)
                && self.frames.iter().all(|f| f.readback != Some(i))
        })
    }

    /// Publishes readbacks whose frame finished on the GPU, doesn't block
    fn publish_finished(&mut self, vk: &VulkanContext) {
        for frame in &mut self.frames {
            let Some(index) = frame.readback else {
                continue;
            };

            let done = unsafe { vk.device.get_fence_status(frame.fence) }.unwrap_or(false);
            if !done {
                continue;
            }

            frame.readback = None;

            let slot = &self.slots[index];
            shared().latest = Some(Published {
                atlas_version: slot.atlas_version,
                metal_offset: slot.metal_offset,
                view: slot.view,
                slot: index,
                ptr: slot.buffer.ptr as usize,
                width: slot.width,
                height: slot.height,
                id: slot.id,
                timing: PreviewTiming {
                    completion_us: elapsed_us(slot.submitted),
                    ..slot.timing
                },
                published: Instant::now(),
                reflections: slot.reflections,
                volumes: slot.volumes,
            });
        }
    }

    fn copy_image(&self, vk: &VulkanContext, cmd: vk::CommandBuffer, src: vk::Image, slot: usize, width: u32, height: u32) {
        let subresource_range = vk::ImageSubresourceRange {
            aspect_mask: vk::ImageAspectFlags::COLOR,
            base_mip_level: 0,
            level_count: 1,
            base_array_layer: 0,
            layer_count: 1,
        };
        let layers = vk::ImageSubresourceLayers {
            aspect_mask: vk::ImageAspectFlags::COLOR,
            mip_level: 0,
            base_array_layer: 0,
            layer_count: 1,
        };

        let device = &vk.device;
        let image = self.image.image;
        let buffer = self.slots[slot].buffer.buffer;

        unsafe {
            let to_dst = vk::ImageMemoryBarrier {
                src_access_mask: vk::AccessFlags::TRANSFER_READ,
                dst_access_mask: vk::AccessFlags::TRANSFER_WRITE,
                old_layout: vk::ImageLayout::UNDEFINED,
                new_layout: vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                image,
                subresource_range,
                ..Default::default()
            };
            device.cmd_pipeline_barrier(
                cmd,
                vk::PipelineStageFlags::TRANSFER,
                vk::PipelineStageFlags::TRANSFER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[to_dst],
            );

            let offset0 = vk::Offset3D { x: 0, y: 0, z: 0 };
            let offset1 = vk::Offset3D {
                x: width as i32,
                y: height as i32,
                z: 1,
            };
            let blit = vk::ImageBlit {
                src_subresource: layers,
                src_offsets: [offset0, offset1],
                dst_subresource: layers,
                dst_offsets: [offset0, offset1],
            };
            device.cmd_blit_image(
                cmd,
                src,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                image,
                vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                &[blit],
                vk::Filter::NEAREST,
            );

            let to_src = vk::ImageMemoryBarrier {
                src_access_mask: vk::AccessFlags::TRANSFER_WRITE,
                dst_access_mask: vk::AccessFlags::TRANSFER_READ,
                old_layout: vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                new_layout: vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                image,
                subresource_range,
                ..Default::default()
            };
            device.cmd_pipeline_barrier(
                cmd,
                vk::PipelineStageFlags::TRANSFER,
                vk::PipelineStageFlags::TRANSFER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[to_src],
            );

            let region = vk::BufferImageCopy {
                buffer_offset: 0,
                buffer_row_length: 0,
                buffer_image_height: 0,
                image_subresource: layers,
                image_offset: offset0,
                image_extent: vk::Extent3D {
                    width,
                    height,
                    depth: 1,
                },
            };
            device.cmd_copy_image_to_buffer(
                cmd,
                image,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                buffer,
                &[region],
            );
        }
    }

    fn ensure_resources(&mut self, vk: &VulkanContext, slot: usize, width: u32, height: u32) {
        // The blit and buffer copy below use the active dimensions, never the
        // allocation stride. Keep the viewport and its six face rows together.
        let capacity = [self.image.width, self.image.height];
        let active = [width, height];
        let reuse = self.screen.is_some() && crate::screen_rect_fits(capacity, active);
        if self.image.image.is_null() || (capacity != active && !reuse) {
            if !self.image.image.is_null() {
                self.image.destroy(vk);
            }
            self.image = Texture2D::new(
                vk,
                width,
                height,
                FORMAT,
                // SAMPLED only because Texture2D always creates a view
                vk::ImageUsageFlags::TRANSFER_DST
                    | vk::ImageUsageFlags::TRANSFER_SRC
                    | vk::ImageUsageFlags::SAMPLED,
                String::from("Preview Readback Image"),
            );
        }

        let base = width as u64 * height as u64 * BYTES_PER_PIXEL + self.reflections.bytes() + self.volumes.bytes();
        self.slots[slot].metal_offset = if self.metal.bytes == 0 { 0 } else { base as usize };
        let bytes = base + self.metal.bytes;
        let slot_data = &mut self.slots[slot];
        let buffer = &mut slot_data.buffer;
        if buffer.buffer.is_null() || buffer.bytes < bytes {
            if !buffer.buffer.is_null() {
                buffer.destroy(vk);
            }
            slot_data.reflections = ReflectionInfo::default();
            slot_data.atlas_version = 0;
            *buffer = Buffer::empty(
                vk,
                format!("Preview Readback {slot}"),
                bytes,
                vk::BufferUsageFlags::TRANSFER_DST,
                self.readback_memory,
            );
        }
    }
}

impl PreviewHost for ExternalHost {
    fn prepare_volumes(&mut self, app: &crate::Glim) {
        self.versioned_atlas = app.preview_atlas.is_some();
        self.volumes.initialize(app);
        let mut s = shared();
        s.motion_vertices = app.motion_vertices;
        if let [group] = app.groups.as_slice() {
            let pixels = group.settings.width as usize * group.settings.height as usize;
            s.material_layout = (pixels, app.meshes.iter().map(|m| m.vertices.len()).sum());
        }
    }

    fn begin_frame(&mut self, app: &mut crate::Glim) -> HostFrame {
        let mut s = shared();
        if let Some(probes) = s.probes.take() {
            self.reflections.configure(probes);
        }
        if let Some((revision, start)) = s.request.take() {
            self.reflections.invalidate();
            self.volumes.invalidate();
            self.first_light_frame = self.timing.revision != 0;
            self.editing_large_atlas = self.versioned_atlas && self.image.width > 1024
                && self.first_light_frame && self.picked.elapsed() < Duration::from_millis(120);
            self.timing = PreviewTiming {
                revision,
                pending_us: elapsed_us(start),
                ..PreviewTiming::default()
            };
            self.picked = Instant::now();
            // Even a coalesced A -> B -> A must acknowledge the final request.
            self.dirty = true;
        }
        let input = PreviewInput {
            keys: s.keys,
            look_delta_x: s.look_delta[0],
            look_delta_y: s.look_delta[1],
            looking: s.looking,
        };
        s.look_delta = [0.0; 2];

        self.screen = s.screen;
        self.screen_size = s.requested_size;
        // Sending lights and requesting a view are two separate ABI calls.
        // Between them do not spend a probe sample on the obsolete view.
        let screen = self.screen.map(|(view, step)| {
            (view, if s.screen_revision == self.timing.revision { step } else { 0 })
        });
        let frame = HostFrame {
            screen,
            surround_face: s.surround_face,
            input,
            close: is_cancelled(),
            settings: s.settings.take(),
            lighting: s.lighting.take(),
            atlas_denoise: s.atlas_denoise,
            lights: s.lights.take(),
            motion: std::mem::take(&mut s.motion),
            camera: s.camera,
        };
        let materials = s.materials.take();
        drop(s);
        if let Some(edit) = materials { edit.apply(app, &mut self.metal); }
        frame
    }

    fn size(&self, _vk: &VulkanContext) -> (u32, u32) {
        if self.screen.is_some() {
            return self.screen_size;
        }
        let requested = shared().requested_size;
        if requested.0 > 0 && requested.1 > 0 {
            requested
        } else {
            self.default_size
        }
    }

    fn acquire(
        &mut self,
        vk: &mut VulkanContext,
        _width: u32,
        _height: u32,
    ) -> Option<vk::CommandBuffer> {
        self.timing.prepare_us = elapsed_us(self.picked);
        self.recording = Instant::now();
        let fence = self.frames[self.frame_index].fence;
        unsafe {
            vk.device.wait_for_fences(&[fence], true, u64::MAX).unwrap();
        }

        // publish as soon as the GPU is done instead of when the frame slot comes around again,
        // otherwise every readback reaches the consumer one iteration late
        self.publish_finished(vk);

        if self.screen.is_some() {
            // Do not advance a sample that cannot be delivered to Unity.
            let busy = self.frames.iter().any(|f| f.readback.is_some())
                || self.find_free_slot(&shared()).is_none();
            if busy {
                std::thread::yield_now();
                return None;
            }
        }
        let frame = &mut self.frames[self.frame_index];
        unsafe { vk.device.reset_fences(&[frame.fence]).unwrap() };

        Some(frame.cmd)
    }

    fn record_reflections(&mut self, app: &crate::Glim, cmd: vk::CommandBuffer, push: &crate::shader::PreviewPushConstants) {
        self.metal.record(app, cmd, push);
        self.dirty |= self.reflections.record(app, cmd, push, self.metal.material_address());
        self.dirty |= self.volumes.record(app, cmd, push);
    }

    fn record_output(
        &mut self,
        vk: &VulkanContext,
        cmd: vk::CommandBuffer,
        src: vk::Image,
        width: u32,
        height: u32,
        changed: bool,
    ) {
        // Advance before any early return: the finished image can be
        // waiting for a free readback slot when sampling stops.
        if self.versioned_atlas && (changed || self.atlas_version == 0) {
            self.atlas_version = self.atlas_version.wrapping_add(1).max(1);
        }
        self.dirty |= changed;
        if !self.dirty {
            return;
        }

        // one readback in flight at a time, every changed frame is read back so the consumer
        // always gets the newest one, frames it didn't pick up are simply replaced
        if self.frames.iter().any(|f| f.readback.is_some()) {
            return;
        }

        let slot = {
            let s = shared();
            match self.find_free_slot(&s) {
                Some(slot) => slot,
                None => return,
            }
        };

        // nothing in flight reads the image or the slot (no pending readbacks), safe to reallocate
        self.ensure_resources(vk, slot, width, height);

        // Auxiliary frames can keep arriving after the last lightmap
        // sample. The two slots are independent: only reuse an identical
        // atlas in this very slot, never a global "no change" flag.
        if !self.versioned_atlas || self.slots[slot].atlas_version != self.atlas_version {
            self.copy_image(vk, cmd, src, slot, width, height);
        }
        let device = &vk.device;
        let buffer = self.slots[slot].buffer.buffer;
        unsafe {
            // A completed fine cube is camera independent. Reuse the faces
            // already stored in this particular slot at this byte offset.
            let old = &self.slots[slot];
            if old.width != width || old.height != height || old.reflections.side != 256
                || old.reflections.sequence != self.reflections.info.sequence
                || self.reflections.info.side != 256 {
                self.reflections.copy(vk, cmd, buffer, width as u64 * height as u64 * BYTES_PER_PIXEL);
            }
            self.volumes.copy(vk, cmd, buffer, width as u64 * height as u64 * BYTES_PER_PIXEL + self.reflections.published_bytes());
            self.metal.copy(vk, cmd, buffer, self.slots[slot].metal_offset as u64);
            let to_host = vk::BufferMemoryBarrier {
                src_access_mask: vk::AccessFlags::TRANSFER_WRITE,
                dst_access_mask: vk::AccessFlags::HOST_READ,
                src_queue_family_index: vk::QUEUE_FAMILY_IGNORED,
                dst_queue_family_index: vk::QUEUE_FAMILY_IGNORED,
                buffer,
                offset: 0,
                size: vk::WHOLE_SIZE,
                ..Default::default()
            };
            device.cmd_pipeline_barrier(
                cmd,
                vk::PipelineStageFlags::TRANSFER,
                vk::PipelineStageFlags::HOST,
                vk::DependencyFlags::empty(),
                &[],
                &[to_host],
                &[],
            );
        }

        self.next_id += 1;
        let s = &mut self.slots[slot];
        s.view = self.screen.map_or(0, |(view, _)| view);
        s.width = width;
        s.height = height;
        s.id = self.next_id;
        s.atlas_version = self.atlas_version;
        s.timing = self.timing;
        s.reflections = self.reflections.info;
        s.volumes = self.volumes.info;

        self.frames[self.frame_index].readback = Some(slot);
        self.dirty = false;
    }

    fn submit(
        &mut self,
        vk: &mut VulkanContext,
        cmd: vk::CommandBuffer,
        _width: u32,
        _height: u32,
    ) -> bool {
        let frame = &self.frames[self.frame_index];
        let cmds = [cmd];
        let submit_info = vk::SubmitInfo::default().command_buffers(&cmds);
        if let Some(index) = frame.readback {
            self.slots[index].timing.record_us = elapsed_us(self.recording);
            self.slots[index].submitted = Instant::now();
        }

        unsafe {
            vk.device
                .queue_submit(vk.compute_queue, &[submit_info], frame.fence)
                .unwrap();
        }

        self.frame_index = (self.frame_index + 1) % self.frames.len();
        true
    }

    fn end_frame(&mut self, stats: &PreviewStats) {
        let previous = (self.frame_index + self.frames.len() - 1) % self.frames.len();
        if let Some(index) = self.frames[previous].readback {
            self.slots[index].timing.sample = stats.sample_index;
        }
        shared().stats = *stats;
    }

    fn pace(&mut self, vk: &VulkanContext, delay: Duration) {
        // Use the idle budget to publish a completed readback instead of
        // leaving it on the GPU until the *next* frame is acquired.
        let start = Instant::now();
        let mut period = delay;
        if let Some((frame, index)) = self.frames.iter().find_map(|f| f.readback.map(|i| (f, i))) {
            let newest = self.first_light_frame && self.slots[index].timing.revision == self.timing.revision;
            let budget = if self.first_light_frame || self.screen.is_some() { u64::MAX } else {
                delay.min(Duration::from_millis(3)).as_nanos() as u64
            };
            if unsafe { vk.device.wait_for_fences(&[frame.fence], true, budget) }.is_ok() {
                self.publish_finished(vk);
                if newest {
                    self.first_light_frame = false;
                    // Give the next edit priority over an obsolete refinement.
                    // Once the lamp stops, resume at full quality automatically.
                    if self.screen.is_none() {
                        // While dragging, a second 2K readback often lands just
                        // as Unity submits the next pose. Keep the first sample
                        // immediate and let the next pose wake this wait early.
                        let window = if self.editing_large_atlas { 76 } else { 34 };
                        period = period.max(Duration::from_millis(window));
                    }
                }
            }
        }
        // Never hold the shared lock while waiting for a Vulkan fence. A light
        // sent just before this wait must be consumed without sleeping.
        let remaining = period.saturating_sub(start.elapsed());
        if !remaining.is_zero() {
            drop(LIGHT_CHANGED.wait_timeout_while(shared(), remaining, |s| {
                s.accepting && s.request.is_none() && s.screen == self.screen && !is_cancelled()
            }));
        }
    }

    fn destroy(&mut self, vk: &mut VulkanContext) {
        unsafe { vk.device.device_wait_idle().unwrap() };

        {
            let mut s = shared();
            s.accepting = false;
            s.motion.clear();
            s.motion_vertices = 0;
            s.material_layout = (0, 0);
            s.materials = None;
            s.probes = None;
            s.lights = None;
            s.request = None;
            s.latest = None;
        }

        // the consumer copies and releases within one call, never waits on this thread
        while shared().locked.is_some() {
            std::thread::sleep(Duration::from_millis(1));
        }

        self.reflections.destroy(vk);
        self.metal.destroy(vk);
        self.volumes.destroy(vk);
        for frame in self.frames.drain(..) {
            unsafe {
                vk.device.destroy_fence(frame.fence, None);
                vk.device
                    .free_command_buffers(vk.command_pool, &[frame.cmd]);
            }
        }

        for slot in &mut self.slots {
            if !slot.buffer.buffer.is_null() {
                slot.buffer.destroy(vk);
            }
        }

        if !self.image.image.is_null() {
            self.image.destroy(vk);
        }
    }
}
