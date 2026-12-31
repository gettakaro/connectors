//! Ties the parts together: what the game reports becomes state and Takaro events, what Takaro asks runs on workers.
use crate::actions::{self, steam_of, Failure};
use crate::bans::Bans;
use crate::client::{Client, Handler, Options, ReplyTo};
use crate::config::Config;
use crate::link::Link;
use crate::log::Log;
use crate::players::Registry;
use crate::map::Map;
use crate::profile::{Profile, VERSION};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering::SeqCst};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::time::{Duration, Instant};

const MAX_WORKERS: usize = 16;
const HUNDRED_YEARS_MS: i64 = 100 * 365 * 86_400_000;

pub struct App {
    pub cfg: Config,
    pub log: Arc<Log>,
    pub players: Registry,
    pub bans: Bans,
    pub link: Arc<Link>,
    pub profile: Profile,
    pub map: Map,
    client: OnceLock<Arc<Client>>,
    me: OnceLock<Weak<App>>,
    workers: AtomicUsize,
    log_budget: Mutex<(Instant, u32, u32)>,
    /// Unbans that could not reach the game yet: steamId -> name.
    unbans: Mutex<BTreeMap<String, String>>,
    /// Whether the game has the bans of bans.json in its own list since it last (re)connected.
    bans_synced: Mutex<bool>,
    /// takaro-data/account and the hash to write there once the game has dropped what it queued before.
    account: Mutex<Option<(PathBuf, String)>>,
}

type AfterReply = Box<dyn FnOnce(&App) + Send>;
thread_local! {
    static AFTER_REPLY: std::cell::RefCell<Option<AfterReply>> = const { std::cell::RefCell::new(None) };
}

impl App {
    pub fn new(cfg: Config, data: Option<PathBuf>, link: Arc<Link>, log: Arc<Log>) -> Arc<App> {
        let file = |name: &str| data.as_ref().map(|d| d.join(name));
        let players = Registry::new(file("players.json"));
        let mut account = None;
        if let Some(path) = file("account") {
            if let Some(hash) = new_account(&cfg, &path, &log) {
                // Who was online, and what the game still holds, belonged to the earlier game server.
                players.forget_online();
                players.save();
                link.set_fresh(true);
                account = Some((path, hash));
            }
        }
        let app = Arc::new(App {
            players,
            bans: Bans::new(file("bans.json"), Some(log.clone())),
            link,
            profile: Profile::default(),
            map: Map::new(data.as_ref().map(|d| d.join("map")).filter(|d| std::fs::create_dir_all(d).is_ok()), log.clone()),
            client: OnceLock::new(),
            me: OnceLock::new(),
            workers: AtomicUsize::new(0),
            log_budget: Mutex::new((Instant::now(), 0, 0)),
            unbans: Mutex::default(),
            bans_synced: Mutex::new(false),
            account: Mutex::new(account),
            cfg,
            log,
        });
        let _ = app.me.set(Arc::downgrade(&app));
        if let Some(v) = std::fs::read_to_string(app.cfg.game_dir.join("docs/CHANGES.txt")).ok().as_deref().and_then(crate::profile::game_version) {
            app.profile.set_game_version(&v);
        }
        app
    }

    pub fn position(&self, pos: Option<[f64; 3]>) -> Value {
        let Some([x, y, z]) = pos else { return Value::Null };
        let r = |v: f64| (v * 100.0).round() / 100.0;
        let mut p = json!({"x": r(x), "y": r(y), "z": r(z)});
        if let Some(d) = self.map.dimension() {
            p["dimension"] = json!(d);
        }
        p
    }

    fn emit(&self, kind: &str, data: Value) {
        // Without a registration token there is no Takaro game server to collect player data for.
        if self.cfg.registration_token.is_empty() {
            return;
        }
        if let Some(c) = self.client.get() {
            c.event(kind, data);
        }
    }

    fn spawn(&self, work: impl FnOnce(&App) + Send + 'static) {
        let Some(app) = self.me.get().and_then(Weak::upgrade) else { return };
        let _ = std::thread::Builder::new().name("takaro-work".into()).spawn(move || work(&app));
    }

    /// Runs after the reply to the current request has been queued.
    pub fn after_reply(&self, work: impl FnOnce(&App) + Send + 'static) {
        AFTER_REPLY.with(|a| *a.borrow_mut() = Some(Box::new(work)));
    }

