//! Contract tests: a fake Takaro (a real WebSocket server) and a fake game drive the real connector.
use serde_json::{json, Value};
use std::net::{TcpListener, TcpStream};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use takaro::app::App;
use takaro::config::{Config, ServerCfg};
use tungstenite::{accept, Message, WebSocket};

const AL: &str = "76561190000000001";
const BO: &str = "76561190000000002";

struct Takaro {
    listener: TcpListener,
}

struct Session {
    ws: WebSocket<TcpStream>,
    identify: Value,
    next: u64,
    ack: bool,
    seen: Vec<Value>,
}

impl Takaro {
    fn new() -> Self {
        Takaro { listener: TcpListener::bind("127.0.0.1:0").unwrap() }
    }

    fn url(&self) -> String {
        format!("ws://{}/", self.listener.local_addr().unwrap())
    }

    /// Accepts one connection and answers its identify.
    fn session(&self, version: i64) -> Session {
        let mut s = self.login();
        s.confirm(version);
        s
    }

    /// Accepts one connection and reads its identify, but does not answer it yet.
    fn login(&self) -> Session {
        let (stream, _) = self.listener.accept().unwrap();
        stream.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut ws = accept(stream).unwrap();
        let identify: Value = serde_json::from_str(&ws.read().unwrap().into_text().unwrap()).unwrap();
        assert_eq!(identify["type"], "identify");
        Session { ws, identify: identify["payload"].clone(), next: 0, ack: true, seen: vec![] }
    }
}

impl Session {
    fn confirm(&mut self, version: i64) {
        self.send(json!({"type": "identifyResponse", "payload": {"gameServerId": "gs", "protocolVersion": version}}));
    }

    fn send(&mut self, v: Value) {
        self.ws.send(Message::Text(v.to_string())).unwrap();
    }

    fn read(&mut self) -> Value {
        loop {
            let v: Value = serde_json::from_str(&self.ws.read().expect("a frame in time").into_text().unwrap()).unwrap();
            if v["type"] == "gameEvent" && self.ack && !v["payload"]["seq"].is_null() {
                self.send(json!({"type": "eventAck", "payload": {"streamId": v["payload"]["streamId"], "upTo": v["payload"]["seq"]}}));
            }
            if v["type"] != "ping" {
                return v;
            }
        }
    }

    fn event(&mut self, kind: &str) -> Value {
        if let Some(i) = self.seen.iter().position(|v| v["payload"]["type"] == kind) {
            return self.seen.remove(i)["payload"].clone();
        }
        loop {
            let v = self.read();
            if v["type"] == "gameEvent" && v["payload"]["type"] == kind {
                return v["payload"].clone();
            }
            self.seen.push(v);
        }
    }

    fn ask(&mut self, action: &str, args: Value) -> Value {
        self.next += 1;
        let id = format!("r{}", self.next);
        self.send(json!({"type": "request", "requestId": id, "payload": {"action": action, "args": args}}));
        loop {
            let v = self.read();
            if v["requestId"] == id.as_str() {
                return v;
            }
            self.seen.push(v);
        }
    }

    fn ok(&mut self, action: &str, args: Value) -> Value {
        let v = self.ask(action, args);
        assert!(v["error"].is_null() && v["type"] == "response", "{action}: {v}");
        v["payload"].clone()
    }

    fn code(&mut self, action: &str, args: Value) -> String {
        self.ask(action, args)["error"]["code"].as_str().unwrap_or("no error").to_string()
    }
}

type Calls = Arc<Mutex<Vec<(String, Value)>>>;

