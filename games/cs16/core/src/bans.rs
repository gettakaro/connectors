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

pub struct Bans {
    path: Option<PathBuf>,
    rows: Mutex<BTreeMap<String, Ban>>,
    /// Where an unreadable ban file was put aside.
    pub put_aside: Option<PathBuf>,
}

impl Bans {
    pub fn new(path: Option<PathBuf>) -> Self {
        let mut rows = BTreeMap::new();
        let mut put_aside = None;
        let saved = path.as_ref().filter(|p| p.exists()).map(|p| std::fs::read_to_string(p).ok().and_then(|t| serde_json::from_str(&t).ok()));
        if let (Some(p), Some(None | Some(Value::Null | Value::Bool(_) | Value::Number(_) | Value::String(_) | Value::Object(_)))) = (&path, &saved) {
            // The next ban would overwrite it, and the owner may still repair it by hand.
            let aside = p.with_extension("json.unreadable");
            let _ = std::fs::rename(p, &aside);
            put_aside = Some(aside);
        }
        if let Some(Some(Value::Array(list))) = saved {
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
        Bans { path, rows: Mutex::new(rows), put_aside }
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

    pub fn list(&self, now_ms: i64) -> Value {
        let mut rows = self.lock();
        let before = rows.len();
        rows.retain(|_, b| b.expires.is_none_or(|e| e > now_ms));
        if rows.len() != before {
            self.save(&rows);
        }
        rows.iter()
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
        assert_eq!(again.list(3000)[0]["player"]["name"], b);
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::write(&dir, "a file where the folder was").unwrap();
        assert!(again.remove(b).is_err() && again.active(b, 0).is_some(), "not saved, so still banned");
        std::fs::remove_file(&dir).unwrap();
        assert_eq!((again.remove(b).unwrap(), again.remove(b).unwrap()), (true, false));
        for broken in ["[{\"steamId\":", "{}"] {
            std::fs::write(dir.join("bans.json"), broken).unwrap();
            let aside = Bans::new(Some(dir.join("bans.json"))).put_aside.expect("not read as an empty list");
            assert_eq!(std::fs::read_to_string(aside).unwrap(), broken);
        }
        let _ = std::fs::remove_dir_all(dir);
    }
}