    /// Connects to Takaro and starts the housekeeping thread.
    pub fn start(self: &Arc<Self>) {
        if self.cfg.registration_token.is_empty() {
            self.log.warn("REGISTRATION_TOKEN is empty; a server Takaro does not know yet will be refused");
        }
        let mut identify = json!({
            "identityToken": self.cfg.identity_token,
            "name": self.cfg.server_name,
            "game": "voxelturf",
            "connector": {"name": "takaro-voxelturf", "version": VERSION},
        });
        if !self.cfg.registration_token.is_empty() {
            identify["registrationToken"] = json!(self.cfg.registration_token);
        }
        let client = Client::new(Options::new(&self.cfg.ws_url, identify), self.log.clone());
        if self.client.set(client.clone()).is_ok() {
            if let Err(e) = client.start(self.clone()) {
                self.log.error(&format!("cannot start the connection thread: {e}"));
            }
            let app = self.clone();
            let _ = std::thread::Builder::new().name("takaro-house".into()).spawn(move || app.housekeeping());
        }
    }

    pub fn client(&self) -> Option<&Arc<Client>> {
        self.client.get()
    }

    // ------------------------------------------------------------------ from the game

    /// One whole message from the game's Lua. Runs on the link thread, so slow work goes to a worker.
    pub fn from_game(&self, command: &str, payload: &str) {
        let v: Value = match payload {
            "" => Value::Null,
            p => match serde_json::from_str(p) {
                Ok(v) => v,
                Err(e) => {
                    self.log.warn(&format!("the game sent an unreadable '{command}': {e}"));
                    return;
                }
            },
        };
        if self.link.is_fresh() && command != "hello" {
            // Queued by the game for the game server this relay worked for before (a mod older than the relay
            // ignores the hello's "new"); its hello settles who is online now.
            self.log.debug(&format!("dropped '{command}' queued for the earlier Takaro game server"));
            return;
        }
        match command {
            "hello" => {
                if let Some((path, hash)) = self.account.lock().unwrap_or_else(|e| e.into_inner()).take() {
                    if !crate::players::write_atomic(&path, &hash) {
                        self.log.warn(&format!("could not write {}", path.display()));
                    }
                }
                self.link.set_fresh(false);
                self.hello(&v)
            }
            "players" => self.snapshot(&v),
            "join" => self.joined(&v),
            "leave" => self.left(&v),
            "chat" => self.chat(&v),
            "death" => self.death(&v),
            "kill" => self.kill(&v),
            "map" => self.map_area(&v),
            "warn" => self.log.warn(&format!("game: {}", v.as_str().unwrap_or(""))),
            _ => self.log.warn(&format!("the game sent an unknown '{command}'")),
        }
    }

    /// The game (re)connected: settle who is online and lift bans that were lifted while it was away.
    fn hello(&self, v: &Value) {
        let version = v["version"].as_str().unwrap_or("?");
        if version != VERSION {
            self.log.warn(&format!("the takaro mod in the game is {version}, the relay is {VERSION}: install both from the same release"));
        }
        self.log.info(&format!("the game's takaro mod {version} is connected"));
        let w = &v["world"];
        if let (Some(name), Some(x0), Some(x1), Some(z0), Some(z1)) = (w["name"].as_str(), w["xmin"].as_i64(), w["xmax"].as_i64(), w["zmin"].as_i64(), w["zmax"].as_i64()) {
            if self.map.select(name, x0, x1, z0, z1) {
                if let Some(c) = self.client.get() {
                    c.send_capabilities(self.capabilities());
                }
            }
        }
        self.snapshot(&v["players"]);
        *self.bans_synced.lock().unwrap_or_else(|e| e.into_inner()) = false;
        self.spawn(|app| app.sync_bans());
    }

    /// Rows of game.players: [id, name, x, y, z, hp, dead, world, level, experience].
    pub fn update_positions(&self, rows: &Value) {
        for r in rows.as_array().into_iter().flatten() {
            let Some(id) = steam_of(&r[0]) else { continue };
            if let (Some(x), Some(y), Some(z)) = (r[2].as_f64(), r[3].as_f64(), r[4].as_f64()) {
                self.players.moved(&id, [x, y, z]);
            }
            if let Some(l) = r[8].as_i64() {
                self.players.set_level(&id, l);
            }
        }
    }

    fn snapshot(&self, rows: &Value) {
        let mut seen = Vec::new();
        for r in rows.as_array().into_iter().flatten() {
            let Some(id) = steam_of(&r[0]) else { continue };
            let pos = match (r[2].as_f64(), r[3].as_f64(), r[4].as_f64()) {
                (Some(x), Some(y), Some(z)) => Some([x, y, z]),
                _ => None,
            };
            seen.push((id, r[1].as_str().unwrap_or("").to_string(), pos));
        }
        let (joined, left) = self.players.settle(&seen);
        self.update_positions(rows);
        for id in joined {
            if self.turned_away(&id) {
                continue;
            }
            self.session_event("player-connected", &id);
        }
        for id in left {
            self.session_event("player-disconnected", &id);
        }
    }

