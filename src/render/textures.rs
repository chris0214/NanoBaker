//! Material atlases, light cookies and transparency masks share a staging buffer.
use crate::{
    Glim, TexturePixelsData,
    buffer::Buffer,
    texture_array::{TextureArray, TextureDescriptor},
    vulkan_context::VulkanContext,
};
use ash::vk;

fn sampled_usage() -> vk::ImageUsageFlags {
    vk::ImageUsageFlags::SAMPLED
        | vk::ImageUsageFlags::TRANSFER_SRC
        | vk::ImageUsageFlags::TRANSFER_DST
}

pub(super) fn upload_textures(app: &mut Glim) {
    let mut albedos = Vec::with_capacity(app.groups.len());
    let mut emissions = Vec::with_capacity(app.groups.len());

    for index in 0..app.groups.len() {
        let group = &app.groups[index];

        let desc = TextureDescriptor {
            width: group.settings.width,
            height: group.settings.height,
            format: vk::Format::R8G8B8A8_UNORM,
            usage: sampled_usage(),
            name: format!("Albedo {}", index),
        };
        albedos.push(desc);

        let desc = TextureDescriptor {
            width: group.settings.width,
            height: group.settings.height,
            format: vk::Format::B10G11R11_UFLOAT_PACK32,
            usage: sampled_usage(),
            name: format!("Emission {}", index),
        };
        emissions.push(desc);
    }

    let mut albedo_array = TextureArray::new(&app.vk, albedos);
    let mut emission_array = TextureArray::new(&app.vk, emissions);

    const STAGING_RESOLUTION: u64 = 1024;
    let mut staging_buffer = Buffer::empty(
        &app.vk,
        String::from("Staging Buffer"),
        STAGING_RESOLUTION
            * STAGING_RESOLUTION
            * 4
            * std::mem::size_of::<f32>() as u64 as vk::DeviceSize, // 16 MB
        vk::BufferUsageFlags::TRANSFER_DST | vk::BufferUsageFlags::TRANSFER_SRC,
        vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT,
    );

    for index in 0..app.groups.len() {
        let group = &app.groups[index];

        albedo_array.textures[index].set_pixels(&app.vk, &group.albedo_pixels, &staging_buffer);
        emission_array.textures[index].set_pixels(&app.vk, &group.emission_pixels, &staging_buffer);
    }

    // free
    for index in 0..app.groups.len() {
        let group = &mut app.groups[index];
        group.albedo_pixels = Vec::new();
        group.emission_pixels = Vec::new();
    }

    app.albedo_array = albedo_array;
    app.emission_array = emission_array;
    app.cookie_array = upload_maps(
        &app.vk,
        &staging_buffer,
        &mut app.light_cookies,
        "Cookie",
        vk::Format::R8G8B8A8_UNORM,
        16,
    );
    app.alphas_array = upload_maps(
        &app.vk,
        &staging_buffer,
        &mut app.alphas,
        "Alpha",
        vk::Format::R8_UNORM,
        4,
    );
    staging_buffer.destroy(&app.vk);
}

fn upload_maps(
    vk: &VulkanContext,
    staging: &Buffer,
    maps: &mut Vec<TexturePixelsData>,
    label: &str,
    format: vk::Format,
    fallback_bytes: usize,
) -> TextureArray {
    if maps.is_empty() {
        maps.push(TexturePixelsData {
            pixels: vec![0; fallback_bytes],
            width: 2,
            height: 2,
        });
    }
    let descriptors = maps
        .iter()
        .enumerate()
        .map(|(i, map)| TextureDescriptor {
            width: map.width,
            height: map.height,
            format,
            usage: sampled_usage(),
            name: format!("{label} {i}"),
        })
        .collect();
    let mut array = TextureArray::new(vk, descriptors);
    for (texture, map) in array.textures.iter_mut().zip(maps.iter_mut()) {
        texture.set_pixels(vk, &map.pixels, staging);
        map.pixels = Vec::new();
    }
    array
}
