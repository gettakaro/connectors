//! The connector's ban list (bans.json). Arma 3's own ban list has no expiry and no reason, so the connector keeps
//! its own and removes banned players itself, also while Takaro is unreachable.
use crate::players::{identity, is_steam_id, write_atomic};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Mutex;

#[derive(Clone, Debug, PartialEq)]
pub struct Ban {
    pub name: String,
    pub reason: String,
    /// Unix milliseconds; None is permanent.
    pub expires: Option<i64>,
}

/// Why a ban could not be changed or listed; the text goes to Takaro.
#[derive(Debug)]
pub struct BanError(pub String);

struct State {
    rows: BTreeMap<String, Ban>,
    /// False while bans.json exists but could not be read: nothing may be saved over it.
    loaded: bool,
    problem: Option<String>,
}

pub struct Bans {
    path: Option<PathBuf>,
    state: Mutex<State>,
}

impl Bans {
    pub fn new(path: Option<PathBuf>) -> Self {
        let bans = Bans { path, state: Mutex::new(State { rows: BTreeMap::new(), loaded: false, problem: None }) };
        bans.ensure_loaded(&mut bans.lock());
        bans
    }

    /// What is wrong with the stored bans, for the log; None when all of them are in force.
    pub fn problem(&self) -> Option<String> {
        let mut state = self.lock();
        if !self.ensure_loaded(&mut state) {
            return state.problem.clone();
        }
        self.unrestored_copy().map(|copy| {
            format!(
                "some stored bans could not be read and are not enforced; they are in {}. Stop the server, add them to bans.json, delete the copy and start the server",
                copy.display()
            )
        })
    }

    /// Reads the file unless that already worked. A file that cannot be read is retried on every call; one that
    /// cannot be parsed is copied aside first, then the bans that could be read are used.
    fn ensure_loaded(&self, state: &mut State) -> bool {
        if state.loaded {
            return true;
        }
        let Some(path) = &self.path else {
            state.loaded = true;
            return true;
        };
        let bytes = match std::fs::read(path) {
            Ok(b) => Some(b),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
            Err(e) => {
                state.problem = Some(format!("the stored bans in {} could not be read ({e})", path.display()));
                return false;
            }
        };
        let mut rows = BTreeMap::new();
        if let Some(bytes) = bytes {
            if let Some(problem) = parse(&bytes, &mut rows) {
                if let Err(e) = keep_copy(path, &bytes) {
                    state.problem = Some(format!("{}: {problem}, and no copy could be made ({e})", path.display()));
                    return false;
                }
            }
        }
        state.rows = rows;
        state.loaded = true;
        state.problem = None;
        true
    }

    fn require_loaded(&self, state: &mut State) -> Result<(), BanError> {
        if self.ensure_loaded(state) {
            Ok(())
        } else {
            Err(BanError(format!("the stored bans could not be loaded: {}", state.problem.clone().unwrap_or_default())))
        }
    }

