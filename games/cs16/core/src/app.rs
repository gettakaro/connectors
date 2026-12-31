//! Ties the parts together: what the Metamod plugin reports becomes state and Takaro events, what Takaro asks runs on
//! workers.
use crate::actions::{self, Failure};
use crate::bans::Bans;
use crate::catalog;
use crate::client::{Client, Handler, Options, ReplyTo};
use crate::config::Config;
use crate::deliveries::Deliveries;
use crate::game::Link;
use crate::log::Log;
use crate::map::Map;
use crate::places::{places, Place};
use crate::players::{steam64, Change, Player, Registry, Seen};
use crate::profile::{Profile, VERSION};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering::SeqCst};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::time::{Duration, Instant};

const MAX_WORKERS: usize = 16;
/// Players stay "online" this long without a sign of life from the game.
const MAP_GAP: Duration = Duration::from_secs(90);

const HUNDRED_YEARS_MS: i64 = 100 * 365 * 86_400_000;

pub struct App {
    pub cfg: Config,
    pub log: Arc<Log>,
    pub players: Registry,
    pub bans: Bans,
    pub link: Link,
    pub profile: Profile,
    pub deliveries: Deliveries,
    pub overview: Map,
    map: Mutex<(String, Vec<Place>)>,
    client: OnceLock<Arc<Client>>,
    me: OnceLock<Weak<App>>,
    workers: AtomicUsize,
    delivering: AtomicBool,
    kicks: Mutex<HashMap<String, Instant>>,
    last_seen_map: Mutex<Option<Instant>>,
    log_budget: Mutex<(Instant, u32, u32)>,
}

type AfterReply = Box<dyn FnOnce(&App) + Send>;
thread_local! {
    static AFTER_REPLY: std::cell::RefCell<Option<AfterReply>> = const { std::cell::RefCell::new(None) };
}

impl App {
    pub fn new(cfg: Config, data: Option<PathBuf>, game_dir: Option<PathBuf>) -> Arc<App> {
        let file = |name: &str| data.as_ref().map(|d| d.join(name));
        let log = Arc::new(Log::new(file("logs/takaro.log"), cfg.debug));
        let app = Arc::new(App {
            players: Registry::new(file("players.json"), &crate::players::account_key(&cfg.ws_url, &cfg.identity_token, &cfg.registration_token)),
            bans: Bans::new(file("bans.json")),
            deliveries: Deliveries::new(file("deliveries.json")),
            overview: Map::new(game_dir),
            link: Link::default(),
            profile: Profile::default(),
            map: Mutex::default(),
            client: OnceLock::new(),
            me: OnceLock::new(),
            workers: AtomicUsize::new(0),
            delivering: AtomicBool::new(false),
            kicks: Mutex::default(),
            last_seen_map: Mutex::new(None),
            log_budget: Mutex::new((Instant::now(), 0, 0)),
            cfg,
            log,
        });
        let _ = app.me.set(Arc::downgrade(&app));
        if let Some(file) = &app.bans.put_aside {
            app.tell_console(&format!("some saved bans cannot be read and are not enforced; they are copied to {}. Takaro cannot sync bans until you add them back to bans.json and delete the copy", file.display()));
        } else if let Err(e) = app.bans.list(crate::time::now_ms()) {
            app.tell_console(&e.0);
        }
        app
    }

    /// A line for the server owner, in the log and on the server console.
    pub fn tell_console(&self, msg: &str) {
        self.log.warn(msg);
        self.link.send("print", &[&format!("[Takaro] {msg}")]);
    }

    pub fn map_name(&self) -> String {
        self.map.lock().unwrap_or_else(|e| e.into_inner()).0.clone()
    }

    pub fn places(&self) -> Vec<Place> {
        self.map.lock().unwrap_or_else(|e| e.into_inner()).1.clone()
    }

    pub fn position(&self, pos: Option<[f64; 3]>) -> Value {
        let Some([x, y, z]) = pos else { return Value::Null };
        let r = |v: f64| (v * 100.0).round() / 100.0;
        json!({"x": r(x), "y": r(y), "z": r(z), "dimension": self.map_name()})
    }