    fn session_event(&self, kind: &str, id: &str) {
        let Some(p) = self.players.get(id) else { return };
        let mut data = json!({"player": p.to_takaro()});
        if p.pos.is_some() {
            data["position"] = self.position(p.pos);
        }
        self.emit(kind, data);
        self.spawn(|app| app.players.save());
    }

    fn joined(&self, r: &Value) {
        let Some(id) = steam_of(&r[0]) else { return };
        let pos = match (r[2].as_f64(), r[3].as_f64(), r[4].as_f64()) {
            (Some(x), Some(y), Some(z)) => Some([x, y, z]),
            _ => None,
        };
        let new = self.players.join(&id, r[1].as_str().unwrap_or(""), pos);
        if let Some(l) = r[8].as_i64() {
            self.players.set_level(&id, l);
        }
        if self.turned_away(&id) {
            return;
        }
        if new {
            self.session_event("player-connected", &id);
        }
    }

    /// A banned player who joins is removed again. Takaro hears nothing of the attempt: no connect, no disconnect.
    fn turned_away(&self, id: &str) -> bool {
        if self.bans.active(id, crate::time::now_ms()).is_none() {
            return false;
        }
        self.players.leave(id);
        self.check_ban(id);
        true
    }

    fn left(&self, v: &Value) {
        let Some(id) = steam_of(&v[0]) else { return };
        if self.players.leave(&id) {
            self.session_event("player-disconnected", &id);
        }
    }

    /// Removes a player banned in bans.json from the game, off the link's thread.
    fn check_ban(&self, id: &str) {
        if self.bans.active(id, crate::time::now_ms()).is_none() {
            return;
        }
        let id = id.to_string();
        self.spawn(move |app| {
            if let Err(e) = app.enforce_ban(&id) {
                app.log.warn(&format!("could not remove banned player {id}: {}", e.message));
            }
        });
    }

    pub fn enforce_ban(&self, id: &str) -> Result<Value, Failure> {
        let Some(ban) = self.bans.active(id, crate::time::now_ms()) else { return Ok(Value::Null) };
        // Takaro sends a permanent ban as one that ends in the year 3021.
        let until = ban.expires.filter(|e| e - crate::time::now_ms() < HUNDRED_YEARS_MS);
        let until = until.map_or(String::new(), |e| format!(" until {} UTC", crate::time::iso(e)[..16].replace('T', " ")));
        let why = if ban.reason.is_empty() { String::new() } else { format!(": {}", ban.reason) };
        actions::remove_player(self, id, &format!("Banned{until}{why}"))
    }

    pub fn queue_unban(&self, id: &str, name: &str) {
        self.unbans.lock().unwrap_or_else(|e| e.into_inner()).insert(id.into(), name.into());
    }

    /// Lifts bans in the game's own list (an admin's /ban) that Takaro lifted, also while the game was away.
    fn sync_bans(&self) {
        if !self.link.connected() {
            return;
        }
        let mut ok = true;
        let pending: Vec<(String, String)> = std::mem::take(&mut *self.unbans.lock().unwrap_or_else(|e| e.into_inner())).into_iter().collect();
        for (id, name) in pending {
            let Some(acc) = crate::players::account(&id) else { continue };
            if let Err(e) = self.link.call("unban", json!([acc, name.clone()])) {
                self.log.warn(&format!("could not lift the ban of {id} in the game's list: {}", e.message));
                self.queue_unban(&id, &name);
                ok = false;
            }
        }
        *self.bans_synced.lock().unwrap_or_else(|e| e.into_inner()) = ok;
    }

    /// ["global"|"whisper", ...]: [id, channel, text, recipientId|null]
    fn chat(&self, v: &Value) {
        let Some(id) = steam_of(&v[0]) else { return };
        let Some(p) = self.players.get(&id).filter(|p| p.online) else { return };
        let text = v[2].as_str().unwrap_or("");
        if text.trim().is_empty() {
            return;
        }
        let channel = if v[1].as_str() == Some("whisper") { "whisper" } else { "global" };
        let mut data = json!({"player": p.to_takaro(), "channel": channel, "msg": text});
        if channel == "whisper" {
            if let Some(r) = steam_of(&v[3]).and_then(|r| self.players.get(&r)) {
                data["recipient"] = r.to_takaro();
            }
        }
        if p.pos.is_some() {
            data["position"] = self.position(p.pos);
        }
        self.emit("chat-message", data);
    }

