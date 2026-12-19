// Copyright 2026 克里斯提亚娜/椰果柠檬冰茶
use super::*;

// CPU preview only. The caller pins three independent RGBAFloat arrays until
// this synchronous call returns on its worker. OIDN writes RGB, retaining alpha.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn glim_oidn_preview(
    color: *mut f32,
    albedo: *const f32,
    normal: *const f32,
    width: u32,
    height: u32,
) -> i32 {
    if !(1..=8192).contains(&width)
        || !(1..=8192).contains(&height)
        || color.is_null()
        || albedo.is_null()
        || normal.is_null()
    {
        return -1;
    }
    let Ok(oidn) = Oidn::load_for(OIDNDeviceType::CPU, c"RT") else {
        return -2;
    };
    type SetShared = unsafe extern "C" fn(
        OIDNFilter,
        *const c_char,
        *mut c_void,
        OIDNFormat,
        usize,
        usize,
        usize,
        usize,
        usize,
    );
    let Ok(bind) = oidn._lib.get::<SetShared>(b"oidnSetSharedFilterImage\0") else {
        return -3;
    };
    for (name, data) in [
        (c"color", color),
        (c"albedo", albedo.cast_mut()),
        (c"normal", normal.cast_mut()),
        (c"output", color),
    ] {
        bind(
            oidn.filter,
            name.as_ptr(),
            data.cast(),
            OIDNFormat::Float3,
            width as usize,
            height as usize,
            0,
            16,
            0,
        );
    }
    for flag in [c"hdr", c"cleanAux"] {
        (oidn.set_filter_bool)(oidn.filter, flag.as_ptr(), true);
    }
    (oidn.commit_filter)(oidn.filter);
    if device_status(oidn.get_device_error, oidn.device).is_err() {
        return -4;
    }
    (oidn.execute_filter)(oidn.filter);
    if device_status(oidn.get_device_error, oidn.device).is_err() {
        return -5;
    }
    let out = std::slice::from_raw_parts(color, width as usize * height as usize * 4);
    if out.iter().all(|x| x.is_finite()) {
        0
    } else {
        -6
    }
}