/// A game with Al on the server, answering like the addon does.
fn game(url: &str, config: &str) -> (Arc<App>, Calls) {
    let cfg = Config::parse(&format!("TAKARO_WS_URL={url}\nREGISTRATION_TOKEN=reg\nSERVER_NAME=Test\n{config}"));
    let app = App::new(cfg, None, ServerCfg { command_password: Some("pw".into()), first_world: Some("Stratis".into()) });
    let calls: Calls = Arc::default();
    let (seen, weak) = (calls.clone(), Arc::downgrade(&app));
    app.link.set_push(Box::new(move |function, data| {
        let v: Value = serde_json::from_str(data).unwrap();
        let (id, args) = (v[0].as_str().unwrap().to_string(), v[1].clone());
        seen.lock().unwrap().push((function.to_string(), args.clone()));
        let body = match function {
            "inventory" => "ok|[[\"30Rnd\",3,\"x\"],[\"Mod_Thing\",1,\"Mod <t>Thing</t>\"]]".to_string(),
            "give" if args[2] == 5 => "ok|[2,3]".to_string(),
            "give" => "ok|[2,0]".to_string(),
            "status" => "ok|\"up | fine\"".to_string(),
            "teleport" if args[1] == 666.0 => "err|outside | the map".to_string(),
            _ => "ok|true".to_string(),
        };
        let app = weak.upgrade().unwrap();
        std::thread::spawn(move || app.from_game(&format!("res|{id}|{body}")));
        true
    }));
    assert_eq!(app.from_game("boot|\"2.20.1\""), "Stratis");
    app.from_game("items|[[\"30Rnd\",\"6.5 mm 30Rnd\",\"\"]]");
    app.from_game("entities|[[\"O_Soldier_F\",\"Rifleman\",\"CSAT\"]]");
    app.from_game("places|[[\"Agia Marina\",\"3000.0\",\"6000.0\",\"5.0\"]]");
    app.from_game("ready");
    app.from_game("mission|[\"m\",\"Stratis\",8192]");
    (app, calls)
}

fn tick(app: &App, players: &[(&str, &str, i64)]) {
    let rows: Vec<Value> = players.iter().map(|(id, name, state)| json!([id, name, 31, ["1500.25", "2500.50", "12.00"], state])).collect();
    app.from_game(&format!("tick|{}", Value::Array(rows)));
}

#[test]
fn identifies_with_the_catalogue_ready() {
    let t = Takaro::new();
    let (_app, _) = game(&t.url(), "");
    let mut s = t.session(1);
    assert_eq!(s.identify["identityToken"], "arma3-test");
    assert_eq!(s.identify["registrationToken"], "reg");
    assert_eq!(s.identify["game"], "arma3");
    assert_eq!(s.identify["protocolVersions"], json!([0, 1]));
    let names: Vec<_> = s.identify["capabilities"].as_array().unwrap().iter().map(|c| c["name"].as_str().unwrap().to_string()).collect();
    assert!(names.contains(&"players.list".into()) && names.contains(&"game.profile".into()) && names.contains(&"events.chat-message".into()));
    assert!(!names.contains(&"map".into()), "no map before it is drawn");
    assert_eq!(s.ok("listItems", json!("{}"))[0]["name"], "6.5 mm 30Rnd");
    assert_eq!(s.ok("listEntities", json!([]))[0]["name"], "Rifleman (CSAT)");
    assert_eq!(s.ok("listLocations", json!({}))[0]["position"]["y"], 6000.0);
    assert_eq!(s.ok("testReachability", Value::Null)["connectable"], true);
    assert!(s.ok("getGameIcon", json!({}))["data"].as_str().unwrap().len() > 1000);
}

/// Takaro checks the server once before it confirms the login.
#[test]
fn answers_requests_before_the_login_is_confirmed() {
    let t = Takaro::new();
    let (app, _) = game(&t.url(), "");
    let mut s = t.login();
    tick(&app, &[(AL, "Al", 10)]);
    assert_eq!(s.ok("testReachability", json!({}))["connectable"], true);
    std::thread::sleep(Duration::from_millis(200));
    s.send(json!({"type": "ping"}));
    let mut early = std::mem::take(&mut s.seen);
    while early.last().map_or(true, |v| v["type"] != "pong") {
        early.push(s.read());
    }
    assert!(!early.iter().any(|v| v["type"] == "gameEvent"), "events wait for the login: {early:?}");
    s.confirm(1);
    assert_eq!(s.event("player-connected")["seq"], 1);
}