    /// [x0, z0, xs, zs, "rrggbb" per block]: the top-block colours of one sampled chunk.
    fn map_area(&self, v: &Value) {
        if let (Some(x0), Some(z0), Some(xs), Some(zs), Some(hex)) = (v[0].as_i64(), v[1].as_i64(), v[2].as_u64(), v[3].as_u64(), v[4].as_str()) {
            self.map.area(x0, z0, xs as usize, zs as usize, hex);
        }
    }

    /// [id, attackerId|null, x, y, z]
    fn death(&self, v: &Value) {
        let Some(id) = steam_of(&v[0]) else { return };
        let Some(p) = self.players.get(&id).filter(|p| p.online) else { return };
        let pos = [2, 3, 4].map(|i| v[i].as_f64().unwrap_or(0.0));
        let mut data = json!({"player": p.to_takaro(), "position": self.position(Some(pos))});
        if let Some(k) = steam_of(&v[1]).filter(|k| *k != id).and_then(|k| self.players.get(&k)) {
            data["attacker"] = k.to_takaro();
        }
        self.emit("player-death", data);
    }

    /// [id, entity, weapon|null, x, y, z]
    fn kill(&self, v: &Value) {
        let Some(id) = steam_of(&v[0]) else { return };
        let Some(p) = self.players.get(&id) else { return };
        let pos = [3, 4, 5].map(|i| v[i].as_f64().unwrap_or(0.0));
        let weapon = v[2].as_str().filter(|w| !w.is_empty()).unwrap_or("Fists");
        self.emit(
            "entity-killed",
            json!({
                "player": p.to_takaro(),
                "entity": v[1].as_str().unwrap_or("Gangster"),
                "weapon": weapon,
                "position": self.position(Some(pos)),
            }),
        );
    }

    /// Server log lines, at most LOG_LINES_PER_MINUTE (Takaro rate-limits them per server).
    pub fn log_line(&self, line: &str) {
        let line = line.trim();
        if line.is_empty() || !self.cfg.forward_log || noise(line) {
            return;
        }
        {
            let mut b = self.log_budget.lock().unwrap_or_else(|e| e.into_inner());
            if b.0.elapsed() >= Duration::from_secs(60) {
                if b.2 > 0 {
                    self.log.info(&format!("{} server log lines over the limit of {}/min were not sent", b.2, self.cfg.log_lines_per_minute));
                }
                *b = (Instant::now(), 0, 0);
            }
            if b.1 >= self.cfg.log_lines_per_minute {
                b.2 += 1;
                return;
            }
            b.1 += 1;
        }
        self.emit("log", json!({"msg": log_text(line)}));
    }

    /// Slow work: follows the server log, lifts bans that ran out, and marks everyone offline when the game is gone.
    fn housekeeping(self: Arc<Self>) {
        let mut tail = crate::logtail::LogTail::new(self.cfg.game_dir.join("logs").join("serverlog.txt"));
        let mut was_connected = false;
        let mut last_expiry = Instant::now();
        let mut last_map = Instant::now();
        loop {
            std::thread::sleep(Duration::from_secs(1));
            if self.cfg.forward_log {
                for line in tail.poll() {
                    self.log_line(&line);
                }
            }
            let connected = self.link.connected();
            if was_connected && !connected {
                self.log.warn("the game stopped answering; everyone is offline until it is back");
                for p in self.players.online() {
                    if self.players.leave(&p.steam_id) {
                        self.session_event("player-disconnected", &p.steam_id);
                    }
                }
            }
            was_connected = connected;
            if last_map.elapsed() >= Duration::from_secs(30) {
                last_map = Instant::now();
                self.map.flush();
            }
            if connected && last_expiry.elapsed() >= Duration::from_secs(10) {
                last_expiry = Instant::now();
                self.expire_bans();
                let synced = *self.bans_synced.lock().unwrap_or_else(|e| e.into_inner());
                if !synced || !self.unbans.lock().unwrap_or_else(|e| e.into_inner()).is_empty() {
                    self.sync_bans();
                }
            }
        }
    }

    /// Bans whose time is up leave bans.json and the game's list.
    fn expire_bans(&self) {
        let now = crate::time::now_ms();
        for (id, ban) in self.bans.expired(now) {
            if let Some(acc) = crate::players::account(&id) {
                match self.link.call("unban", json!([acc, ban.name.clone()])) {
                    Ok(_) => self.log.info(&format!("the ban of {id} ran out and was lifted")),
                    Err(e) => {
                        self.log.warn(&format!("could not lift the expired ban of {id}: {}", e.message));
                        self.queue_unban(&id, &ban.name);
                    }
                }
            }
            let _ = self.bans.remove(&id);
        }
    }