    /// Where a player is or was last seen; that can be another map than the one running.
    pub fn position_of(&self, p: &Player) -> Value {
        let mut v = self.position(p.pos);
        if !v.is_null() && !p.map.is_empty() {
            v["dimension"] = json!(p.map);
        }
        v
    }

    fn emit(&self, kind: &str, data: Value) {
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

    // ------------------------------------------------------------------ from the game

    /// One message from the plugin, on the game thread, so it only moves data. `data` is JSON, except for a log line.
    pub fn from_game(&self, kind: &str, data: &str) {
        if kind == "log" {
            return self.log_line(data);
        }
        let v: Value = match serde_json::from_str(data) {
            Ok(v) => v,
            Err(e) => return self.log.warn(&format!("the plugin sent an unreadable '{kind}': {e}")),
        };
        let s = |i: usize| v[i].as_str().unwrap_or("");
        let pos = |i: usize| v[i].as_array().filter(|a| a.len() == 3).map(|a| [0, 1, 2].map(|n| a[n].as_f64().unwrap_or(0.0)));
        match kind {
            "boot" => self.profile.set_game_version(v.as_str().unwrap_or("")),
            "map" => self.map_started(s(0), &v[1]),
            "tick" => self.tick(&v),
            "leave" => {
                if let Some(id) = steam64(v.as_str().unwrap_or("")) {
                    self.left(&id);
                }
            }
            "chat" => self.chat(s(0), v[1] == true, s(2)),
            "death" => self.death(s(0), pos(1), s(2)),
            "kill" => self.kill(s(0), s(1), s(2), pos(3)),
            "warn" => self.tell_console(v.as_str().unwrap_or("")),
            _ => self.log.warn(&format!("the plugin sent an unknown '{kind}'")),
        }
    }

    /// The first map runs: Takaro reads the catalogue right after a new server registers, so connect only now.
    fn start(&self) {
        if self.client.get().is_some() {
            return;
        }
        let Some(app) = self.me.get().and_then(Weak::upgrade) else { return };
        self.log.info(&format!("Takaro connector {VERSION}, connecting to {}", self.cfg.ws_url));
        if self.cfg.registration_token.is_empty() {
            self.tell_console("REGISTRATION_TOKEN is empty; a server Takaro does not know yet will be refused");
        }
        let mut identify = json!({
            "identityToken": self.cfg.identity_token,
            "name": self.cfg.server_name,
            "game": "cs16",
            "connector": {"name": "takaro-cs16", "version": VERSION},
        });
        if !self.cfg.registration_token.is_empty() {
            identify["registrationToken"] = json!(self.cfg.registration_token);
        }
        let client = Client::new(Options::new(&self.cfg.ws_url, identify), self.log.clone());
        if self.client.set(client.clone()).is_ok() {
            // Before anything else, so a player who comes straight back is seen as leaving and then joining.
            for p in self.players.take_cut_off() {
                self.emit("player-disconnected", json!({"player": p.to_takaro()}));
            }
            self.players.save();
            if let Err(e) = client.start(app.clone()) {
                self.log.error(&format!("cannot start the connection thread: {e}"));
            }
            let _ = std::thread::Builder::new().name("takaro-house".into()).spawn(move || app.housekeeping());
        }
    }

    pub fn stop(&self) {
        // On disk they stay online until Takaro knows, so the next start can still report them.
        self.players.save_last();
        for p in self.players.online() {
            self.left(&p.steam_id);
        }
        let until = Instant::now() + Duration::from_millis(1500);
        while self.client.get().is_some_and(|c| c.identified() && !c.drained()) && Instant::now() < until {
            std::thread::sleep(Duration::from_millis(20));
        }
        if self.client.get().is_some_and(|c| c.identified() && c.drained()) {
            self.players.save_last();
        }
    }

    pub fn client(&self) -> Option<&Arc<Client>> {
        self.client.get()
    }

    fn map_started(&self, name: &str, entities: &Value) {
        let list = places(name, entities);
        self.log.info(&format!("map {name}, {} places", list.len()));
        *self.map.lock().unwrap_or_else(|e| e.into_inner()) = (name.to_string(), list);
        self.link.tick();
        self.overview.clear(name);
        self.start();
        let name = name.to_string();
        self.spawn(move |app| {
            if !app.overview.load(&name) {
                app.log.info(&format!("{name} has no overview picture, so Takaro shows no map"));
            }
            if let Some(c) = app.client.get() {
                c.send_capabilities(app.capabilities());
            }
        });
    }

    /// Everyone on the server, once a second: `[[auth, name, ping, [x,y,z] or null, ip], ...]`.
    fn tick(&self, v: &Value) {
        self.link.tick();
        *self.last_seen_map.lock().unwrap_or_else(|e| e.into_inner()) = Some(Instant::now());
        let mut seen = Vec::new();
        for u in v.as_array().into_iter().flatten() {
            let Some(id) = steam64(u[0].as_str().unwrap_or("")) else { continue };
            if self.refused(&id) {
                continue;
            }
            let pos = u[3].as_array().filter(|a| a.len() == 3).map(|a| [0, 1, 2].map(|i| a[i].as_f64().unwrap_or(0.0)));
            let text = |i: usize| u[i].as_str().unwrap_or("").to_string();
            seen.push(Seen { steam_id: id, name: text(1), ping: u[2].as_i64().unwrap_or(0), ip: text(4), pos });
        }
        for change in self.players.snapshot(&self.map_name(), seen) {
            match change {
                Change::Joined(id) => self.session_event("player-connected", &id),
                Change::Left(id) => self.session_event("player-disconnected", &id),
            }
        }
        if let Some(c) = self.client.get() {
            c.positions(|| {
                let all = self.players.online();
                let map = self.map_name();
                let here = all.iter().filter(|p| p.pos.is_some() && !p.loading && p.map == map);
                let rows: Vec<Value> = here.map(|p| json!({"gameId": p.steam_id, "position": self.position_of(p)})).collect();
                json!({"positions": rows})
            });
        }
        self.deliver_waiting();
    }

    /// Hands over what is waiting, one round at a time and away from the game thread.
    fn deliver_waiting(&self) {
        let owed: Vec<Player> = self.players.online().into_iter().filter(|p| !self.deliveries.of(&p.steam_id).is_empty()).collect();
        if owed.is_empty() || self.delivering.swap(true, SeqCst) {
            return;
        }
        self.spawn(move |app| {
            for p in owed {
                actions::deliver(app, &p.steam_id);
            }
            app.delivering.store(false, SeqCst);
        });
    }

    fn session_event(&self, kind: &str, id: &str) {
        let Some(p) = self.players.get(id) else { return };
        let mut data = json!({"player": p.to_takaro()});
        if p.pos.is_some() {
            data["position"] = self.position_of(&p);
        }
        self.emit(kind, data);
        self.spawn(|app| app.players.save());
    }

    fn left(&self, id: &str) {
        if self.players.leave(id) {
            self.session_event("player-disconnected", id);
        }
    }

    /// A banned player never counts as connected; they are removed again.
    fn refused(&self, id: &str) -> bool {
        if self.bans.active(id, crate::time::now_ms()).is_none() {
            return false;
        }
        let online = self.players.get(id).is_some_and(|p| p.online);
        {
            let mut kicks = self.kicks.lock().unwrap_or_else(|e| e.into_inner());
            if kicks.get(id).is_some_and(|t| t.elapsed() < Duration::from_secs(5)) {
                return !online;
            }
            kicks.insert(id.into(), Instant::now());
        }
        let id = id.to_string();
        self.spawn(move |app| {
            if let Err(e) = app.enforce_ban(&id) {
                app.log.warn(&format!("could not remove banned player {id}: {}", e.message));
            }
        });
        !online
    }

    /// What a banned player gets to read, or None when they are welcome.
    pub fn ban_text(&self, id: &str) -> Option<String> {
        let ban = self.bans.active(id, crate::time::now_ms())?;
        // Takaro sends a permanent ban as one that ends in the year 3021.
        let until = ban.expires.filter(|e| e - crate::time::now_ms() < HUNDRED_YEARS_MS);
        let until = until.map_or(String::new(), |e| format!(" until {} UTC", crate::time::iso(e)[..16].replace('T', " ")));
        let why = if ban.reason.is_empty() { String::new() } else { format!(": {}", ban.reason) };
        // The engine turns the text into a command on the side of the player.
        Some(actions::command_safe(&format!("Banned{until}{why}")))
    }

    pub fn enforce_ban(&self, id: &str) -> Result<Value, Failure> {
        let Some(text) = self.ban_text(id) else { return Ok(Value::Null) };
        self.kicks.lock().unwrap_or_else(|e| e.into_inner()).insert(id.into(), Instant::now());
        actions::remove_player(self, id, &text)
    }

    fn chat(&self, auth: &str, team: bool, text: &str) {
        let Some(p) = steam64(auth).and_then(|id| self.players.get(&id)).filter(|p| p.online) else { return };
        let text = text.trim();
        if text.is_empty() {
            return;
        }
        let mut data = json!({"player": p.to_takaro(), "channel": if team { "team" } else { "global" }, "msg": text});
        if p.pos.is_some() {
            data["position"] = self.position_of(&p);
        }
        self.emit("chat-message", data);
    }

    fn death(&self, auth: &str, pos: Option<[f64; 3]>, attacker: &str) {
        let Some(p) = steam64(auth).and_then(|id| self.players.get(&id)).filter(|p| p.online) else { return };
        let mut data = json!({"player": p.to_takaro(), "position": self.position(pos)});
        if let Some(k) = steam64(attacker).filter(|k| *k != p.steam_id).and_then(|k| self.players.get(&k)) {
            data["attacker"] = k.to_takaro();
        }
        self.emit("player-death", data);
    }

    fn kill(&self, auth: &str, code: &str, weapon: &str, pos: Option<[f64; 3]>) {
        let Some(p) = steam64(auth).and_then(|id| self.players.get(&id)).filter(|p| p.online) else { return };
        let entity = catalog::ENTITIES.iter().find(|(c, ..)| *c == code).map_or(code, |(_, name, _)| name);
        self.emit("entity-killed", json!({"player": p.to_takaro(), "entity": entity, "weapon": catalog::weapon_name(weapon), "position": self.position(pos)}));
    }

    /// Server log lines, at most LOG_LINES_PER_MINUTE (Takaro rate-limits them per server).
    pub fn log_line(&self, line: &str) {
        let line = line.trim();
        if line.is_empty() || !self.cfg.forward_log {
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
        let msg: String = line.chars().take(2000).collect();
        self.emit("log", json!({"msg": msg}));
    }

    /// Marks everyone offline when the game stays silent, for example because a map would not load.
    fn housekeeping(self: Arc<Self>) {
        loop {
            std::thread::sleep(Duration::from_secs(1));
            let gone = self.last_seen_map.lock().unwrap_or_else(|e| e.into_inner()).is_some_and(|t| t.elapsed() > MAP_GAP);
            if gone {
                for p in self.players.online() {
                    self.left(&p.steam_id);
                }
            }
        }
    }

    // ------------------------------------------------------------------ to Takaro

    pub fn capabilities(&self) -> Value {
        let mut list: Vec<Value> = actions::ACTIONS.iter().filter_map(|(_, c)| c.map(|c| json!({"name": c}))).collect();
        list.extend(actions::EVENTS.iter().map(|e| json!({"name": format!("events.{e}")})));
        list.push(json!({"name": "events.player-positions", "parameters": {"intervalSeconds": crate::client::POSITIONS_EVERY.as_secs()}}));
        list.extend(self.overview.capability());
        list.push(self.profile.capability());
        Value::Array(list)
    }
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
