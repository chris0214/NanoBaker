use libloading::Library;
use std::{
    ffi::{CStr, c_char, c_void},
    ptr,
};

use glam::Vec4;

use crate::bindings::Log;
mod screen;

#[repr(C)]
pub struct OIDNDeviceImpl(c_void);
#[repr(C)]
pub struct OIDNFilterImpl(c_void);
pub type OIDNDevice = *mut OIDNDeviceImpl;
pub type OIDNFilter = *mut OIDNFilterImpl;

#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[allow(dead_code)]
pub enum OIDNDeviceType {
    Default = 0,
    CPU = 1,
    SYCL = 2,
    CUDA = 3,
    HIP = 4,
    METAL = 5,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[allow(dead_code)]
pub enum OIDNFormat {
    Undefined = 0,
    Float = 1,
    Float2 = 2,
    Float3 = 3,
    Float4 = 4,
    Half = 257,
    Half2 = 258,
    Half3 = 259,
    Half4 = 260,
}

type FnNewDevice = unsafe extern "C" fn(OIDNDeviceType) -> OIDNDevice;
type FnCommitDevice = unsafe extern "C" fn(OIDNDevice);
type FnReleaseDevice = unsafe extern "C" fn(OIDNDevice);
type FnNewFilter = unsafe extern "C" fn(OIDNDevice, *const c_char) -> OIDNFilter;
type FnCommitFilter = unsafe extern "C" fn(OIDNFilter);
type FnExecuteFilter = unsafe extern "C" fn(OIDNFilter);
type FnReleaseFilter = unsafe extern "C" fn(OIDNFilter);
type FnSetFilterBool = unsafe extern "C" fn(OIDNFilter, *const c_char, bool);
type FnGetDeviceError = unsafe extern "C" fn(OIDNDevice, *mut *const c_char) -> i32;

#[repr(C)]
pub struct OIDNBufferImpl(c_void);
pub type OIDNBuffer = *mut OIDNBufferImpl;

type FnNewBuffer = unsafe extern "C" fn(OIDNDevice, usize) -> OIDNBuffer;
type FnReleaseBuffer = unsafe extern "C" fn(OIDNBuffer);
type FnWriteBuffer = unsafe extern "C" fn(OIDNBuffer, usize, usize, *const c_void);
type FnReadBuffer = unsafe extern "C" fn(OIDNBuffer, usize, usize, *mut c_void);
type FnSyncDevice = unsafe extern "C" fn(OIDNDevice);
type FnSetFilterImage = unsafe extern "C" fn(
    OIDNFilter,
    *const c_char,
    OIDNBuffer,
    OIDNFormat,
    usize, // width
    usize, // height
    usize, // byteOffset
    usize, // pixelByteStride
    usize, // rowByteStride
);

type FnGetDeviceInt = unsafe extern "C" fn(OIDNDevice, *const c_char) -> i32;

#[allow(dead_code)]
pub struct Oidn {
    _lib: Library,
    release_device: FnReleaseDevice,
    commit_filter: FnCommitFilter,
    execute_filter: FnExecuteFilter,
    release_filter: FnReleaseFilter,
    set_filter_bool: FnSetFilterBool,
    get_device_error: FnGetDeviceError,
    new_buffer: FnNewBuffer,
    release_buffer: FnReleaseBuffer,
    write_buffer: FnWriteBuffer,
    read_buffer: FnReadBuffer,
    sync_device: FnSyncDevice,
    set_filter_image: FnSetFilterImage,
    get_device_int: FnGetDeviceInt,

    device: OIDNDevice,
    filter: OIDNFilter,

    // reusable device-accessible buffer shared by all lightmaps
    buffer: OIDNBuffer,
    buffer_size: usize,
}
// Resolve relative to this plug-in, not Unity.exe (which ships OIDN 1.x).
// Unity ignores directories ending in ~ and won't import the private DLLs.
#[cfg(windows)]
fn local_runtime() -> Option<std::path::PathBuf> {
    use std::os::windows::ffi::OsStringExt;
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetModuleHandleExW(flags: u32, addr: *const u16, module: *mut *mut c_void) -> i32;
        fn GetModuleFileNameW(module: *mut c_void, name: *mut u16, size: u32) -> u32;
    }
    let mut module = ptr::null_mut();
    let mut name = vec![0u16; 32768];
    let n = unsafe {
        // FROM_ADDRESS | UNCHANGED_REFCOUNT. No extra module reference.
        if GetModuleHandleExW(6, local_runtime as *const () as *const u16, &mut module) == 0 {
            return None;
        }
        GetModuleFileNameW(module, name.as_mut_ptr(), name.len() as u32) as usize
    };
    if n == 0 || n >= name.len() {
        return None;
    }
    let path = std::path::PathBuf::from(std::ffi::OsString::from_wide(&name[..n]));
    let path = path
        .parent()?
        .join("OIDN~")
        .join("bin")
        .join("OpenImageDenoise.dll");
    path.is_file().then_some(path)
}

