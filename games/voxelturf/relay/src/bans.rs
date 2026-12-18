//! The connector's ban list (bans.json). Voxel Turf's own list keeps no expiry, so the relay keeps the timed
//! record here, puts every ban in the game's list too, and lifts it there when it runs out.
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

pub struct Bans {
    path: Option<PathBuf>,
    rows: Mutex<BTreeMap<String, Ban>>,
}

impl Bans {
    pub fn new(path: Option<PathBuf>) -> Self {
        let mut rows = BTreeMap::new();
        if let Some(Value::Array(list)) = path.as_ref().and_then(|p| std::fs::read_to_string(p).ok()).and_then(|t| serde_json::from_str(&t).ok()) {
            for b in list {
                let id = b["steamId"].as_str().unwrap_or("");
                // An expiry that cannot be read must not turn a timed ban into a permanent one.
                let expires = match &b["expiresAt"] {
                    Value::Null => None,
                    v => Some(v.as_str().and_then(crate::time::parse_iso).unwrap_or(0)),
                };
                if is_steam_id(id) {
                    rows.insert(id.into(), Ban { name: b["name"].as_str().unwrap_or("").into(), reason: b["reason"].as_str().unwrap_or("").into(), expires });
                }
            }
        }
        Bans { path, rows: Mutex::new(rows) }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, BTreeMap<String, Ban>> {
        self.rows.lock().unwrap_or_else(|e| e.into_inner())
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

    /// Bans whose time is up. They stay in the list until the game's own list has lifted them too.
    pub fn expired(&self, now_ms: i64) -> Vec<(String, Ban)> {
        self.lock().iter().filter(|(_, b)| b.expires.is_some_and(|e| e <= now_ms)).map(|(id, b)| (id.clone(), b.clone())).collect()
    }

    pub fn list(&self, now_ms: i64) -> Value {
        let rows = self.lock();
        rows.iter()
            .filter(|(_, b)| b.expires.is_none_or(|e| e > now_ms))
            .map(|(id, b)| {
                json!({
                    "player": identity(id, Some(&b.name)),
                    "reason": if b.reason.is_empty() { Value::Null } else { json!(b.reason) },
                    "expiresAt": b.expires.map(crate::time::iso),
                })
            })
            .collect()
    }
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
        assert_eq!(again.list(3000).as_array().unwrap().len(), 1);
        assert_eq!(again.expired(3000).len(), 1);
        assert_eq!(again.list(3000)[0]["player"]["name"], b);
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::write(&dir, "a file where the folder was").unwrap();
        assert!(again.remove(b).is_err() && again.active(b, 0).is_some(), "not saved, so still banned");
        std::fs::remove_file(&dir).unwrap();
        assert_eq!((again.remove(b).unwrap(), again.remove(b).unwrap()), (true, false));
        let _ = std::fs::remove_dir_all(dir);
    }
}