    // ------------------------------------------------------------------ to Takaro

    pub fn capabilities(&self) -> Value {
        let mut list: Vec<Value> = actions::ACTIONS
            .iter()
            .filter_map(|(_, c)| c.map(|c| if c == "players.progression" { json!({"name": c, "parameters": {"source": "server"}}) } else { json!({"name": c}) }))
            .collect();
        list.extend(actions::EVENTS.iter().map(|e| json!({"name": format!("events.{e}")})));
        list.extend(self.map.capability());
        list.push(self.profile.capability());
        Value::Array(list)
    }
}

/// The hash of the Takaro game server TakaroConfig.txt names (URL, identity and registration token) when it is not
/// the one in takaro-data/account, or when that is not known. Only the hash is kept there, written after the game has
/// dropped what it queued for the earlier one.
fn new_account(cfg: &Config, path: &std::path::Path, log: &Log) -> Option<String> {
    let key = format!("{}\n{}\n{}", cfg.ws_url.trim_end_matches('/'), cfg.identity_token, cfg.registration_token);
    let hash: String = ring::digest::digest(&ring::digest::SHA256, key.as_bytes()).as_ref().iter().map(|b| format!("{b:02x}")).collect();
    let before = std::fs::read_to_string(path).ok();
    if before.as_deref().map(str::trim) == Some(hash.as_str()) {
        return None;
    }
    if before.is_some() {
        log.info("TakaroConfig.txt names another Takaro game server than before: events the game queued for the earlier one are dropped");
    }
    Some(hash)
}

/// Lines the server writes all the time without anything happening: chunk loading, the "port unreachable" echo of the
/// external API while the relay was away, vehicle spawn retries.
/// A server log line as Takaro shows it: the game's colour codes and other control bytes out, tabs kept, 2000 chars at most.
fn log_text(line: &str) -> String {
    line.chars().filter(|c| *c == '\t' || !c.is_control()).take(2000).collect()
}

fn noise(line: &str) -> bool {
    const NOISE: &[&str] = &["Loading from disc:", "Rcv From Error 10054", "No valid vehicles to spawn", "Saving to disc:"];
    NOISE.iter().any(|n| line.contains(n))
}

impl Handler for App {
    fn capabilities(&self) -> Value {
        App::capabilities(self)
    }

    fn request(&self, client: Arc<Client>, reply: ReplyTo, action: String, args: Value) {
        if self.workers.fetch_add(1, SeqCst) >= MAX_WORKERS {
            self.workers.fetch_sub(1, SeqCst);
            client.reply(&reply, Err(Failure::new("internal", "too many requests at once")));
            return;
        }
        self.spawn(move |app| {
            let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| actions::run(app, &action, &args)))
                .unwrap_or_else(|_| Err(Failure::new("internal", "the connector failed on this request")));
            if let Err(e) = &result {
                app.log.warn(&format!("{action} failed ({}): {}", e.code, e.message));
            }
            client.reply(&reply, result);
            app.workers.fetch_sub(1, SeqCst);
            if let Some(work) = AFTER_REPLY.with(|a| a.borrow_mut().take()) {
                let until = Instant::now() + Duration::from_secs(2);
                while !client.drained() && Instant::now() < until {
                    std::thread::sleep(Duration::from_millis(25));
                }
                work(app);
            }
        });
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn another_game_server_is_noticed_and_a_restart_is_not() {
        let dir = std::env::temp_dir().join(format!("takaro-account-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let path = dir.join("account");
        let log = crate::log::Log::new(None, false);
        let mut cfg = crate::config::Config { registration_token: "A".into(), ..Default::default() };
        let seen = |cfg: &crate::config::Config| super::new_account(cfg, &path, &log).map(|h| crate::players::write_atomic(&path, &h)).is_some();
        assert!(seen(&cfg), "unknown before");
        assert!(!seen(&cfg), "same server after a restart");
        assert!(!std::fs::read_to_string(&path).unwrap().contains('A'), "only a hash is kept");
        cfg.registration_token = "B".into();
        assert!(seen(&cfg), "token changed");
        cfg.identity_token = "other".into();
        assert!(seen(&cfg), "identity changed");
        cfg.ws_url = "wss://elsewhere/".into();
        assert!(seen(&cfg), "URL changed");
        assert!(!seen(&cfg));
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn log_text_drops_colour_codes() {
        assert_eq!(super::log_text("> #1: \u{3}Kicked:\tbye"), "> #1: Kicked:\tbye");
    }
}
