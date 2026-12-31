//! The connector's ban list (bans.json). The game's own ban list keeps no reason and no end date, so the connector keeps
//! its own and turns banned players away itself, also while Takaro is unreachable.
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

#[derive(Debug)]
pub struct SaveFailed;

/// Why the list cannot be given to Takaro: Takaro deletes its own record of a ban that a list leaves out.
#[derive(Debug)]
pub struct Incomplete(pub String);

pub struct Bans {
    path: Option<PathBuf>,
    rows: Mutex<BTreeMap<String, Ban>>,
    /// Where bans that could not be read were copied to, this start.
    pub put_aside: Option<PathBuf>,
    /// The file is there but could not be read or copied aside, so it must not be written.
    blocked: bool,
}

impl Bans {
    pub fn new(path: Option<PathBuf>) -> Self {
        let mut rows = BTreeMap::new();
        let mut put_aside = None;
        let mut blocked = false;
        let Some(p) = path.as_ref().filter(|p| p.exists()) else {
            return Bans { path, rows: Mutex::new(rows), put_aside, blocked };
        };
        let Ok(bytes) = std::fs::read(p) else {
            return Bans { path, rows: Mutex::new(rows), put_aside, blocked: true };
        };
        let mut complete = false;
        if let Ok(Value::Array(list)) = serde_json::from_slice::<Value>(&bytes) {
            complete = true;
            for b in list {
                let id = b["steamId"].as_str().unwrap_or("");
                let expires = match &b["expiresAt"] {
                    Value::Null => Some(None),
                    v => v.as_str().and_then(crate::time::parse_iso).map(Some),
                };
                // A row that cannot be read is kept in the copy: dropping it, or reading it as permanent, changes a ban.
                match expires.filter(|_| is_steam_id(id)) {
                    Some(expires) => {
                        rows.insert(id.into(), Ban { name: b["name"].as_str().unwrap_or("").into(), reason: b["reason"].as_str().unwrap_or("").into(), expires });
                    }
                    None => complete = false,
                }
            }
        }
        if !complete {
            // The next ban would overwrite it, and the owner may still repair it by hand.
            match copy_aside(p, &bytes) {
                Some(aside) => put_aside = Some(aside),
                None => blocked = true,
            }
        }
        Bans { path, rows: Mutex::new(rows), put_aside, blocked }
    }