fn device_status(get: FnGetDeviceError, device: OIDNDevice) -> Result<(), String> {
    let mut msg = ptr::null();
    let code = unsafe { get(device, &mut msg) };
    if code == 0 {
        return Ok(());
    }
    let detail = if msg.is_null() {
        "unknown error".into()
    } else {
        unsafe { CStr::from_ptr(msg) }.to_string_lossy()
    };
    Err(format!("OIDN error {code}: {detail}"))
}

impl Oidn {
    pub fn load() -> Result<Self, Box<dyn std::error::Error>> {
        Self::load_for(OIDNDeviceType::Default, c"RTLightmap")
    }

    fn load_for(kind: OIDNDeviceType, filter_name: &CStr) -> Result<Self, Box<dyn std::error::Error>> {
        let lib_name = if cfg!(windows) {
            "OpenImageDenoise.dll"
        } else if cfg!(target_os = "macos") {
            "libOpenImageDenoise.2.dylib"
        } else {
            "libOpenImageDenoise.so.2"
        };

        let lib_path = if let Ok(root) = std::env::var("OpenImageDenoise_DIR") {
            std::path::Path::new(&root).join("bin").join(lib_name)
        } else if cfg!(target_os = "macos") {
            [
                "/opt/homebrew/lib", // Apple Silicon Homebrew
                "/usr/local/lib",    // Intel Homebrew
            ]
            .iter()
            .map(|dir| std::path::Path::new(dir).join(lib_name))
            .find(|p| p.exists())
            .unwrap_or_else(|| std::path::Path::new(lib_name).to_path_buf())
        } else {
            std::path::Path::new(lib_name).to_path_buf()
        };

        #[cfg(windows)]
        let lib_path = if std::env::var_os("OpenImageDenoise_DIR").is_none() {
            local_runtime().unwrap_or(lib_path)
        } else {
            lib_path
        };
        unsafe {
            #[cfg(windows)]
            let lib = if lib_path.is_absolute() {
                use libloading::os::windows::{
                    LOAD_LIBRARY_SEARCH_DEFAULT_DIRS, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR,
                    Library as WinLib,
                };
                Library::from(WinLib::load_with_flags(
                    &lib_path,
                    LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS,
                )?)
            } else {
                Library::new(&lib_path)?
            };
            #[cfg(not(windows))]
            let lib = Library::new(&lib_path)?;

            // Only the bake thread owns the Unity bake log callback.
            if kind == OIDNDeviceType::Default {
                Log::msg(&format!("Loading OIDN from {:?}", &lib_path));
            }

            let new_device: FnNewDevice = *lib.get(b"oidnNewDevice\0")?;
            let commit_device: FnCommitDevice = *lib.get(b"oidnCommitDevice\0")?;
            let new_filter: FnNewFilter = *lib.get(b"oidnNewFilter\0")?;

            // Resolve the entire ABI before allocating anything. Unity's old
            // library also exports oidnNewDevice but lacks the buffer API.
            let mut oidn = Self {
                release_device: *lib.get(b"oidnReleaseDevice\0")?,
                commit_filter: *lib.get(b"oidnCommitFilter\0")?,
                execute_filter: *lib.get(b"oidnExecuteFilter\0")?,
                release_filter: *lib.get(b"oidnReleaseFilter\0")?,
                set_filter_bool: *lib.get(b"oidnSetFilterBool\0")?,
                get_device_error: *lib.get(b"oidnGetDeviceError\0")?,
                new_buffer: *lib.get(b"oidnNewBuffer\0")?,
                release_buffer: *lib.get(b"oidnReleaseBuffer\0")?,
                write_buffer: *lib.get(b"oidnWriteBuffer\0")?,
                read_buffer: *lib.get(b"oidnReadBuffer\0")?,
                sync_device: *lib.get(b"oidnSyncDevice\0")?,
                set_filter_image: *lib.get(b"oidnSetFilterImage\0")?,
                get_device_int: *lib.get(b"oidnGetDeviceInt\0")?,
                _lib: lib,
                device: ptr::null_mut(),
                filter: ptr::null_mut(),
                buffer: ptr::null_mut(),
                buffer_size: 0,
            };
            oidn.device = new_device(kind);
            device_status(oidn.get_device_error, oidn.device)?;
            if oidn.device.is_null() {
                return Err("OIDN device unavailable".into());
            }
            commit_device(oidn.device);
            device_status(oidn.get_device_error, oidn.device)?;
            oidn.filter = new_filter(oidn.device, filter_name.as_ptr());
            device_status(oidn.get_device_error, oidn.device)?;
            if oidn.filter.is_null() {
                return Err(format!("OIDN filter {filter_name:?} unavailable").into());
            }
            Ok(oidn)
        }
    }

