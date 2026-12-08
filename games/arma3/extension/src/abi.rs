//! The C functions Arma 3 calls. No panic may cross this border: it would take the server down.
use crate::app::App;
use crate::config::{data_dir, start_param, Config, ServerCfg, FILE_NAME};
use std::ffi::{c_char, c_int, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::PathBuf;
use std::sync::{Arc, OnceLock};

type Callback = extern "system" fn(*const c_char, *const c_char, *const c_char) -> c_int;

static APP: OnceLock<Arc<App>> = OnceLock::new();
static CALLBACK: OnceLock<Callback> = OnceLock::new();

fn app() -> &'static Arc<App> {
    APP.get_or_init(|| {
        let args: Vec<String> = std::env::args_os().map(|a| a.to_string_lossy().into_owned()).collect();
        let cwd = std::env::current_dir().unwrap_or_default();
        let mod_dir = library_path().and_then(|p| p.parent().map(|d| d.to_path_buf())).unwrap_or_else(|| cwd.join("@takaro"));
        let data = data_dir(&args, &cwd, &mod_dir);
        let found = [data.join(FILE_NAME), mod_dir.join(FILE_NAME)].into_iter().find(|p| p.is_file());
        let cfg = Config::parse(&found.as_ref().and_then(|p| std::fs::read(p).ok()).map(|b| String::from_utf8_lossy(&b).into_owned()).unwrap_or_default());
        let server = start_param(&args, "config")
            .and_then(|p| std::fs::read(cwd.join(p)).ok())
            .map(|b| ServerCfg::parse(&String::from_utf8_lossy(&b)))
            .unwrap_or_default();
        let app = App::new(cfg, Some(data.clone()), server);
        match &found {
            Some(p) => app.log.info(&format!("config {}", p.display())),
            None => app.log.error(&format!("{FILE_NAME} not found in {} or {}", data.display(), mod_dir.display())),
        }
        app.link.set_push(Box::new(|function, data| {
            let (Some(cb), Ok(f), Ok(d)) = (CALLBACK.get(), CString::new(function), CString::new(data)) else { return false };
            cb(c"takaro".as_ptr(), f.as_ptr(), d.as_ptr()) >= 0
        }));
        app
    })
}

/// The file this library was loaded from. Also keeps the library loaded until the process ends: Arma unloads extensions
/// on exit while our threads still run, which crashed the Windows server.
#[cfg(unix)]
fn library_path() -> Option<PathBuf> {
    use std::os::unix::ffi::OsStrExt;
    let mut info: libc::Dl_info = unsafe { std::mem::zeroed() };
    let found = unsafe { libc::dladdr(library_path as *const libc::c_void, &mut info) } != 0 && !info.dli_fname.is_null();
    if found {
        unsafe { libc::dlopen(info.dli_fname, libc::RTLD_NOW | libc::RTLD_NOLOAD | libc::RTLD_NODELETE) };
    }
    let path = found.then(|| PathBuf::from(std::ffi::OsStr::from_bytes(unsafe { CStr::from_ptr(info.dli_fname) }.to_bytes())))?;
    std::fs::canonicalize(path).ok()
}

#[cfg(windows)]
fn library_path() -> Option<PathBuf> {
    use std::os::windows::ffi::OsStringExt;
    #[link(name = "kernel32")]
    extern "system" {
        fn GetModuleHandleExW(flags: u32, address: *const std::ffi::c_void, module: *mut *mut std::ffi::c_void) -> i32;
        fn GetModuleFileNameW(module: *mut std::ffi::c_void, name: *mut u16, size: u32) -> u32;
    }
    const FROM_ADDRESS_AND_PIN: u32 = 4 | 1;
    let mut module = std::ptr::null_mut();
    let mut buf = [0u16; 1024];
    let len = unsafe {
        if GetModuleHandleExW(FROM_ADDRESS_AND_PIN, library_path as *const std::ffi::c_void, &mut module) == 0 {
            return None;
        }
        GetModuleFileNameW(module, buf.as_mut_ptr(), buf.len() as u32)
    };
    (len > 0).then(|| PathBuf::from(std::ffi::OsString::from_wide(&buf[..len as usize])))
}

/// Copies text into the engine's buffer, cut at a character border and always terminated.
unsafe fn put(output: *mut c_char, size: usize, text: &str) {
    if output.is_null() || size == 0 {
        return;
    }
    let mut n = text.len().min(size - 1);
    while !text.is_char_boundary(n) {
        n -= 1;
    }
    std::ptr::copy_nonoverlapping(text.as_ptr(), output.cast::<u8>(), n);
    *output.add(n) = 0;
}

/// # Safety
/// Called by the engine with a buffer of `size` bytes.
#[no_mangle]
pub unsafe extern "system" fn RVExtensionVersion(output: *mut c_char, size: u32) {
    put(output, size as usize, crate::profile::VERSION);
}

/// # Safety
/// Called by the engine with a buffer of `size` bytes and a terminated string.
#[no_mangle]
pub unsafe extern "system" fn RVExtension(output: *mut c_char, size: u32, function: *const c_char) {
    if function.is_null() {
        return put(output, size as usize, "");
    }
    let input = CStr::from_ptr(function).to_string_lossy();
    let answer = catch_unwind(AssertUnwindSafe(|| app().from_game(&input))).unwrap_or_default();
    put(output, size as usize, &answer);
}

/// # Safety
/// Called once by the engine after the library is loaded.
#[no_mangle]
pub unsafe extern "system" fn RVExtensionRegisterCallback(callback: Callback) {
    let _ = CALLBACK.set(callback);
}
