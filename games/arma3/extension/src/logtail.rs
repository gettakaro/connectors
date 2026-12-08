//! Follows the server's own log. The engine keeps it open (the .rpt file, or the file stdout goes to), so the open
//! files of this process name it; a new file after a restart or rotation is picked up by itself.
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

const LOOK_AGAIN: Duration = Duration::from_secs(15);

#[derive(Default)]
pub struct LogTail {
    open: Option<(PathBuf, File, u64)>,
    looked: Option<Instant>,
    partial: Vec<u8>,
}

impl LogTail {
    pub fn poll(&mut self) -> Vec<String> {
        if self.looked.is_none_or( |t| t.elapsed() > LOOK_AGAIN) {
            self.looked = Some(Instant::now());
            if let Some(path) = find_log() {
                match &self.open {
                    None => self.follow(&path, true),
                    Some((p, f, _)) if *p != path || replaced(f, &path) => {
                        let mut lines = self.read();
                        self.follow(&path, false);
                        lines.extend(self.read());
                        return lines;
                    }
                    Some(_) => {}
                }
            }
        }
        self.read()
    }

    /// Starts at the end (the start-up lines are noise) or at the beginning.
    pub fn follow(&mut self, path: &Path, at_end: bool) {
        self.partial.clear();
        self.open = File::open(path).ok().map(|f| {
            let at = if at_end { f.metadata().map(|m| m.len()).unwrap_or(0) } else { 0 };
            (path.to_path_buf(), f, at)
        });
    }

    pub fn read(&mut self) -> Vec<String> {
        let Some((_, file, at)) = self.open.as_mut() else { return Vec::new() };
        let len = file.metadata().map(|m| m.len()).unwrap_or(0);
        if len < *at {
            *at = 0; // truncated
            self.partial.clear();
        }
        let mut buf = Vec::new();
        if file.seek(SeekFrom::Start(*at)).is_err() || file.take(256 * 1024).read_to_end(&mut buf).is_err() {
            return Vec::new();
        }
        *at += buf.len() as u64;
        self.partial.extend(buf);
        let Some(end) = self.partial.iter().rposition(|b| *b == b'\n') else { return Vec::new() };
        let done: Vec<u8> = self.partial.drain(..=end).collect();
        String::from_utf8_lossy(&done).lines().map(|l| l.trim_end().to_string()).filter(|l| !l.is_empty()).collect()
    }
}

/// A new file under the same name, after a rotation.
#[cfg(unix)]
fn replaced(open: &File, path: &Path) -> bool {
    use std::os::unix::fs::MetadataExt;
    matches!((open.metadata(), path.metadata()), (Ok(a), Ok(b)) if (a.dev(), a.ino()) != (b.dev(), b.ino()))
}

/// Windows does not let a file be replaced while the server has it open.
#[cfg(windows)]
fn replaced(_: &File, _: &Path) -> bool {
    false
}

#[cfg(unix)]
fn find_log() -> Option<PathBuf> {
    let target = |fd: &str| std::fs::read_link(format!("/proc/self/fd/{fd}")).ok().filter(|p| p.is_file());
    let mut rpt = None;
    for e in std::fs::read_dir("/proc/self/fd").ok()?.flatten() {
        if let Some(p) = e.file_name().to_str().and_then(target) {
            if p.extension().is_some_and(|x| x.eq_ignore_ascii_case("rpt")) {
                rpt = Some(p);
            }
        }
    }
    rpt.or_else(|| target("2")).or_else(|| target("1"))
}

#[cfg(windows)]
fn find_log() -> Option<PathBuf> {
    let args: Vec<String> = std::env::args().collect();
    let dir = match crate::config::start_param(&args, "profiles").filter(|p| !p.is_empty()) {
        Some(p) => std::env::current_dir().ok()?.join(p),
        None => PathBuf::from(std::env::var_os("LOCALAPPDATA")?).join("Arma 3"),
    };
    std::fs::read_dir(dir)
        .ok()?
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("rpt")))
        .max_by_key(|p| p.metadata().and_then(|m| m.modified()).ok())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn follows_whole_lines_and_survives_truncation() {
        let path = std::env::temp_dir().join(format!("takaro-tail-{}.rpt", std::process::id()));
        std::fs::write(&path, "one\ntw").unwrap();
        let mut t = LogTail::default();
        t.follow(&path, false);
        assert_eq!(t.read(), ["one"]);
        std::fs::write(&path, "one\ntwo\n").unwrap();
        assert_eq!(t.read(), ["two"]);
        std::fs::write(&path, "new\n").unwrap();
        assert_eq!(t.read(), ["new"]);
        let _ = std::fs::remove_file(path);
    }
}
