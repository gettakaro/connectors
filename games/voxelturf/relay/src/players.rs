//! Who is online (from the game's join and leave messages) and who was ever seen (players.json).
//!
//! Voxel Turf names a player by the Steam account id, the 32-bit number of a SteamID3 `[U:1:<id>]`. Takaro gets the
//! SteamID64: 76561197960265728 + id.
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Mutex;

const STEAM64_BASE: u64 = 76_561_197_960_265_728;

pub fn is_steam_id(s: &str) -> bool {
    s.len() == 17 && s.starts_with("7656") && s.bytes().all(|b| b.is_ascii_digit())
}

/// SteamID64 for a game player id; None for 0 and for ids that are not Steam accounts.
pub fn steam64(account: u64) -> Option<String> {
    (account > 0 && account <= u64::from(u32::MAX)).then(|| (STEAM64_BASE + account).to_string())
}

/// The game's player id for a SteamID64 (or for a bare account id).
pub fn account(id: &str) -> Option<u64> {
    let n: u64 = id.trim().parse().ok()?;
    if n > STEAM64_BASE && n - STEAM64_BASE <= u64::from(u32::MAX) {
        return Some(n - STEAM64_BASE);
    }
    None
}

/// The identity fields Takaro matches players on.
pub fn identity(steam_id: &str, name: Option<&str>) -> Value {
    json!({
        "gameId": steam_id,
        "name": name.filter(|n| !n.is_empty()).unwrap_or(steam_id),
        "steamId": steam_id,
        "platformId": format!("steam:{steam_id}"),
    })
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Player {
    pub steam_id: String,
    pub name: String,
    pub online: bool,
    pub pos: Option<[f64; 3]>,
    pub level: Option<i64>,
}

impl Player {
    pub fn to_takaro(&self) -> Value {
        identity(&self.steam_id, Some(&self.name))
    }
}

pub struct Registry {
    path: Option<PathBuf>,
    players: Mutex<BTreeMap<String, Player>>,
}

impl Registry {
    pub fn new(path: Option<PathBuf>) -> Self {
        let mut players = BTreeMap::new();
        if let Some(Value::Array(list)) = path.as_ref().and_then(|p| std::fs::read_to_string(p).ok()).and_then(|t| serde_json::from_str(&t).ok()) {
            for p in list {
                let id = p["steamId"].as_str().unwrap_or("");
                if is_steam_id(id) {
                    let online = p["online"].as_bool().unwrap_or(false);
                    players.insert(id.to_string(), Player { steam_id: id.into(), name: p["name"].as_str().unwrap_or("").into(), online, pos: None, level: p["level"].as_i64() });
                }
            }
        }
        Registry { path, players: Mutex::new(players) }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, BTreeMap<String, Player>> {
        self.players.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn get(&self, id: &str) -> Option<Player> {
        self.lock().get(id).cloned()
    }

    pub fn online(&self) -> Vec<Player> {
        self.lock().values().filter(|p| p.online).cloned().collect()
    }

    /// A player's name, from the online list or from the last time they were seen.
    pub fn by_name(&self, name: &str) -> Option<Player> {
        self.lock().values().find(|p| p.name.eq_ignore_ascii_case(name)).cloned()
    }

    /// True when the player was not online before.
    pub fn join(&self, id: &str, name: &str, pos: Option<[f64; 3]>) -> bool {
        let mut players = self.lock();
        let p = players.entry(id.to_string()).or_insert_with(|| Player { steam_id: id.into(), ..Player::default() });
        let was = p.online;
        p.online = true;
        if !name.is_empty() {
            p.name = name.into();
        }
        if pos.is_some() {
            p.pos = pos;
        }
        !was
    }

    /// Forgets who was online without telling anyone: they were online for another Takaro game server.
    pub fn forget_online(&self) {
        for p in self.lock().values_mut() {
            p.online = false;
            p.pos = None;
        }
    }

    /// True when the player was online.
    pub fn leave(&self, id: &str) -> bool {
        self.lock().get_mut(id).is_some_and(|p| std::mem::replace(&mut p.online, false))
    }

    pub fn moved(&self, id: &str, pos: [f64; 3]) {
        if let Some(p) = self.lock().get_mut(id) {
            p.pos = Some(pos);
        }
    }

    pub fn set_level(&self, id: &str, level: i64) {
        if let Some(p) = self.lock().get_mut(id) {
            p.level = Some(level);
        }
    }

    /// Settles the list with a full snapshot from the game: who it does not list has left, who it lists is here.
    /// Returns (joined, left) ids.
    pub fn settle(&self, seen: &[(String, String, Option<[f64; 3]>)]) -> (Vec<String>, Vec<String>) {
        let mut joined = Vec::new();
        for (id, name, pos) in seen {
            if self.join(id, name, *pos) {
                joined.push(id.clone());
            }
        }
        let here: Vec<&String> = seen.iter().map(|s| &s.0).collect();
        let gone: Vec<String> = self.online().into_iter().map(|p| p.steam_id).filter(|id| !here.contains(&id)).collect();
        for id in &gone {
            self.leave(id);
        }
        (joined, gone)
    }

    pub fn save(&self) {
        let Some(path) = &self.path else { return };
        let rows: Vec<Value> = self
            .lock()
            .values()
            .map(|p| json!({"steamId": p.steam_id, "name": p.name, "online": p.online, "level": p.level}))
            .collect();
        write_atomic(path, &serde_json::to_string_pretty(&rows).unwrap_or_default());
    }
}

/// Write to a temporary file first, so a crash never leaves half a file.
pub fn write_atomic(path: &std::path::Path, text: &str) -> bool {
    if let Some(dir) = path.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    let tmp = path.with_extension("tmp");
    std::fs::write(&tmp, text).and_then(|_| std::fs::rename(&tmp, path)).is_ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn steam_ids_round_trip() {
        assert_eq!(steam64(12_345_678).as_deref(), Some("76561197972611406"));
        assert_eq!(account("76561197972611406"), Some(12_345_678));
        assert_eq!(steam64(0), None);
        assert_eq!(account("12345678"), None);
        assert_eq!(account("not a number"), None);
        assert!(is_steam_id(&steam64(1).unwrap()));
    }

    #[test]
    fn settle_finds_missed_joins_and_leaves() {
        let r = Registry::new(None);
        assert!(r.join("76561190000000001", "Al", None));
        assert!(!r.join("76561190000000001", "Al", None));
        let (j, l) = r.settle(&[("76561190000000002".into(), "Bo".into(), Some([1.0, 2.0, 3.0]))]);
        assert_eq!((j, l), (vec!["76561190000000002".to_string()], vec!["76561190000000001".to_string()]));
        assert_eq!(r.online().len(), 1);
        assert_eq!(r.by_name("bo").unwrap().pos, Some([1.0, 2.0, 3.0]));
    }
}
