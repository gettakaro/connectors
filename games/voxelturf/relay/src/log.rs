//! The relay's own log file (logs/takaro.log in its folder), with one rotation.
use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::PathBuf;
use std::sync::Mutex;

const MAX_BYTES: u64 = 5 * 1024 * 1024;

pub struct Log {
    path: Option<PathBuf>,
    file: Mutex<Option<File>>,
    debug: bool,
}

impl Log {
    pub fn new(path: Option<PathBuf>, debug: bool) -> Self {
        if let Some(p) = path.as_ref().and_then(|p| p.parent()) {
            let _ = std::fs::create_dir_all(p);
        }
        let file = path.as_ref().and_then(|p| OpenOptions::new().create(true).append(true).open(p).ok());
        Log { path, file: Mutex::new(file), debug }
    }

    pub fn debug(&self, msg: &str) {
        if self.debug {
            self.write("DEBUG", msg);
        }
    }
    pub fn info(&self, msg: &str) {
        self.write("INFO", msg);
    }
    pub fn warn(&self, msg: &str) {
        self.write("WARN", msg);
    }
    pub fn error(&self, msg: &str) {
        self.write("ERROR", msg);
    }

    fn write(&self, level: &str, msg: &str) {
        let line = format!("{} {} {}\n", crate::time::iso(crate::time::now_ms()), level, msg.replace('\n', " "));
        let mut guard = self.file.lock().unwrap_or_else(|e| e.into_inner());
        if let (Some(path), Some(f)) = (&self.path, guard.as_ref()) {
            if f.metadata().map(|m| m.len() > MAX_BYTES).unwrap_or(false) {
                *guard = None;
                let _ = std::fs::rename(path, path.with_extension("log.1"));
                *guard = OpenOptions::new().create(true).append(true).open(path).ok();
            }
        }
        if let Some(f) = guard.as_mut() {
            let _ = f.write_all(line.as_bytes());
        }
    }
}

/// Shortens a frame for the log and hides the tokens in it.
pub fn clip(s: &str, max: usize) -> String {
    let mut out = s.to_string();
    for key in ["\"registrationToken\":\"", "\"identityToken\":\""] {
        if let Some(i) = out.find(key) {
            let start = i + key.len();
            if let Some(len) = out[start..].find('"') {
                out.replace_range(start..start + len, "<redacted>");
            }
        }
    }
    let total = out.chars().count();
    if total > max {
        let cut: String = out.chars().take(max).collect();
        format!("{cut}…({total})")
    } else {
        out
    }
}