#[test]
fn every_action_takes_every_args_shape() {
    let t = Takaro::new();
    let (app, calls) = game(&t.url(), "");
    let mut s = t.session(1);
    tick(&app, &[(AL, "Al", 10)]);
    s.event("player-connected");
    for args in [json!({"gameId": AL}), json!({"player": {"gameId": AL}}), json!({"player": {"id": "x", "player": {"gameId": AL}}}), json!(format!("{{\"gameId\":\"{AL}\",\"x\":null}}"))] {
        assert_eq!(s.ok("getPlayer", args.clone())["steamId"], AL);
        assert_eq!(s.ok("getPlayerLocation", args.clone()), json!({"x": 1500.25, "y": 2500.5, "z": 12.0}));
        let inv = s.ok("getPlayerInventory", args);
        assert_eq!(inv[0], json!({"code": "30Rnd", "name": "6.5 mm 30Rnd", "amount": 3}));
        assert_eq!(inv[1]["name"], "Mod Thing");
    }
    for empty in [json!([]), json!({}), json!("{}"), json!("[]"), json!(""), Value::Null] {
        let p = s.ok("getPlayers", empty);
        assert_eq!(p, json!([{"gameId": AL, "name": "Al", "steamId": AL, "platformId": format!("steam:{AL}"), "ping": 31}]));
    }
    s.ok("giveItem", json!({"player": {"gameId": AL}, "item": "30rnd", "amount": 2, "quality": null}));
    s.ok("teleportPlayer", json!({"player": {"gameId": AL}, "x": 1, "y": "2", "z": 3.5, "dimension": null}));
    s.ok("sendMessage", json!({"message": "a\nb", "opts": {"recipient": {"gameId": AL}, "senderNameOverride": "Bot"}}));
    s.ok("sendMessage", json!({"message": "hi", "opts": null}));
    s.ok("giveItem", json!({"player": {"gameId": AL}, "item": "30Rnd", "amount": 5}));
    // The player is told after the answer, so that a slow game cannot make Takaro give twice.
    let until = Instant::now() + Duration::from_secs(5);
    while calls.lock().unwrap().iter().filter(|(f, _)| f == "say").count() < 3 && Instant::now() < until {
        std::thread::sleep(Duration::from_millis(20));
    }
    let calls = calls.lock().unwrap();
    assert!(calls.contains(&("give".into(), json!([AL, "30Rnd", 2]))));
    assert!(calls.contains(&("teleport".into(), json!([AL, 1.0, 2.0, 3.5]))));
    assert!(calls.contains(&("say".into(), json!([AL, ["Bot: a", "Bot: b"]]))));
    assert!(calls.contains(&("say".into(), json!(["", ["Test: hi"]]))));
    let told: Vec<_> = calls.iter().filter(|(f, a)| f == "say" && a[1][0].as_str().unwrap().contains("On the ground")).collect();
    assert_eq!(told.len(), 1, "only a give that does not fit is announced");
    assert!(told[0].1[0] == AL && told[0].1[1][0].as_str().unwrap().contains("3x "));
}

#[test]
fn failures_are_errors_never_fake_success() {
    let t = Takaro::new();
    let (app, _) = game(&t.url(), "");
    let mut s = t.session(1);
    tick(&app, &[(AL, "Al", 10)]);
    s.event("player-connected");
    assert_eq!(s.code("fly", json!({})), "unsupported");
    assert_eq!(s.code("getPlayer", json!("not json")), "invalid_args");
    assert_eq!(s.code("giveItem", json!({"gameId": AL, "item": "nope"})), "not_found");
    assert_eq!(s.code("giveItem", json!({"gameId": AL, "item": "30Rnd", "amount": 0})), "invalid_args");
    assert_eq!(s.code("giveItem", json!({"gameId": BO, "item": "30Rnd"})), "not_found");
    assert_eq!(s.code("kickPlayer", json!({"gameId": BO})), "not_found");
    assert_eq!(s.code("shutdown", json!({})), "game_error");
    assert_eq!(s.code("banPlayer", json!({"gameId": AL, "expiresAt": "soon"})), "invalid_args");
    let v = s.ask("teleportPlayer", json!({"gameId": AL, "x": 666, "y": 0, "z": 0}));
    assert_eq!(v["error"], json!({"code": "game_error", "message": "outside | the map"}));
    app.from_game("end");
    assert_eq!(s.code("getPlayerInventory", json!({"gameId": AL})), "game_error");
    assert_eq!(s.ok("getPlayerLocation", json!({"gameId": AL}))["x"], 1500.25, "the last position stays known");
}

