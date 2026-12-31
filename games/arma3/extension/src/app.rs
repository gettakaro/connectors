//! Ties the parts together: what the addon reports becomes state and Takaro events, what Takaro asks runs on workers.
use crate::actions::{self, Failure};
use crate::bans::Bans;
use crate::catalog::{number, plain, Catalog};
use crate::client::{Client, Handler, Options, ReplyTo};
use crate::config::Config;
use crate::game::Link;
use crate::log::Log;
use crate::map::Map;
use crate::players::{is_steam_id, Change, Registry, Seen};
use crate::profile::{Profile, VERSION};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering::SeqCst};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::time::{Duration, Instant};

/// getUserInfo's client state "BRIEFING READ": the player is in the mission.
const IN_GAME: i64 = 10;
const MAX_WORKERS: usize = 16;
/// Players stay "online" this long after a mission ended, so a map change is not a wave of leaves and joins.
const MISSION_GAP: Duration = Duration::from_secs(90);

const HUNDRED_YEARS_MS: i64 = 100 * 365 * 86_400_000;

pub struct App {
    pub cfg: Config,
    pub log: Arc<Log>,
    pub players: Registry,
    pub bans: Bans,
    pub catalog: Catalog,
    pub link: Link,
    pub map: Map,
    pub profile: Profile,
    server_password: Option<String>,
    first_world: Option<String>,
    world: Mutex<Option<String>>,
    client: OnceLock<Arc<Client>>,
    me: OnceLock<Weak<App>>,
    workers: AtomicUsize,
    kicks: Mutex<HashMap<String, Instant>>,
    last_seen_mission: Mutex<Option<Instant>>,
    log_budget: Mutex<(Instant, u32, u32)>,
}

type AfterReply = Box<dyn FnOnce(&App) + Send>;
thread_local! {
    static AFTER_REPLY: std::cell::RefCell<Option<AfterReply>> = const { std::cell::RefCell::new(None) };
}

impl App {
    pub fn new(cfg: Config, data: Option<PathBuf>, server: crate::config::ServerCfg) -> Arc<App> {
        let file = |name: &str| data.as_ref().map(|d| d.join(name));
        let log = Arc::new(Log::new(file("logs/takaro.log"), cfg.debug));
        let app = Arc::new(App {
            players: Registry::new(file("players.json")),
            bans: Bans::new(file("bans.json")),
            map: Map::new(file("map"), log.clone()),
            catalog: Catalog::default(),
            link: Link::default(),
            profile: Profile::default(),
            server_password: server.command_password,
            first_world: server.first_world,
            world: Mutex::new(None),
            client: OnceLock::new(),
            me: OnceLock::new(),
            workers: AtomicUsize::new(0),
            kicks: Mutex::default(),
            last_seen_mission: Mutex::new(None),
            log_budget: Mutex::new((Instant::now(), 0, 0)),
            cfg,
            log,
        });
        let _ = app.me.set(Arc::downgrade(&app));
        if let Some(problem) = app.bans.problem() {
            app.log.warn(&problem);
        }
        app
    }

    pub fn command_password(&self) -> Option<String> {
        Some(self.cfg.server_command_password.clone()).filter(|p| !p.is_empty()).or_else(|| self.server_password.clone())
    }

