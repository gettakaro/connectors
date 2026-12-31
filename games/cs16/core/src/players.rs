//! Who is online (from the game's snapshots) and who was ever seen (players.json).
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Mutex;

pub fn is_steam_id(s: &str) -> bool {
    s.len() == 17 && s.starts_with("7656") && s.bytes().all(|b| b.is_ascii_digit())
}

/// The SteamID64 of "STEAM_0:1:23456". None for bots, HLTV, LAN players and ids Steam has not confirmed yet.
pub fn steam64(auth: &str) -> Option<String> {
    let mut parts = auth.strip_prefix("STEAM_")?.split(':');
    let (_, y, z) = (parts.next()?.parse::<u8>().ok()?, parts.next()?.parse::<u64>().ok()?, parts.next()?.parse::<u64>().ok()?);
    (parts.next().is_none() && y <= 1 && z > 0 && z < 1 << 31).then(|| (76561197960265728 + z * 2 + y).to_string())
}

/// The reverse, to name a player towards the game. The game may use STEAM_0 or STEAM_1, so compare the rest.
pub fn auth_tail(steam_id: &str) -> Option<String> {
    let n = steam_id.parse::<u64>().ok()?.checked_sub(76561197960265728)?;
    Some(format!("{}:{}", n & 1, n >> 1))
}

#[derive(Clone, Debug, Default)]
pub struct Player {
    pub steam_id: String,
    pub name: String,
    pub online: bool,
    pub ping: i64,
    pub ip: String,
    pub pos: Option<[f64; 3]>,
    /// The map `pos` is on.
    pub map: String,
    /// Online, but not on the running map yet.
    pub loading: bool,
    /// Snapshots in a row without this player; a missed disconnect is repaired after two.
    missed: u8,
}

