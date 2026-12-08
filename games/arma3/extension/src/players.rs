//! Who is online (from the addon's snapshots) and who was ever seen (players.json).
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Mutex;

pub fn is_steam_id(s: &str) -> bool {
    s.len() == 17 && s.starts_with("7656") && s.bytes().all(|b| b.is_ascii_digit())
}

#[derive(Clone, Debug, Default)]
pub struct Player {
    pub steam_id: String,
    pub name: String,
    pub online: bool,
    pub ping: i64,
    pub pos: Option<[f64; 3]>,
    /// Snapshots in a row without this player; a missed disconnect is repaired after two.
    missed: u8,
}

impl Player {
    pub fn to_takaro(&self) -> Value {
        let mut o = identity(&self.steam_id, Some(&self.name));
        if self.online && self.ping > 0 {
            o["ping"] = json!(self.ping);
        }
        o
    }
}

/// The identity fields Takaro matches players on. Arma 3's player UID is the SteamID64.
pub fn identity(steam_id: &str, name: Option<&str>) -> Value {
    json!({
        "gameId": steam_id,
        "name": name.filter(|n| !n.is_empty()).unwrap_or(steam_id),
        "steamId": steam_id,
        "platformId": format!("steam:{steam_id}"),
    })
}

#[derive(Debug, PartialEq)]
pub enum Change {
    Joined(String),
    Left(String),
}

/// One user in a snapshot, as the addon reports it.
pub struct Seen {
    pub steam_id: String,
    pub name: String,
    pub ping: i64,
    pub pos: Option<[f64; 3]>,
}

pub struct Registry {
    path: Option<PathBuf>,
    players: Mutex<BTreeMap<String, Player>>,
    /// Who was online when the server last stopped; nobody has told Takaro they left.
    cut_off: Mutex<Vec<String>>,
    saving: Mutex<()>,
}

impl Registry {
    pub fn new(path: Option<PathBuf>) -> Self {
        let mut players = BTreeMap::new();
        let mut cut_off = Vec::new();
        if let Some(Value::Array(rows)) = path.as_ref().and_then(|p| std::fs::read_to_string(p).ok()).and_then(|t| serde_json::from_str(&t).ok()) {
            for r in rows {
                let id = r["steamId"].as_str().unwrap_or("").to_string();
                if is_steam_id(&id) {
                    if r["online"] == true {
                        cut_off.push(id.clone());
                    }
                    let pos = r["pos"].as_array().filter(|a| a.len() == 3).map(|a| [0, 1, 2].map(|i| a[i].as_f64().unwrap_or(0.0)));
                    players.insert(id.clone(), Player { steam_id: id, name: r["name"].as_str().unwrap_or("").into(), pos, ..Default::default() });
                }
            }
        }
        Registry { path, players: Mutex::new(players), cut_off: Mutex::new(cut_off), saving: Mutex::new(()) }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, BTreeMap<String, Player>> {
        self.players.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn get(&self, steam_id: &str) -> Option<Player> {
        self.lock().get(steam_id).cloned()
    }

    pub fn online(&self) -> Vec<Player> {
        self.lock().values().filter(|p| p.online).cloned().collect()
    }

    /// The players whose session ended with the previous server process. Empty after the first call.
    pub fn take_cut_off(&self) -> Vec<Player> {
        let ids = std::mem::take(&mut *self.cut_off.lock().unwrap_or_else(|e| e.into_inner()));
        ids.iter().filter_map(|id| self.get(id)).collect()
    }

    /// Marks a player online. True when they were not.
    pub fn join(&self, steam_id: &str, name: &str) -> bool {
        let mut map = self.lock();
        let p = map.entry(steam_id.into()).or_insert_with(|| Player { steam_id: steam_id.into(), ..Default::default() });
        if !name.is_empty() {
            p.name = name.into();
        }
        p.missed = 0;
        !std::mem::replace(&mut p.online, true)
    }

    /// Marks a player offline. True when they were online.
    pub fn leave(&self, steam_id: &str) -> bool {
        self.lock().get_mut(steam_id).map(|p| std::mem::replace(&mut p.online, false)).unwrap_or(false)
    }

    /// Applies a snapshot and repairs joins and leaves whose event never came (mission change, crash of a client).
    pub fn snapshot(&self, seen: Vec<Seen>) -> Vec<Change> {
        let mut changes = Vec::new();
        let ids: std::collections::HashSet<String> = seen.iter().map(|s| s.steam_id.clone()).collect();
        for s in seen {
            if self.join(&s.steam_id, &s.name) {
                changes.push(Change::Joined(s.steam_id.clone()));
            }
            if let Some(p) = self.lock().get_mut(&s.steam_id) {
                p.ping = s.ping;
                if s.pos.is_some() {
                    p.pos = s.pos;
                }
            }
        }
        for p in self.lock().values_mut().filter(|p| p.online && !ids.contains(&p.steam_id)) {
            p.missed += 1;
            if p.missed >= 2 {
                p.online = false;
                changes.push(Change::Left(p.steam_id.clone()));
            }
        }
        changes
    }

    pub fn save(&self) {
        let Some(path) = &self.path else { return };
        let _one_writer = self.saving.lock().unwrap_or_else(|e| e.into_inner());
        let rows: Vec<Value> = self.lock().values().map(|p| json!({"steamId": p.steam_id, "name": p.name, "pos": p.pos, "online": p.online})).collect();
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
    const A: &str = "76561190000000001";

    fn seen() -> Vec<Seen> {
        vec![Seen { steam_id: A.into(), name: "Al".into(), ping: 20, pos: Some([1.0, 2.0, 3.0]) }]
    }

    #[test]
    fn events_fire_once_per_session() {
        let r = Registry::new(None);
        assert!(r.join(A, "Al"));
        assert!(!r.join(A, "Al"));
        assert_eq!(r.snapshot(seen()), []);
        assert!(r.leave(A));
        assert!(!r.leave(A));
    }

    #[test]
    fn a_stopped_server_leaves_its_players_to_the_next_start() {
        let path = std::env::temp_dir().join(format!("takaro-players-{}.json", std::process::id()));
        let r = Registry::new(Some(path.clone()));
        r.join(A, "Al");
        r.save();
        let next = Registry::new(Some(path.clone()));
        assert!(next.online().is_empty());
        assert_eq!(next.take_cut_off().iter().map(|p| p.name.as_str()).collect::<Vec<_>>(), ["Al"]);
        assert!(next.take_cut_off().is_empty());
        next.save();
        assert!(Registry::new(Some(path.clone())).take_cut_off().is_empty());
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn snapshots_repair_missed_events() {
        let r = Registry::new(None);
        assert_eq!(r.snapshot(seen()), [Change::Joined(A.into())]);
        assert_eq!(r.snapshot(vec![]), []);
        assert_eq!(r.snapshot(vec![]), [Change::Left(A.into())]);
        assert_eq!(r.get(A).unwrap().pos, Some([1.0, 2.0, 3.0]), "the last position stays known");
    }
}