    /// A copy of unreadable bans that the owner has not restored or deleted yet.
    pub fn unrestored(&self) -> Option<PathBuf> {
        let path = self.path.as_ref()?;
        let prefix = format!("{}.unreadable", path.file_name()?.to_string_lossy());
        std::fs::read_dir(path.parent()?).ok()?.flatten().map(|e| e.path()).find(|f| f.file_name().is_some_and(|n| n.to_string_lossy().starts_with(&prefix)))
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, BTreeMap<String, Ban>> {
        self.rows.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn save(&self, rows: &BTreeMap<String, Ban>) -> bool {
        let Some(path) = &self.path else { return true };
        if self.blocked {
            return false;
        }
        let list: Vec<Value> = rows
            .iter()
            .map(|(id, b)| json!({"steamId": id, "name": b.name, "reason": b.reason, "expiresAt": b.expires.map(crate::time::iso)}))
            .collect();
        write_atomic(path, &serde_json::to_string_pretty(&list).unwrap_or_default())
    }

    /// Changes the list only when the change is on disk: a ban must not come back, or vanish, with a restart.
    fn commit(&self, change: impl FnOnce(&mut BTreeMap<String, Ban>) -> bool) -> Result<bool, SaveFailed> {
        let mut rows = self.lock();
        let mut next = rows.clone();
        if !change(&mut next) {
            return Ok(false);
        }
        if !self.save(&next) {
            return Err(SaveFailed);
        }
        *rows = next;
        Ok(true)
    }

    pub fn add(&self, steam_id: &str, ban: Ban) -> Result<(), SaveFailed> {
        self.commit(|rows| {
            rows.insert(steam_id.into(), ban);
            true
        })
        .map(|_| ())
    }

    /// Ok(false) when there was no such ban.
    pub fn remove(&self, steam_id: &str) -> Result<bool, SaveFailed> {
        self.commit(|rows| rows.remove(steam_id).is_some())
    }

    pub fn active(&self, steam_id: &str, now_ms: i64) -> Option<Ban> {
        self.lock().get(steam_id).filter(|b| b.expires.is_none_or(|e| e > now_ms)).cloned()
    }

    pub fn list(&self, now_ms: i64) -> Result<Value, Incomplete> {
        if self.blocked {
            return Err(Incomplete("bans.json could not be read; nothing is saved until the server restarts with a readable file".into()));
        }
        if let Some(copy) = self.unrestored() {
            let name = copy.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
            return Err(Incomplete(format!("some saved bans could not be read; add them back to bans.json from {name}, then delete {name}")));
        }
        let mut rows = self.lock();
        let before = rows.len();
        rows.retain(|_, b| b.expires.is_none_or(|e| e > now_ms));
        if rows.len() != before {
            self.save(&rows);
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
            .collect::<Vec<_>>()
            .into())
    }
}

/// Copies the file to `bans.json.unreadable`, or with a number when that holds other bytes: an older copy may still
/// hold bans. A copy of the same bytes from an earlier start is used again.
fn copy_aside(path: &std::path::Path, bytes: &[u8]) -> Option<PathBuf> {
    let names = std::iter::once(path.with_extension("json.unreadable")).chain((1..1000).map(|i| path.with_extension(format!("json.unreadable.{i}"))));
    for aside in names {
        match std::fs::read(&aside) {
            Ok(old) if old == bytes => return Some(aside),
            Ok(_) => continue,
            Err(_) if aside.exists() => continue,
            Err(_) => return std::fs::write(&aside, bytes).is_ok().then_some(aside),
        }
    }
    None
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
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("bans.json");
        for (n, broken) in ["[{\"steamId\":", "{}"].into_iter().enumerate() {
            std::fs::write(&file, broken).unwrap();
            let bans = Bans::new(Some(file.clone()));
            let aside = bans.put_aside.clone().expect("not read as an empty list");
            assert_eq!(std::fs::read_to_string(&aside).unwrap(), broken);
            assert_eq!(aside.file_name().unwrap().to_string_lossy(), ["bans.json.unreadable", "bans.json.unreadable.1"][n], "an older copy is kept");
            assert!(bans.list(0).is_err(), "a short list would make Takaro forget bans");
            bans.add(a, Ban { name: String::new(), reason: String::new(), expires: None }).unwrap();
            assert!(Bans::new(Some(file.clone())).list(0).is_err(), "also after a restart");
        }
        // One row with an end date that cannot be read: the others are enforced, the file is copied, nothing is dropped.
        for f in std::fs::read_dir(&dir).unwrap() {
            std::fs::remove_file(f.unwrap().path()).unwrap();
        }
        let text = format!("[{{\"steamId\":\"{a}\",\"expiresAt\":\"later\"}},{{\"steamId\":\"{b}\",\"expiresAt\":null}}]");
        std::fs::write(&file, &text).unwrap();
        let bans = Bans::new(Some(file.clone()));
        assert!(bans.active(b, 0).is_some() && bans.active(a, 0).is_none());
        assert_eq!(std::fs::read_to_string(bans.put_aside.as_ref().unwrap()).unwrap(), text);
        assert!(bans.list(0).is_err());
        assert_eq!(Bans::new(Some(file.clone())).put_aside, bans.put_aside, "the same copy is used again");
        std::fs::remove_file(bans.put_aside.as_ref().unwrap()).unwrap();
        assert_eq!(bans.list(0).unwrap().as_array().unwrap().len(), 1, "the owner deleted the copy");
        let _ = std::fs::remove_dir_all(dir);
    }
}
