//! The connector's ban list (bans.json). Voxel Turf's own list keeps no expiry, so the relay keeps the timed
//! record here, puts every ban in the game's list too, and lifts it there when it runs out.
use crate::log::Log;
use crate::players::{identity, is_steam_id, write_atomic};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

#[derive(Clone, Debug, PartialEq)]
pub struct Ban {
    pub name: String,
    pub reason: String,
    /// Unix milliseconds; None is permanent.
    pub expires: Option<i64>,
}

/// Why a ban list change or read did not happen; the text is for the Takaro answer and the log.
#[derive(Debug, PartialEq)]
pub struct BanError(pub String);

#[derive(Default)]
struct State {
    rows: BTreeMap<String, Ban>,
    /// The file was read (or is not there yet). Until then nothing is saved: a save would overwrite bans not read.
    loaded: bool,
    problem: Option<String>,
}

pub struct Bans {
    path: Option<PathBuf>,
    log: Option<Arc<Log>>,
    state: Mutex<State>,
}

impl Bans {
    pub fn new(path: Option<PathBuf>, log: Option<Arc<Log>>) -> Self {
        let bans = Bans { path, log, state: Mutex::default() };
        bans.ensure_loaded(&mut bans.lock());
        bans
    }

    fn warn(&self, msg: &str) {
        if let Some(l) = &self.log {
            l.warn(msg);
        }
    }

    /// Reads the file unless that already worked. While it returns false the bans read so far are enforced, but
    /// nothing is saved; every call tries again. Bans that cannot be read are copied aside first.
    fn ensure_loaded(&self, s: &mut State) -> bool {
        if s.loaded {
            return true;
        }
        let Some(path) = &self.path else {
            s.loaded = true;
            return true;
        };
        let bytes = match std::fs::read(path) {
            Ok(b) => Some(b),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
            Err(e) => return self.not_loaded(s, &format!("cannot read {}: {e}", path.display())),
        };
        let mut rows = BTreeMap::new();
        if let Some(bytes) = bytes {
            if let Some(problem) = parse(&bytes, &mut rows) {
                if let Err(e) = keep_copy(path, &bytes) {
                    s.rows = rows;
                    return self.not_loaded(s, &format!("{}: {problem}, and it could not be copied aside: {e}", path.display()));
                }
                self.warn(&format!("{}: {problem}", path.display()));
            }
        }
        s.rows = rows;
        s.loaded = true;
        s.problem = None;
        if let Some(copy) = self.unrestored_copy() {
            self.warn(&format!(
                "the bans that could not be read are in {} and are not enforced, and Takaro cannot sync bans: stop the relay, add those bans to {}, delete the copy and start the relay",
                copy.display(),
                path.display()
            ));
        }
        true
    }

    fn not_loaded(&self, s: &mut State, problem: &str) -> bool {
        if s.problem.as_deref() != Some(problem) {
            self.warn(&format!("{problem}; trying again, no ban is saved until it works"));
        }
        s.problem = Some(problem.into());
        false
    }

    fn require_loaded(&self, s: &mut State) -> Result<(), BanError> {
        if self.ensure_loaded(s) {
            Ok(())
        } else {
            Err(BanError(format!("the stored bans could not be loaded: {}", s.problem.as_deref().unwrap_or("unknown"))))
        }
    }