    /// The copy of a ban file that could not be read, until someone restores or deletes it.
    fn unrestored_copy(&self) -> Option<PathBuf> {
        let path = self.path.as_ref()?;
        let stem = path.file_stem()?.to_string_lossy().into_owned();
        let prefix = format!("{stem}.unreadable-");
        let mut copies: Vec<PathBuf> = std::fs::read_dir(path.parent()?)
            .ok()?
            .flatten()
            .map(|e| e.path())
            .filter(|p| p.file_name().map(|n| n.to_string_lossy()).is_some_and(|n| n.starts_with(&prefix) && n.ends_with(".json")))
            .collect();
        copies.sort();
        copies.into_iter().next()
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
        let mut state = self.lock();
        self.require_loaded(&mut state)?;
        let mut next = state.rows.clone();
        if !change(&mut next) {
            return Ok(false);
        }
        if !self.save(&next) {
            return Err(BanError("the ban list could not be saved to disk".into()));
        }
        state.rows = next;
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

    /// Answers from the bans that could be read, also while the file is broken.
    pub fn active(&self, steam_id: &str, now_ms: i64) -> Option<Ban> {
        self.lock().rows.get(steam_id).filter(|b| b.expires.is_none_or(|e| e > now_ms)).cloned()
    }

    /// Refuses while the list is known to be short: Takaro deletes its own record of a ban that a list leaves out.
    pub fn list(&self, now_ms: i64) -> Result<Value, BanError> {
        let mut state = self.lock();
        self.require_loaded(&mut state)?;
        if let Some(copy) = self.unrestored_copy() {
            let name = copy.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
            return Err(BanError(format!("some stored bans could not be read; see {name} next to bans.json")));
        }
        let rows = &mut state.rows;
        let before = rows.len();
        rows.retain(|_, b| b.expires.is_none_or(|e| e > now_ms));
        if rows.len() != before {
            // An ended ban left in the file does no harm: it is dropped again on the next load.
            self.save(rows);
        }
        Ok(rows
            .iter()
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
    let list = match std::str::from_utf8(bytes).map_err(|e| e.to_string()).and_then(|t| serde_json::from_str::<Value>(t).map_err(|e| e.to_string())) {
        Ok(Value::Array(list)) => list,
        Ok(_) => return Some("not a list of bans".into()),
        Err(e) => return Some(format!("not a readable ban list ({e})")),
    };
    let mut unreadable = 0;
    for b in &list {
        let id = b["steamId"].as_str().unwrap_or("");
        let expires = match &b["expiresAt"] {
            Value::Null => Some(None),
            v => v.as_str().and_then(crate::time::parse_iso).map(Some),
        };
        match expires {
            Some(expires) if is_steam_id(id) => {
                rows.insert(id.into(), Ban { name: b["name"].as_str().unwrap_or("").into(), reason: b["reason"].as_str().unwrap_or("").into(), expires });
            }
            _ => unreadable += 1,
        }
    }
    (unreadable > 0).then(|| format!("{unreadable} of {} stored bans could not be read", list.len()))
}

/// Named after the content, so starting again with the same broken file keeps one copy.
fn keep_copy(path: &std::path::Path, bytes: &[u8]) -> std::io::Result<()> {
    use std::hash::{Hash, Hasher};
    let mut h = std::collections::hash_map::DefaultHasher::new();
    bytes.hash(&mut h);
    let copy = path.with_extension(format!("unreadable-{:016x}.json", h.finish()));
    if copy.exists() {
        return Ok(());
    }
    let tmp = copy.with_extension("tmp");
    std::fs::write(&tmp, bytes).and_then(|_| std::fs::rename(&tmp, &copy))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expiry_and_reload() {
        let dir = std::env::temp_dir().join(format!("takaro-bans-{}", std::process::id()));
        let path = dir.join("bans.json");
        let (a, b) = ("76561190000000001", "76561190000000002");
        let bans = Bans::new(Some(path.clone()));
        bans.add(a, Ban { name: "Al".into(), reason: "r".into(), expires: Some(2000) }).unwrap();
        bans.add(b, Ban { name: String::new(), reason: String::new(), expires: None }).unwrap();
        let again = Bans::new(Some(path));
        assert!(again.active(a, 1999).is_some());
        assert!(again.active(a, 2000).is_none());
        assert_eq!(again.list(3000).unwrap().as_array().unwrap().len(), 1);
        assert_eq!(again.list(3000).unwrap()[0]["player"]["name"], b);
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::write(&dir, "a file where the folder was").unwrap();
        assert!(again.remove(b).is_err() && again.active(b, 0).is_some(), "not saved, so still banned");
        std::fs::remove_file(&dir).unwrap();
        assert_eq!((again.remove(b).unwrap(), again.remove(b).unwrap()), (true, false));
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn an_unreadable_file_is_kept_and_never_listed_short() {
        let dir = std::env::temp_dir().join(format!("takaro-bans-cut-{}", std::process::id()));
        let path = dir.join("bans.json");
        let (a, b, c) = ("76561190000000001", "76561190000000002", "76561190000000003");
        let _ = std::fs::remove_dir_all(&dir);
        let bans = Bans::new(Some(path.clone()));
        bans.add(a, Ban { name: "Al".into(), reason: String::new(), expires: None }).unwrap();
        bans.add(b, Ban { name: "Bo".into(), reason: String::new(), expires: None }).unwrap();
        let text = std::fs::read_to_string(&path).unwrap();
        std::fs::write(&path, &text[..text.len() * 2 / 3]).unwrap();

        let again = Bans::new(Some(path.clone()));
        assert!(again.problem().is_some());
        assert!(again.list(0).is_err(), "a short list would make Takaro forget bans");
        let copies: Vec<_> = std::fs::read_dir(&dir).unwrap().flatten().filter(|e| e.file_name().to_string_lossy().contains("unreadable")).collect();
        assert_eq!(copies.len(), 1);
        assert_eq!(std::fs::read_to_string(copies[0].path()).unwrap(), text[..text.len() * 2 / 3]);
        again.add(c, Ban { name: "Cy".into(), reason: String::new(), expires: None }).unwrap();
        assert!(std::fs::read_to_string(copies[0].path()).unwrap().contains(a), "the copy is never overwritten");
        std::fs::remove_file(copies[0].path()).unwrap();
        assert_eq!(again.list(0).unwrap().as_array().unwrap().len(), 1, "listed again once the copy is gone");

        // A row with an unreadable expiry is kept aside too, not dropped.
        std::fs::write(&path, format!(r#"[{{"steamId":"{a}","expiresAt":"soon"}},{{"steamId":"{b}","expiresAt":null}}]"#)).unwrap();
        let rows = Bans::new(Some(path.clone()));
        assert!(rows.active(b, 0).is_some() && rows.active(a, 0).is_none());
        assert!(rows.list(0).is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(unix)]
    #[test]
    fn a_file_that_cannot_be_read_blocks_changes() {
        use std::os::unix::fs::PermissionsExt;
        let dir = std::env::temp_dir().join(format!("takaro-bans-ro-{}", std::process::id()));
        let path = dir.join("bans.json");
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(&path, r#"[{"steamId":"76561190000000001","expiresAt":null}]"#).unwrap();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o000)).unwrap();
        if std::fs::read(&path).is_ok() {
            let _ = std::fs::remove_dir_all(&dir);
            return; // running as root: the file is readable anyway
        }
        let bans = Bans::new(Some(path.clone()));
        assert!(bans.list(0).is_err() && bans.add("76561190000000002", Ban { name: String::new(), reason: String::new(), expires: None }).is_err());
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o644)).unwrap();
        assert_eq!(bans.list(0).unwrap().as_array().unwrap().len(), 1, "read again on the next call");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