impl Player {
    pub fn to_takaro(&self) -> Value {
        let mut o = identity(&self.steam_id, Some(&self.name));
        if self.online && self.ping > 0 {
            o["ping"] = json!(self.ping);
        }
        if self.online && !self.ip.is_empty() {
            o["ip"] = json!(self.ip);
        }
        o
    }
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

#[derive(Debug, PartialEq)]
pub enum Change {
    Joined(String),
    Left(String),
}

/// One user in a snapshot, as the game reports it.
pub struct Seen {
    pub steam_id: String,
    pub name: String,
    pub ping: i64,
    pub ip: String,
    pub pos: Option<[f64; 3]>,
}

pub struct Registry {
    path: Option<PathBuf>,
    /// Which Takaro account the saved state belongs to (see `account_key`).
    account: String,
    players: Mutex<BTreeMap<String, Player>>,
    /// Who was online when the server last stopped; nobody has told Takaro they left.
    cut_off: Mutex<Vec<String>>,
    /// Held while writing; true once only `save_last` may write.
    saving: Mutex<bool>,
}

impl Registry {
    /// `account` names the Takaro account this process reports to. Who was online and where players were, saved for
    /// another account, is not used: those players never joined this one.
    pub fn new(path: Option<PathBuf>, account: &str) -> Self {
        let mut players = BTreeMap::new();
        let mut cut_off = Vec::new();
        if let Some(Value::Array(rows)) = path.as_ref().and_then(|p| std::fs::read_to_string(p).ok()).and_then(|t| serde_json::from_str(&t).ok()) {
            for r in rows {
                let id = r["steamId"].as_str().unwrap_or("").to_string();
                if is_steam_id(&id) {
                    let ours = r["account"] == account;
                    if ours && r["online"] == true {
                        cut_off.push(id.clone());
                    }
                    let pos = r["pos"].as_array().filter(|a| a.len() == 3 && ours).map(|a| [0, 1, 2].map(|i| a[i].as_f64().unwrap_or(0.0)));
                    let map = if ours { r["map"].as_str().unwrap_or("") } else { "" };
                    players.insert(id.clone(), Player { steam_id: id, name: r["name"].as_str().unwrap_or("").into(), pos, map: map.into(), ..Default::default() });
                }
            }
        }
        Registry { path, account: account.into(), players: Mutex::new(players), cut_off: Mutex::new(cut_off), saving: Mutex::new(false) }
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

    pub fn moved(&self, steam_id: &str, map: &str, pos: [f64; 3]) {
        if let Some(p) = self.lock().get_mut(steam_id) {
            p.pos = Some(pos);
            p.map = map.into();
        }
    }

    /// Marks a player offline. True when they were online.
    pub fn leave(&self, steam_id: &str) -> bool {
        self.lock().get_mut(steam_id).map(|p| std::mem::replace(&mut p.online, false)).unwrap_or(false)
    }

    /// Applies a snapshot and repairs joins and leaves whose event never came (crash of a client).
    pub fn snapshot(&self, map: &str, seen: Vec<Seen>) -> Vec<Change> {
        let mut changes = Vec::new();
        let ids: std::collections::HashSet<String> = seen.iter().map(|s| s.steam_id.clone()).collect();
        for s in seen {
            if self.join(&s.steam_id, &s.name) {
                changes.push(Change::Joined(s.steam_id.clone()));
            }
            if let Some(p) = self.lock().get_mut(&s.steam_id) {
                p.ping = s.ping;
                p.loading = s.pos.is_none();
                p.ip = s.ip;
                if s.pos.is_some() {
                    p.pos = s.pos;
                    p.map = map.into();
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
        let last = self.saving.lock().unwrap_or_else(|e| e.into_inner());
        if !*last {
            self.write();
        }
    }

    /// Saves now and makes every later `save` do nothing, for a server that stops.
    pub fn save_last(&self) {
        let mut last = self.saving.lock().unwrap_or_else(|e| e.into_inner());
        *last = true;
        self.write();
    }

    fn write(&self) {
        let Some(path) = &self.path else { return };
        let rows: Vec<Value> = self.lock().values().map(|p| json!({"steamId": p.steam_id, "name": p.name, "pos": p.pos, "map": p.map, "online": p.online, "account": self.account})).collect();
        write_atomic(path, &serde_json::to_string_pretty(&rows).unwrap_or_default());
    }
}

/// A short fingerprint of the Takaro URL, identity token and registration token: a change of any of them can mean another
/// Takaro account. The tokens themselves are not written to disk.
pub fn account_key(ws_url: &str, identity_token: &str, registration_token: &str) -> String {
    let d = ring::digest::digest(&ring::digest::SHA256, format!("{ws_url}\n{identity_token}\n{registration_token}").as_bytes());
    d.as_ref()[..8].iter().map(|b| format!("{b:02x}")).collect()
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
        vec![Seen { steam_id: A.into(), name: "Al".into(), ping: 20, ip: String::new(), pos: Some([1.0, 2.0, 3.0]) }]
    }

    #[test]
    fn steam_ids_convert_both_ways() {
        assert_eq!(steam64("STEAM_0:1:100").as_deref(), Some("76561197960265929"));
        assert_eq!(steam64("STEAM_1:1:100"), steam64("STEAM_0:1:100"));
        assert_eq!(auth_tail("76561197960265929").as_deref(), Some("1:100"));
        for bad in ["BOT", "HLTV", "STEAM_ID_LAN", "STEAM_ID_PENDING", "VALVE_ID_LAN", "STEAM_0:0:0", "STEAM_0:2:5", ""] {
            assert_eq!(steam64(bad), None, "{bad}");
        }
    }

    #[test]
    fn events_fire_once_per_session() {
        let r = Registry::new(None, "a");
        assert!(r.join(A, "Al"));
        assert!(!r.join(A, "Al"));
        assert_eq!(r.snapshot("de_dust2", seen()), []);
        assert!(r.leave(A));
        assert!(!r.leave(A));
    }

    #[test]
    fn a_stopped_server_leaves_its_players_to_the_next_start() {
        let path = std::env::temp_dir().join(format!("takaro-players-{}.json", std::process::id()));
        let r = Registry::new(Some(path.clone()), "a");
        r.join(A, "Al");
        r.moved(A, "de_dust2", [1.0, 2.0, 3.0]);
        r.save();
        let elsewhere = Registry::new(Some(path.clone()), "b");
        assert!(elsewhere.take_cut_off().is_empty(), "Al never joined account b");
        assert_eq!((elsewhere.get(A).unwrap().pos, elsewhere.get(A).unwrap().name.as_str()), (None, "Al"));
        let next = Registry::new(Some(path.clone()), "a");
        assert!(next.online().is_empty());
        assert_eq!(next.get(A).unwrap().pos, Some([1.0, 2.0, 3.0]));
        assert_eq!(next.take_cut_off().iter().map(|p| p.name.as_str()).collect::<Vec<_>>(), ["Al"]);
        assert!(next.take_cut_off().is_empty());
        next.save();
        assert!(Registry::new(Some(path.clone()), "a").take_cut_off().is_empty());
        assert_ne!(account_key("wss://x/", "id", "t1"), account_key("wss://x/", "id", "t2"));
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn snapshots_repair_missed_events() {
        let r = Registry::new(None, "a");
        assert_eq!(r.snapshot("de_dust2", seen()), [Change::Joined(A.into())]);
        assert_eq!(r.snapshot("de_dust2", vec![]), []);
        assert_eq!(r.snapshot("de_dust2", vec![]), [Change::Left(A.into())]);
        assert_eq!(r.get(A).unwrap().pos, Some([1.0, 2.0, 3.0]), "the last position stays known");
    }
}