    /// A copy of bans that could not be read that nobody has restored or deleted yet.
    fn unrestored_copy(&self) -> Option<PathBuf> {
        let path = self.path.as_ref()?;
        let stem = path.file_stem()?.to_str()?.to_string();
        let dir = path.parent()?;
        std::fs::read_dir(dir).ok()?.flatten().map(|e| e.path()).find(|p| {
            p.file_name().and_then(|n| n.to_str()).is_some_and(|n| n.starts_with(&format!("{stem}.unreadable-")) && n.ends_with(".json"))
        })
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn save(&self, rows: &BTreeMap<String, Ban>) -> bool {
        let Some(path) = &self.path else { return true };
        let list: Vec<Value> = rows
            .iter()
            .map(|(id, b)| json!({"steamId": id, "name": b.name, "reason": b.reason, "expiresAt": b.expires.map(crate::time::iso)}))
            .collect();
        write_atomic(path, &serde_json::to_string_pretty(&list).unwrap_or_default())
    }

    /// Changes the list only when the change is on disk: a ban must not come back, or vanish, with a restart.
    fn commit(&self, change: impl FnOnce(&mut BTreeMap<String, Ban>) -> bool) -> Result<bool, BanError> {
        let mut s = self.lock();
        self.require_loaded(&mut s)?;
        let mut next = s.rows.clone();
        if !change(&mut next) {
            return Ok(false);
        }
        if !self.save(&next) {
            return Err(BanError("the ban list could not be saved to disk".into()));
        }
        s.rows = next;
        Ok(true)
    }

    pub fn add(&self, steam_id: &str, ban: Ban) -> Result<(), BanError> {
        self.commit(|rows| {
            rows.insert(steam_id.into(), ban);
            true
        })
        .map(|_| ())
    }

    /// Ok(false) when there was no such ban.
    pub fn remove(&self, steam_id: &str) -> Result<bool, BanError> {
        self.commit(|rows| rows.remove(steam_id).is_some())
    }

    pub fn active(&self, steam_id: &str, now_ms: i64) -> Option<Ban> {
        let mut s = self.lock();
        self.ensure_loaded(&mut s);
        s.rows.get(steam_id).filter(|b| b.expires.is_none_or(|e| e > now_ms)).cloned()
    }

    /// Bans whose time is up. They stay in the list until the game's own list has lifted them too.
    pub fn expired(&self, now_ms: i64) -> Vec<(String, Ban)> {
        let mut s = self.lock();
        if !self.ensure_loaded(&mut s) {
            return Vec::new();
        }
        s.rows.iter().filter(|(_, b)| b.expires.is_some_and(|e| e <= now_ms)).map(|(id, b)| (id.clone(), b.clone())).collect()
    }

    /// An error while the list is known to be short: Takaro deletes its own record of a ban that a list leaves out.
    pub fn list(&self, now_ms: i64) -> Result<Value, BanError> {
        let mut s = self.lock();
        self.require_loaded(&mut s)?;
        if let Some(copy) = self.unrestored_copy() {
            let name = copy.file_name().and_then(|n| n.to_str()).unwrap_or("").to_string();
            return Err(BanError(format!("some stored bans could not be read; see {name} in the relay's takaro-data folder")));
        }
        Ok(s.rows
            .iter()
            .filter(|(_, b)| b.expires.is_none_or(|e| e > now_ms))
            .map(|(id, b)| {
                json!({
                    "player": identity(id, Some(&b.name)),
                    "reason": if b.reason.is_empty() { Value::Null } else { json!(b.reason) },
                    "expiresAt": b.expires.map(crate::time::iso),
                })
            })
            .collect())
    }
}

/// Takes in every ban it can read; returns what was wrong, or None.
fn parse(bytes: &[u8], rows: &mut BTreeMap<String, Ban>) -> Option<String> {
    let list = match std::str::from_utf8(bytes).ok().map(|t| serde_json::from_str::<Value>(t.trim_start_matches('\u{feff}'))) {
        Some(Ok(Value::Array(list))) => list,
        Some(Ok(_)) => return Some("not a list of bans".into()),
        Some(Err(e)) => return Some(format!("not a readable ban list ({e})")),
        None => return Some("not UTF-8 text".into()),
    };
    let mut unreadable = 0;
    for b in &list {
        let id = b["steamId"].as_str().unwrap_or("");
        let text = |k: &str| match &b[k] {
            Value::Null => Some(String::new()),
            Value::String(s) => Some(s.clone()),
            _ => None,
        };
        let expires = match &b["expiresAt"] {
            Value::Null => Some(None),
            Value::String(s) => crate::time::parse_iso(s).map(Some),
            _ => None,
        };
        match (is_steam_id(id), text("name"), text("reason"), expires) {
            (true, Some(name), Some(reason), Some(expires)) => {
                rows.insert(id.into(), Ban { name, reason, expires });
            }
            _ => unreadable += 1,
        }
    }
    (unreadable > 0).then(|| format!("{unreadable} of {} stored bans could not be read", list.len()))
}

/// Named after the content, so starting again with the same broken file keeps one copy.
fn keep_copy(path: &std::path::Path, bytes: &[u8]) -> std::io::Result<()> {
    let hash: String = ring::digest::digest(&ring::digest::SHA256, bytes).as_ref()[..6].iter().map(|b| format!("{b:02x}")).collect();
    let stem = path.file_stem().and_then(|n| n.to_str()).unwrap_or("bans");
    let copy = path.with_file_name(format!("{stem}.unreadable-{hash}.json"));
    if copy.exists() {
        return Ok(());
    }
    let tmp = copy.with_extension("tmp");
    std::fs::write(&tmp, bytes)?;
    std::fs::rename(&tmp, &copy)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expiry_and_reload() {
        let dir = std::env::temp_dir().join(format!("takaro-bans-{}", std::process::id()));
        let path = dir.join("bans.json");
        let (a, b) = ("76561190000000001", "76561190000000002");
        let bans = Bans::new(Some(path.clone()), None);
        bans.add(a, Ban { name: "Al".into(), reason: "r".into(), expires: Some(2000) }).unwrap();
        bans.add(b, Ban { name: String::new(), reason: String::new(), expires: None }).unwrap();
        let again = Bans::new(Some(path), None);
        assert!(again.active(a, 1999).is_some());
        assert!(again.active(a, 2000).is_none());
        assert_eq!(again.list(3000).unwrap().as_array().unwrap().len(), 1);
        assert_eq!(again.expired(3000).len(), 1);
        assert_eq!(again.list(3000).unwrap()[0]["player"]["name"], b);
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::write(&dir, "a file where the folder was").unwrap();
        assert!(again.remove(b).is_err() && again.active(b, 0).is_some(), "not saved, so still banned");
        std::fs::remove_file(&dir).unwrap();
        assert_eq!((again.remove(b).unwrap(), again.remove(b).unwrap()), (true, false));
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn an_unreadable_file_is_copied_aside_and_never_overwritten() {
        let dir = std::env::temp_dir().join(format!("takaro-bans-bad-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("bans.json");
        let (a, b, c) = ("76561190000000001", "76561190000000002", "76561190000000003");
        let good = format!(r#"[{{"steamId":"{a}","name":"Al","reason":"r","expiresAt":null}},{{"steamId":"{b}","name":"Bo","reason":"","expiresAt":"3021-01-01T00:00:00.000Z"}}]"#);
        let cut = &good[..good.len() - 1];
        std::fs::write(&path, cut).unwrap();
        let bans = Bans::new(Some(path.clone()), None);
        let copies = || std::fs::read_dir(&dir).unwrap().flatten().filter(|e| e.file_name().to_string_lossy().contains("unreadable")).count();
        assert_eq!(copies(), 1, "the cut file is copied aside");
        assert!(bans.list(0).is_err(), "listBans errors instead of answering a short list");
        bans.add(c, Ban { name: String::new(), reason: String::new(), expires: None }).unwrap();
        let again = Bans::new(Some(path.clone()), None);
        assert_eq!(copies(), 1, "one copy, and the original text is in it");
        let copy = std::fs::read_dir(&dir).unwrap().flatten().find(|e| e.file_name().to_string_lossy().contains("unreadable")).unwrap().path();
        assert_eq!(std::fs::read_to_string(&copy).unwrap(), cut);
        assert!(again.list(0).is_err());
        std::fs::remove_file(&copy).unwrap();
        assert_eq!(again.list(0).unwrap().as_array().unwrap().len(), 1, "after the copy is gone the list answers again");

        // A partly readable file: the readable bans are kept and enforced, the rest waits in the copy.
        std::fs::write(&path, format!(r#"[{{"steamId":"{a}","name":"Al","reason":"","expiresAt":null}},{{"steamId":"{b}","expiresAt":"soon"}}]"#)).unwrap();
        let partly = Bans::new(Some(path.clone()), None);
        assert!(partly.active(a, 0).is_some());
        assert!(partly.list(0).is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(unix)]
    #[test]
    fn a_file_that_cannot_be_read_blocks_saves() {
        use std::os::unix::fs::PermissionsExt;
        let dir = std::env::temp_dir().join(format!("takaro-bans-locked-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("bans.json");
        let text = r#"[{"steamId":"76561190000000001","name":"Al","reason":"","expiresAt":null}]"#;
        std::fs::write(&path, text).unwrap();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o000)).unwrap();
        if std::fs::read(&path).is_ok() {
            return; // running as root
        }
        let bans = Bans::new(Some(path.clone()), None);
        assert!(bans.list(0).is_err());
        assert!(bans.add("76561190000000002", Ban { name: String::new(), reason: String::new(), expires: None }).is_err());
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o644)).unwrap();
        assert_eq!(std::fs::read_to_string(&path).unwrap(), text, "not overwritten");
        assert_eq!(bans.list(0).unwrap().as_array().unwrap().len(), 1, "readable again: loaded on the next call");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