    pub fn device_type(&self) -> OIDNDeviceType {
        let t = unsafe { (self.get_device_int)(self.device, c"type".as_ptr()) };
        match t {
            1 => OIDNDeviceType::CPU,
            2 => OIDNDeviceType::SYCL,
            3 => OIDNDeviceType::CUDA,
            4 => OIDNDeviceType::HIP,
            5 => OIDNDeviceType::METAL,
            _ => OIDNDeviceType::Default,
        }
    }

    pub fn reserve_buffer(&mut self, size: usize) -> bool {
        if size <= self.buffer_size && !self.buffer.is_null() {
            return true;
        }
        unsafe {
            if !self.buffer.is_null() {
                (self.release_buffer)(self.buffer);
                self.buffer = ptr::null_mut();
                self.buffer_size = 0;
            }
            let buf = (self.new_buffer)(self.device, size);
            if buf.is_null() {
                if let Err(msg) = device_status(self.get_device_error, self.device) {
                    Log::msg(&msg);
                }
                return false;
            }
            self.buffer = buf;
            self.buffer_size = size;
        }
        true
    }

    pub fn denoise(
        &self,
        pixels: &mut [Vec4],
        scratch: &mut [Vec4],
        width: usize,
        height: usize,
        directional: bool,
        protect_detail: bool,
    ) -> bool {
        let pixel_stride = std::mem::size_of::<Vec4>();
        let byte_size = width * height * pixel_stride;
        assert!(pixels.len() * size_of::<Vec4>() >= byte_size);

        if self.buffer.is_null() || self.buffer_size < byte_size {
            Log::msg("OIDN: no buffer, retaining unfiltered lightmap");
            return false;
        }

        let filter = self.filter;

        unsafe {
            (self.write_buffer)(self.buffer, 0, byte_size, pixels.as_ptr() as *const c_void);

            (self.set_filter_image)(
                filter,
                c"color".as_ptr(),
                self.buffer,
                OIDNFormat::Float3,
                width,
                height,
                0,
                pixel_stride,
                0,
            );
            (self.set_filter_image)(
                filter,
                c"output".as_ptr(),
                self.buffer,
                OIDNFormat::Float3,
                width,
                height,
                0,
                pixel_stride,
                0,
            );

            (self.set_filter_bool)(filter, c"directional".as_ptr(), directional);

            (self.commit_filter)(filter);
            if let Err(msg) = device_status(self.get_device_error, self.device) {
                Log::msg(&msg);
                return false;
            }
            (self.execute_filter)(filter);
            (self.sync_device)(self.device);

            if let Err(msg) = device_status(self.get_device_error, self.device) {
                Log::msg(&msg);
                return false;
            }
            // Reuse the bake's scratch image. Do not allocate a third atlas
            // (another GiB at 8192²) or overwrite the source on read failure.
            let output = &mut scratch[..width * height];
            (self.read_buffer)(self.buffer, 0, byte_size, output.as_mut_ptr().cast());
            if let Err(msg) = device_status(self.get_device_error, self.device) {
                Log::msg(&msg);
                return false;
            }
            if output.iter().any(|v| !v.truncate().is_finite()) {
                Log::msg("OIDN: non-finite result, retaining unfiltered lightmap");
                return false;
            }
            if protect_detail && !directional {
                crate::finish::preserve_detail(pixels, output, width);
                Log::msg("OIDN finish: preserved high-sample edges");
            }
            for (dst, src) in pixels.iter_mut().zip(output) {
                *dst = src.truncate().extend(dst.w);
            }
            Log::msg(&format!(
                "OIDN RTLightmap applied {width}x{height} directional={directional}"
            ));
            true
        }
    }
}

impl Drop for Oidn {
    fn drop(&mut self) {
        unsafe {
            if !self.buffer.is_null() {
                (self.release_buffer)(self.buffer);
            }
            if !self.filter.is_null() {
                (self.release_filter)(self.filter);
            }
            if !self.device.is_null() {
                (self.release_device)(self.device);
            }
        }
    }
}
