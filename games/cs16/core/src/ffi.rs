//! The C functions the Metamod plugin calls (declared in module/core.h), all from the game thread. No panic may cross
//! this border: it would take the server down.
use crate::app::App;
use crate::config::{Config, FILE_NAME};
use std::ffi::{c_char, c_int, CStr};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::PathBuf;
use std::sync::{Arc, OnceLock};

static APP: OnceLock<Arc<App>> = OnceLock::new();

unsafe fn text(p: *const c_char) -> String {
    if p.is_null() { String::new() } else { CStr::from_ptr(p).to_string_lossy().into_owned() }
}

/// Copies text into the caller's buffer, cut at a character border and always terminated.
unsafe fn put(out: *mut c_char, size: c_int, text: &str) {
    if out.is_null() || size <= 0 {
        return;
    }
    let mut n = text.len().min(size as usize - 1);
    while !text.is_char_boundary(n) {
        n -= 1;
    }
    std::ptr::copy_nonoverlapping(text.as_ptr(), out.cast::<u8>(), n);
    *out.add(n) = 0;
}

/// # Safety
/// `game_dir` is a terminated string: the full path of the cstrike folder.
#[no_mangle]
pub unsafe extern "C" fn takaro_start(game_dir: *const c_char) {
    let game_dir = PathBuf::from(text(game_dir));
    let _ = catch_unwind(AssertUnwindSafe(|| {
        APP.get_or_init(|| {
            let home = game_dir.join("addons").join("takaro");
            let file = home.join(FILE_NAME);
            let found = std::fs::read(&file).ok();
            let app = App::new(Config::parse(&String::from_utf8_lossy(found.as_deref().unwrap_or_default())), Some(home), Some(game_dir.clone()));
            match found {
                Some(_) => app.log.info(&format!("config {}", file.display())),
                None => app.tell_console(&format!("{} not found: copy {FILE_NAME}.example and fill it in", file.display())),
            }
            app
        });
    }));
}

/// # Safety
/// Both are terminated strings; `data` is JSON.
#[no_mangle]
pub unsafe extern "C" fn takaro_event(kind: *const c_char, data: *const c_char) {
    let (kind, data) = (text(kind), text(data));
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(app) = APP.get() {
            app.from_game(&kind, &data);
        }
    }));
}

/// The next thing Takaro wants from the game: `<function>\n<argument>\n...` in `out`. Returns its id, or -1 when there is nothing.
///
/// # Safety
/// `out` has room for `size` bytes.
#[no_mangle]
pub unsafe extern "C" fn takaro_next(out: *mut c_char, size: c_int) -> c_int {
    let next = catch_unwind(AssertUnwindSafe(|| APP.get().and_then(|app| app.link.next()))).ok().flatten();
    match next {
        Some((id, line)) => {
            put(out, size, &line);
            id as c_int
        }
        None => -1,
    }
}

/// # Safety
/// `body` is a terminated string: JSON when `ok`, else the reason.
#[no_mangle]
pub unsafe extern "C" fn takaro_answer(id: c_int, ok: c_int, body: *const c_char) {
    let body = text(body);
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(app) = APP.get() {
            let result = if ok != 0 { serde_json::from_str(&body).map_err(|e| format!("unreadable answer from the game: {e}")) } else { Err(body) };
            app.link.answer(id as u32, result);
        }
    }));
}

/// 1 when this SteamID is banned, with the text for the player in `why`.
///
/// # Safety
/// `auth` is a terminated string and `why` has room for `size` bytes.
#[no_mangle]
pub unsafe extern "C" fn takaro_banned(auth: *const c_char, why: *mut c_char, size: c_int) -> c_int {
    let auth = text(auth);
    let reason = catch_unwind(AssertUnwindSafe(|| APP.get()?.ban_text(&crate::players::steam64(&auth)?))).ok().flatten();
    if let Some(r) = &reason {
        put(why, size, r);
    }
    c_int::from(reason.is_some())
}

/// The server is going down: gives the last events a moment to reach Takaro.
#[no_mangle]
pub extern "C" fn takaro_stop() {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(app) = APP.get() {
            app.stop();
        }
    }));
}
