//! Shared setup and single-dispatch submissions for the offline bake.
//! The interactive camera records a whole frame into one command buffer.
use crate::{
    Glim,
    compute_shader::ComputeShader,
    shader::{ShaderBindings, ShaderName, load_compute_shader, update_compute_shader},
};
use ash::vk;

pub(super) fn load_pass(app: &Glim, name: ShaderName, push_size: usize) -> ComputeShader {
    // The direct-light pass has no emission descriptors.
    let emissions = match name {
        ShaderName::BakeDirectLight => Vec::new(),
        _ => app.emission_array.views(),
    };
    let shader_bindings = ShaderBindings {
        tlas: app.tlas.acceleration_structure,
        albedos: &app.albedo_array.views(),
        emissions: &emissions,
        skybox: app.skybox.view(),
        skybox_sampler: app.skybox.sampler(),
        visibility: vk::ImageView::null(),
        preview_diffuse: vk::ImageView::null(),
        cookies: &app.cookie_array.views(),
        alphas: &app.alphas_array.views(),
        linear_sampler: app.linear_sampler,
    };
    let shader = load_compute_shader(&app.vk, name, &app.constants, &shader_bindings, push_size);
    update_compute_shader(&app.vk, &shader, &shader_bindings);
    shader
}

pub(super) fn dispatch(app: &Glim, shader: &ComputeShader, push_bytes: &[u8], groups_x: u32) {
    let vk = &app.vk.device;
    let cmd = app.vk.begin_single_use_cmd();
    unsafe {
        vk.cmd_bind_pipeline(cmd, vk::PipelineBindPoint::COMPUTE, shader.pipeline);
        vk.cmd_bind_descriptor_sets(
            cmd,
            vk::PipelineBindPoint::COMPUTE,
            shader.pipeline_layout,
            0,
            &[shader.descriptor_set],
            &[],
        );
        vk.cmd_push_constants(
            cmd,
            shader.pipeline_layout,
            vk::ShaderStageFlags::COMPUTE,
            0,
            push_bytes,
        );

        vk.cmd_dispatch(cmd, groups_x, 1, 1);
    };
    app.vk.end_single_use_cmd(cmd);
}