#[test]
fn console_runs_the_allowlist_only() {
    let t = Takaro::new();
    let (_app, calls) = game(&t.url(), "");
    let mut s = t.session(1);
    let mut run = |c: &str| s.ok("executeConsoleCommand", json!({"command": c}));
    assert_eq!(run("status")["rawResult"], "up | fine");
    assert_eq!(run("#lock")["success"], true);
    for refused in ["sqf 1+1", "shutdown", "#exec ban 1", ""] {
        assert_eq!(run(refused)["success"], false, "{refused}");
    }
    assert!(calls.lock().unwrap().contains(&("command".into(), json!(["pw", "#lock"]))));
    assert!(!calls.lock().unwrap().iter().any(|(f, _)| f == "sqf"));
}

#[test]
fn events_carry_what_takaro_requires() {
    let t = Takaro::new();
    let (app, _) = game(&t.url(), "");
    let mut s = t.session(1);
    tick(&app, &[(AL, "Al", 7)]);
    tick(&app, &[(AL, "Al", 10), (BO, "Bo", 10)]);
    tick(&app, &[(AL, "Al", 10), (BO, "Bo", 10)]);
    for id in [AL, BO] {
        let e = s.event("player-connected");
        assert_eq!(e["data"]["player"]["steamId"], id);
        assert_eq!(e["data"]["player"]["platformId"], format!("steam:{id}"));
    }
    app.from_game(&format!("chat|{}", json!([AL, 0, "@help \"x\""])));
    app.from_game(&format!("chat|{}", json!([AL, 3, "squad"])));
    app.from_game(&format!("chat|{}", json!([AL, 16, "system"])));
    app.from_game(&format!("chat|{}", json!(["nobody", 0, "x"])));
    let (a, b) = (s.event("chat-message")["data"].clone(), s.event("chat-message")["data"].clone());
    assert_eq!((&a["channel"], &a["msg"]), (&json!("global"), &json!("@help \"x\"")));
    assert_eq!((&b["channel"], &b["msg"]), (&json!("team"), &json!("squad")));
    app.from_game(&format!("kill|{}", json!([AL, "O_Soldier_F", "Rifleman", "MX 6.5 mm", ["1", "2", "3"]])));
    let k = s.event("entity-killed")["data"].clone();
    assert_eq!((&k["entity"], &k["weapon"], &k["player"]["name"]), (&json!("Rifleman (CSAT)"), &json!("MX 6.5 mm"), &json!("Al")));
    app.from_game(&format!("death|{}", json!([BO, ["1", "2", "3"], AL])));
    let d = s.event("player-death")["data"].clone();
    assert_eq!((&d["player"]["gameId"], &d["attacker"]["gameId"]), (&json!(BO), &json!(AL)));
    app.from_game(&format!("death|{}", json!([BO, ["1", "2", "3"], BO])));
    assert!(s.event("player-death")["data"]["attacker"].is_null(), "no attacker for a suicide");
    app.from_game(&format!("leave|{}", json!([BO])));
    app.from_game(&format!("leave|{}", json!([BO])));
    assert_eq!(s.event("player-disconnected")["data"]["player"]["gameId"], BO);
    app.from_game(&format!("death|{}", json!([BO, ["1", "2", "3"], ""])));
    app.log_line("pw is in this line");
    assert_eq!(s.event("log")["data"], json!({"msg": "<hidden> is in this line"}));
    assert!(!s.seen.iter().any(|v| v["payload"]["type"] == "player-death"), "the body of a player who left is not a death");
    assert_eq!(s.seen.iter().filter(|v| v["type"] == "gameEvent").count(), 0, "nothing arrived twice: {:?}", s.seen);
}