    pub fn world(&self) -> Option<String> {
        self.world.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    pub fn position(&self, pos: Option<[f64; 3]>) -> Value {
        let Some([x, y, z]) = pos else { return Value::Null };
        let r = |v: f64| (v * 100.0).round() / 100.0;
        let mut o = json!({"x": r(x), "y": r(y), "z": r(z)});
        if let Some(d) = self.map.dimension() {
            o["dimension"] = json!(d);
        }
        o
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

    /// One message from the addon: `<command>|<payload>`. Runs on the game thread, so it only moves data.
    pub fn from_game(&self, input: &str) -> String {
        let (command, payload) = input.split_once('|').unwrap_or((input, ""));
        if command == "res" {
            self.answer(payload);
            return String::new();
        }
        if command == "map" {
            return self.map.from_game(payload);
        }
        let v: Value = match payload {
            "" => Value::Null,
            p => match serde_json::from_str(p) {
                Ok(v) => v,
                Err(e) => {
                    self.log.warn(&format!("the addon sent an unreadable '{command}': {e}"));
                    return String::new();
                }
            },
        };
        let s = |i: usize| v[i].as_str().unwrap_or("");
        match command {
            "boot" => {
                self.profile.set_game_version(v.as_str().unwrap_or(""));
                self.catalog.clear();
                return self.first_world.clone().unwrap_or_default();
            }
            // A secret per client, so a client can only report its own player's chat. Empty: do not relay.
            "token" if self.cfg.relay_all_chat => return crate::client::random_bytes::<12>().iter().map(|b| format!("{b:02x}")).collect(),
            "token" => {}
            "items" => self.catalog.add_items(&v),
            "entities" => self.catalog.add_entities(&v),
            "places" => self.catalog.set_places(&v),
            "ready" => self.start(),
            "mission" => self.mission(s(0), s(1), number(&v[2])),
            "tick" => self.tick(&v),
            "join" => self.joined(s(0), s(1)),
            "leave" => self.left(s(0)),
            "chat" => self.chat(s(0), v[1].as_i64().unwrap_or(-1), s(2)),
            "death" => self.death(s(0), &v[1], s(2)),
            "kill" => self.kill(s(0), s(1), s(2), s(3), &v[4]),
            "end" => self.link.mission_ended(),
            "warn" => self.log.warn(&format!("addon: {}", v.as_str().unwrap_or(""))),
            _ => self.log.warn(&format!("the addon sent an unknown '{command}'")),
        }
        String::new()
    }

    /// `<id>|ok|<json>` or `<id>|err|<text>`
    fn answer(&self, payload: &str) {
        let mut parts = payload.splitn(3, '|');
        let (Some(id), Some(status), Some(body)) = (parts.next().and_then(|i| i.parse().ok()), parts.next(), parts.next()) else { return };
        let result = match status {
            "ok" => serde_json::from_str(body).map_err(|e| format!("unreadable answer from the addon: {e}")),
            _ => Err(body.to_string()),
        };
        self.link.answer(id, result);
    }

    /// The catalogue is complete: Takaro reads it right after a new server registers, so connect only now.
    fn start(&self) {
        if self.client.get().is_some() {
            return;
        }
        let Some(app) = self.me.get().and_then(Weak::upgrade) else { return };
        let (items, entities, places) = self.catalog.counts();
        self.log.info(&format!("Takaro connector {VERSION}: {items} items, {entities} entities, {places} places"));
        if self.cfg.registration_token.is_empty() {
            self.log.warn("REGISTRATION_TOKEN is empty; a server Takaro does not know yet will be refused");
        }
        if self.command_password().is_none() {
            self.log.warn("no serverCommandPassword in server.cfg: kick, ban, shutdown and server commands will not work");
        }
        let mut identify = json!({
            "identityToken": self.cfg.identity_token,
            "name": self.cfg.server_name,
            "game": "arma3",
            "connector": {"name": "takaro-arma3", "version": VERSION},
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

    pub fn client(&self) -> Option<&Arc<Client>> {
        self.client.get()
    }

    fn mission(&self, name: &str, world: &str, size: f64) {
        self.log.info(&format!("mission '{name}' on {world} ({size} m)"));
        *self.world.lock().unwrap_or_else(|e| e.into_inner()) = Some(world.to_string());
        self.link.tick();
        if self.cfg.map {
            self.map.select(world, size);
        }
        self.capabilities_changed();
    }

    pub fn capabilities_changed(&self) {
        if let Some(c) = self.client.get() {
            c.send_capabilities(self.capabilities());
        }
    }

    fn tick(&self, v: &Value) {
        self.link.tick();
        *self.last_seen_mission.lock().unwrap_or_else(|e| e.into_inner()) = Some(Instant::now());
        let mut seen = Vec::new();
        for u in v.as_array().into_iter().flatten() {
            let id = u[0].as_str().unwrap_or("");
            if !is_steam_id(id) || self.refused(id) {
                continue;
            }
            if u[4].as_i64() != Some(IN_GAME) {
                continue; // in the lobby or loading: messages would not reach them yet
            }
            let pos = u[3].as_array().filter(|a| a.len() == 3).map(|a| [0, 1, 2].map(|i| number(&a[i])));
            seen.push(Seen { steam_id: id.into(), name: u[1].as_str().unwrap_or("").into(), ping: number(&u[2]) as i64, pos });
        }
        for change in self.players.snapshot(seen) {
            match change {
                Change::Joined(id) => self.session_event("player-connected", &id),
                Change::Left(id) => self.session_event("player-disconnected", &id),
            }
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

    fn joined(&self, id: &str, name: &str) {
        if is_steam_id(id) && !self.refused(id) && self.players.join(id, name) {
            self.session_event("player-connected", id);
        }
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

    pub fn enforce_ban(&self, id: &str) -> Result<Value, Failure> {
        let Some(ban) = self.bans.active(id, crate::time::now_ms()) else { return Ok(Value::Null) };
        self.kicks.lock().unwrap_or_else(|e| e.into_inner()).insert(id.into(), Instant::now());
        // Takaro sends a permanent ban as one that ends in the year 3021.
        let until = ban.expires.filter(|e| e - crate::time::now_ms() < HUNDRED_YEARS_MS);
        let until = until.map_or(String::new(), |e| format!(" until {} UTC", crate::time::iso(e)[..16].replace('T', " ")));
        let why = if ban.reason.is_empty() { String::new() } else { format!(": {}", ban.reason) };
        actions::remove_player(self, id, &format!("Banned{until}{why}"))
    }

    /// Arma's channel numbers: 0 global, 1 side, 2 command, 3 group, 4 vehicle, 5 direct, 6-15 custom.
    fn chat(&self, id: &str, channel: i64, text: &str) {
        let Some(p) = self.players.get(id).filter(|p| p.online) else { return };
        if text.trim().is_empty() {
            return;
        }
        let channel = match channel {
            1..=4 => "team",
            0 | 5..=15 => "global", // Takaro has no channel for nearby players
            _ => return,
        };
        let mut data = json!({"player": p.to_takaro(), "channel": channel, "msg": text});
        if p.pos.is_some() {
            data["position"] = self.position(p.pos);
        }
        self.emit("chat-message", data);
    }

    fn death(&self, id: &str, pos: &Value, attacker: &str) {
        // The engine kills the body a leaving player leaves behind, right after the leave.
        let Some(p) = self.players.get(id).filter(|p| p.online) else { return };
        let mut data = json!({"player": p.to_takaro(), "position": self.position(Some([0, 1, 2].map(|i| number(&pos[i]))))});
        if attacker != id {
            if let Some(k) = self.players.get(attacker) {
                data["attacker"] = k.to_takaro();
            }
        }
        self.emit("player-death", data);
    }

    fn kill(&self, id: &str, class: &str, name: &str, weapon: &str, pos: &Value) {
        let Some(p) = self.players.get(id) else { return };
        let entity = self.catalog.entity_name(class).unwrap_or_else(|| plain(name));
        let weapon = plain(weapon);
        self.emit(
            "entity-killed",
            json!({
                "player": p.to_takaro(),
                "entity": if entity.is_empty() { class.to_string() } else { entity },
                "weapon": if weapon.is_empty() { "unknown".to_string() } else { weapon },
                "position": self.position(Some([0, 1, 2].map(|i| number(&pos[i])))),
            }),
        );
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
        let mut msg: String = line.chars().take(2000).collect();
        if let Some(pw) = self.command_password() {
            msg = msg.replace(&pw, "<hidden>");
        }
        self.emit("log", json!({"msg": msg}));
    }

    /// Slow work: follows the server log, and marks everyone offline when no mission came back.
    fn housekeeping(self: Arc<Self>) {
        let mut tail = crate::logtail::LogTail::default();
        loop {
            std::thread::sleep(Duration::from_secs(1));
            if self.cfg.forward_log {
                for line in tail.poll() {
                    self.log_line(&line);
                }
            }
            if self.map.finish_if_surveyed() {
                self.capabilities_changed();
            }
            let gone = self.last_seen_mission.lock().unwrap_or_else(|e| e.into_inner()).is_some_and(|t| t.elapsed() > MISSION_GAP);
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
        list.extend(self.map.capability());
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
                let text = format!("{action} failed ({}): {}", e.code, e.message);
                if action == "getMapTile" { app.log.debug(&text) } else { app.log.warn(&text) }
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