#[test]
fn bans_hold_without_takaro() {
    let t = Takaro::new();
    let (app, calls) = game(&t.url(), "");
    let mut s = t.session(1);
    tick(&app, &[(AL, "Al", 10)]);
    s.event("player-connected");
    s.ok("banPlayer", json!({"player": {"gameId": AL}, "reason": "be nice", "expiresAt": "2099-01-01T00:00:00.000Z"}));
    let kick = calls.lock().unwrap().iter().find(|(f, _)| f == "kick").cloned().unwrap();
    assert_eq!(kick.1, json!([AL, "Banned until 2099-01-01 00:00 UTC: be nice", "pw"]));
    s.ok("banPlayer", json!({"player": {"gameId": AL}, "reason": "be nice", "expiresAt": "3021-01-01T00:00:00.000Z"}));
    assert_eq!(calls.lock().unwrap().last().unwrap().1[1], "Banned: be nice");
    s.ok("banPlayer", json!({"player": {"gameId": AL}, "reason": "be nice", "expiresAt": "2099-01-01T00:00:00.000Z"}));
    let list = s.ok("listBans", json!([]));
    assert_eq!((&list[0]["player"]["name"], &list[0]["reason"], &list[0]["expiresAt"]), (&json!("Al"), &json!("be nice"), &json!("2099-01-01T00:00:00.000Z")));
    app.from_game(&format!("leave|{}", json!([AL])));
    s.event("player-disconnected");
    // The banned player comes back: removed again, even from the lobby, and never reported as connected.
    calls.lock().unwrap().clear();
    let until = Instant::now() + Duration::from_secs(8);
    while calls.lock().unwrap().is_empty() && Instant::now() < until {
        tick(&app, &[(AL, "Al", 5)]);
        std::thread::sleep(Duration::from_millis(100));
    }
    assert_eq!(calls.lock().unwrap()[0].0, "kick");
    assert_eq!(s.ok("getPlayers", json!([])), json!([]));
    s.ok("unbanPlayer", json!({"gameId": AL}));
    assert_eq!(s.ok("listBans", json!([])), json!([]));
    tick(&app, &[(AL, "Al", 10)]);
    s.event("player-connected");
}

#[test]
fn reconnects_and_resends_what_was_not_acknowledged() {
    let t = Takaro::new();
    let (app, _) = game(&t.url(), "");
    let mut s = t.session(1);
    s.ack = false;
    tick(&app, &[(AL, "Al", 10)]);
    let first = s.event("player-connected");
    drop(s);
    let mut s = t.session(1);
    let again = s.event("player-connected");
    assert_eq!((&first["seq"], &first["streamId"]), (&again["seq"], &again["streamId"]));
    app.from_game(&format!("chat|{}", json!([AL, 0, "after"])));
    assert_eq!(s.event("chat-message")["seq"], 2);
    s.send(json!({"type": "ping"}));
    while s.read()["type"] != "pong" {}
}

#[test]
fn speaks_protocol_v0_too() {
    let t = Takaro::new();
    let (app, _) = game(&t.url(), "");
    let mut s = t.session(0);
    tick(&app, &[(AL, "Al", 10)]);
    let e = s.event("player-connected");
    assert!(e["seq"].is_null());
    let v = s.ask("fly", json!({}));
    assert_eq!((&v["type"], v["payload"]["error"].is_string()), (&json!("error"), true));
}

#[test]
fn shutdown_answers_first() {
    let t = Takaro::new();
    let (_app, calls) = game(&t.url(), "ENABLE_DESTRUCTIVE_COMMANDS=true");
    let mut s = t.session(1);
    assert_eq!(s.ok("shutdown", json!({})), Value::Null);
    let until = Instant::now() + Duration::from_secs(5);
    while calls.lock().unwrap().is_empty() && Instant::now() < until {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert_eq!(calls.lock().unwrap()[0], ("command".to_string(), json!(["pw", "#shutdown"])));
}

/// capabilities.json is what the docs quote: it must name exactly what the code does.
#[test]
fn capabilities_json_matches_the_code() {
    let doc: Value = serde_json::from_str(include_str!("../../capabilities.json")).unwrap();
    let live = |section: &str| -> Vec<String> {
        let mut v: Vec<String> = doc[section].as_object().unwrap().iter().filter(|(_, e)| e["status"] == "live-supported").map(|(k, _)| k.clone()).collect();
        v.sort();
        v
    };
    let mut actions: Vec<String> = takaro::actions::ACTIONS.iter().map(|(a, _)| a.to_string()).collect();
    let mut events: Vec<String> = takaro::actions::EVENTS.iter().map(|e| e.to_string()).collect();
    actions.sort();
    events.sort();
    assert_eq!(live("actions"), actions);
    assert_eq!(live("events"), events);
}
