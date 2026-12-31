//! Contract tests: a fake Takaro (a real WebSocket server) and a fake game drive the real connector.
use serde_json::{json, Value};
use std::net::{TcpListener, TcpStream};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use takaro::app::App;
use takaro::config::Config;
use tungstenite::{accept, Message, WebSocket};

const AL: &str = "76561197960265929";
const BO: &str = "76561197960266130";
const AL_AUTH: &str = "STEAM_0:1:100";
const BO_AUTH: &str = "STEAM_1:0:201";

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
        let (stream, _) = self.listener.accept().unwrap();
        stream.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut ws = accept(stream).unwrap();
        let identify: Value = serde_json::from_str(&ws.read().unwrap().into_text().unwrap()).unwrap();
        assert_eq!(identify["type"], "identify");
        let mut s = Session { ws, identify: identify["payload"].clone(), next: 0, ack: true, seen: vec![] };
        s.send(json!({"type": "identifyResponse", "payload": {"gameServerId": "gs", "protocolVersion": version}}));
        s
    }
}

impl Session {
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

type Calls = Arc<Mutex<Vec<Vec<String>>>>;

/// A running map with the answers the plugin gives. `give` answers what the test put in `gives`, else all of it.
struct Game {
    app: Arc<App>,
    calls: Calls,
    gives: Arc<Mutex<Vec<&'static str>>>,
}

impl Game {
    fn called(&self, function: &str) -> Vec<Vec<String>> {
        self.calls.lock().unwrap().iter().filter(|c| c[0] == function).map(|c| c[1..].to_vec()).collect()
    }

    /// Waits until the plugin was asked for `function` at least `n` times.
    fn wait(&self, function: &str, n: usize) -> Vec<Vec<String>> {
        let until = Instant::now() + Duration::from_secs(5);
        while self.called(function).len() < n && Instant::now() < until {
            std::thread::sleep(Duration::from_millis(10));
        }
        self.called(function)
    }

    fn tick(&self, players: &[(&str, &str)]) {
        let rows: Vec<Value> = players.iter().map(|(auth, name)| json!([auth, name, 31, [1500.25, -2500.5, 36.03], "10.0.0.9"])).collect();
        self.app.from_game("tick", &Value::Array(rows).to_string());
    }

    fn identified(&self) {
        let until = Instant::now() + Duration::from_secs(5);
        while !self.app.client().unwrap().identified() && Instant::now() < until {
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    fn report(&self, kind: &str, v: Value) {
        self.app.from_game(kind, &v.to_string());
    }
}

fn game(url: &str, config: &str) -> Game {
    let cfg = Config::parse(&format!("TAKARO_WS_URL={url}\nREGISTRATION_TOKEN=reg\nSERVER_NAME=Test\n{config}"));
    let app = App::new(cfg, None, None);
    let (calls, gives): (Calls, Arc<Mutex<Vec<&'static str>>>) = Default::default();
    let (seen, plan, weak) = (calls.clone(), gives.clone(), Arc::downgrade(&app));
    std::thread::spawn(move || {
        while let Some(app) = weak.upgrade() {
            while let Some((id, line)) = app.link.next() {
                let call: Vec<String> = line.split('\n').map(String::from).collect();
                let answer = match call[0].as_str() {
                    "inventory" => Ok(json!({"weapons": 1 << 28 | 1 << 29, "ammo": [0, 0, 90], "armor": 100, "helmet": false, "defuser": true, "money": 800})),
                    "give" => Ok(plan.lock().unwrap().pop().map_or_else(|| json!([call[4].parse::<i64>().unwrap(), ""]), |t| serde_json::from_str(t).unwrap())),
                    "command" if call[1].starts_with("changelevel") => Ok(json!("changelevel failed: 'nope' not found on server.\n")),
                    "command" => Ok(json!("up | fine\n")),
                    "teleport" if call[2] == "666" => Err("there is no room".to_string()),
                    "teleport" => Ok(json!([1.0, 2.0, 3.5])),
                    _ => Ok(json!(true)),
                };
                seen.lock().unwrap().push(call);
                app.link.answer(id, answer);
            }
            drop(app);
            std::thread::sleep(Duration::from_millis(5));
        }
    });
    let g = Game { app, calls, gives };
    g.report("boot", json!("1.1.2.7"));
    g.report("map", json!(["de_dust2", [["info_player_start", 10, 20, 30], ["info_player_deathmatch", 40, 50, 60]]]));
    g
}

#[test]
fn identifies_with_the_catalogue_ready() {
    let t = Takaro::new();
    let _g = game(&t.url(), "");
    let mut s = t.session(1);
    assert_eq!(s.identify["identityToken"], "cs16-test");
    assert_eq!(s.identify["registrationToken"], "reg");
    assert_eq!(s.identify["game"], "cs16");
    assert_eq!(s.identify["protocolVersions"], json!([0, 1]));
    let caps = s.identify["capabilities"].as_array().unwrap().clone();
    let has = |name: &str| caps.iter().any(|c| c["name"] == name);
    assert!(has("players.list") && has("game.profile") && has("events.chat-message"));
    assert_eq!(caps.iter().find(|c| c["name"] == "events.player-positions").unwrap()["parameters"], json!({"intervalSeconds": 3}));
    assert!(s.ok("listItems", json!("{}")).as_array().unwrap().iter().any(|i| i["code"] == "ak47" && i["name"] == "AK-47"));
    assert_eq!(s.ok("listEntities", json!([]))[0]["name"], "Terrorist Bot");
    let place = s.ok("listLocations", json!({}))[0].clone();
    assert_eq!((&place["code"], &place["position"]), (&json!("de_dust2:t_spawn"), &json!({"x": 40.0, "y": 50.0, "z": 60.0, "dimension": "de_dust2"})));
    assert_eq!(s.ok("testReachability", Value::Null)["connectable"], true);
    assert!(s.ok("getGameIcon", json!({}))["data"].as_str().unwrap().len() > 1000);
}

#[test]
fn every_action_takes_every_args_shape() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    for args in [json!({"gameId": AL}), json!({"player": {"gameId": AL}}), json!({"player": {"id": "x", "player": {"gameId": AL}}}), json!(format!("{{\"gameId\":\"{AL}\",\"x\":null}}"))] {
        assert_eq!(s.ok("getPlayer", args.clone())["steamId"], AL);
        assert_eq!(s.ok("getPlayerLocation", args.clone()), json!({"x": 1500.25, "y": -2500.5, "z": 36.03, "dimension": "de_dust2"}));
        let inv = s.ok("getPlayerInventory", args);
        assert_eq!(inv[0], json!({"code": "ak47", "name": "AK-47", "amount": 1}));
    }
    for empty in [json!([]), json!({}), json!("{}"), json!("[]"), json!(""), Value::Null] {
        let p = s.ok("getPlayers", empty);
        assert_eq!(p, json!([{"gameId": AL, "name": "Al", "steamId": AL, "platformId": format!("steam:{AL}"), "ping": 31, "ip": "10.0.0.9"}]));
    }
    s.ok("giveItem", json!({"player": {"gameId": AL}, "item": "AMMO_9mm", "amount": 2, "quality": null}));
    s.ok("teleportPlayer", json!({"player": {"gameId": AL}, "x": 1, "y": "2", "z": 3.5, "dimension": null}));
    assert_eq!(s.ok("getPlayerLocation", json!({"gameId": AL}))["z"], 3.5);
    s.ok("sendMessage", json!({"message": "a\nb", "opts": {"recipient": {"gameId": AL}, "senderNameOverride": "Bot"}}));
    s.ok("sendMessage", json!({"message": "hi", "opts": null}));
    s.ok("executeConsoleCommand", json!({"command": "say one\u{1}two"}));
    assert_eq!(g.called("give"), [["1:100", "ammo", "ammo_9mm", "2", "10", "120", "30"]]);
    assert_eq!(g.called("teleport"), [["1:100", "1", "2", "3.5"]]);
    assert_eq!(g.called("say"), [vec!["1:100", "\u{4}Bot\u{1}: a", "\u{4}Bot\u{1}: b"], vec!["", "\u{4}Test\u{1}: hi"], vec!["", "\u{4}Test\u{1}: one two"]]);
}

#[test]
fn what_a_player_cannot_take_now_comes_later() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    *g.gives.lock().unwrap() = vec!["[1, \"full\"]", "[0, \"dead\"]"]; // the last one is answered first
    s.ok("giveItem", json!({"gameId": AL, "item": "hegrenade", "amount": 2}));
    let told = g.wait("say", 1);
    assert!(told[0][0] == "1:100" && told[0][1].ends_with("2x HE Grenade is waiting. You get it when you are alive again."), "{told:?}");
    g.tick(&[(AL_AUTH, "Al")]);
    assert!(g.wait("say", 2)[1][1].ends_with("You got 1x HE Grenade."));
    // One more joins the queue instead of overtaking it.
    s.ok("giveItem", json!({"gameId": AL, "item": "hegrenade"}));
    assert_eq!(g.app.deliveries.amount(AL, "hegrenade"), 2);
    let until = Instant::now() + Duration::from_secs(5);
    while g.app.deliveries.amount(AL, "hegrenade") > 0 && Instant::now() < until {
        g.tick(&[(AL_AUTH, "Al")]);
        std::thread::sleep(Duration::from_millis(20));
    }
    let amounts: Vec<String> = g.called("give").iter().map(|c| c[3].clone()).collect();
    assert_eq!(amounts, ["2", "2", "2"], "nothing is given twice");
}

#[test]
fn failures_are_errors_never_fake_success() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    assert_eq!(s.code("fly", json!({})), "unsupported");
    assert_eq!(s.code("getPlayer", json!("not json")), "invalid_args");
    assert_eq!(s.code("giveItem", json!({"gameId": AL, "item": "nope"})), "not_found");
    assert_eq!(s.code("giveItem", json!({"gameId": AL, "item": "ak47", "amount": 0})), "invalid_args");
    assert_eq!(s.code("giveItem", json!({"gameId": AL, "item": "ak47", "amount": 21})), "invalid_args");
    assert_eq!(s.code("giveItem", json!({"gameId": BO, "item": "ak47"})), "not_found");
    assert_eq!(s.code("sendMessage", json!({"message": "x", "opts": {"recipient": {"gameId": BO}}})), "not_found");
    assert_eq!(s.code("kickPlayer", json!({"gameId": BO})), "not_found");
    assert_eq!(s.code("shutdown", json!({})), "game_error");
    for bad in [json!("soon"), json!(""), json!({}), json!([]), json!(1798761600000_i64), json!(true)] {
        assert_eq!(s.code("banPlayer", json!({"gameId": AL, "expiresAt": bad})), "invalid_args", "{bad}");
    }
    assert_eq!(s.ok("listBans", json!([])), json!([]), "no bad date became a ban");
    assert_eq!(s.code("teleportPlayer", json!({"gameId": AL, "x": 0, "y": 0, "z": 0, "dimension": "de_nuke"})), "invalid_args");
    assert_eq!(s.code("teleportPlayer", json!({"gameId": AL, "x": 1e100, "y": 0, "z": 0})), "invalid_args");
    let v = s.ask("teleportPlayer", json!({"gameId": AL, "x": 666, "y": 0, "z": 0}));
    assert_eq!(v["error"], json!({"code": "game_error", "message": "there is no room"}));
}

#[test]
fn console_runs_the_allowlist_only() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    let mut run = |c: &str| s.ok("executeConsoleCommand", json!({"command": c}));
    assert_eq!(run("status"), json!({"success": true, "rawResult": "up | fine", "errorMessage": null}));
    assert_eq!(run("MP_timelimit  30")["success"], true);
    for refused in ["rcon_password x", "quit", "exec server.cfg", "status; quit", "status\nquit", ""] {
        assert_eq!(run(refused)["success"], false, "{refused}");
    }
    assert_eq!(run("changelevel nope"), json!({"success": false, "rawResult": "", "errorMessage": "changelevel failed: 'nope' not found on server."}));
    assert_eq!(g.called("command"), [["status"], ["mp_timelimit 30"], ["changelevel nope"]]);
}

#[test]
fn events_carry_what_takaro_requires() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al"), (BO_AUTH, "Bo"), ("STEAM_ID_LAN", "Lan"), ("HLTV", "Tv")]);
    g.tick(&[(AL_AUTH, "Al"), (BO_AUTH, "Bo")]);
    for id in [AL, BO] {
        let e = s.event("player-connected");
        assert_eq!(e["data"]["player"]["steamId"], id);
        assert_eq!(e["data"]["player"]["platformId"], format!("steam:{id}"));
    }
    g.report("chat", json!([AL_AUTH, false, "@help \"x\""]));
    g.report("chat", json!([AL_AUTH, true, "squad"]));
    g.report("chat", json!(["STEAM_ID_LAN", false, "x"]));
    let (a, b) = (s.event("chat-message")["data"].clone(), s.event("chat-message")["data"].clone());
    assert_eq!((&a["channel"], &a["msg"]), (&json!("global"), &json!("@help \"x\"")));
    assert_eq!((&b["channel"], &b["msg"]), (&json!("team"), &json!("squad")));
    g.report("kill", json!([AL_AUTH, "bot_ct", "awp", [1, 2, 3]]));
    let k = s.event("entity-killed")["data"].clone();
    assert_eq!((&k["entity"], &k["weapon"], &k["player"]["name"]), (&json!("Counter-Terrorist Bot"), &json!("AI Arctic Warfare/Magnum"), &json!("Al")));
    g.report("death", json!([BO_AUTH, [1, 2, 3], AL_AUTH]));
    let d = s.event("player-death")["data"].clone();
    assert_eq!((&d["player"]["gameId"], &d["attacker"]["gameId"], &d["position"]["x"]), (&json!(BO), &json!(AL), &json!(1.0)));
    for nobody in [BO_AUTH, "", "BOT"] {
        g.report("death", json!([BO_AUTH, [1, 2, 3], nobody]));
        assert!(s.event("player-death")["data"]["attacker"].is_null(), "no attacker for {nobody:?}");
    }
    g.report("leave", json!(BO_AUTH));
    g.report("leave", json!(BO_AUTH));
    assert_eq!(s.event("player-disconnected")["data"]["player"]["gameId"], BO);
    g.app.from_game("log", "World triggered \"Round_Start\"\n");
    assert_eq!(s.event("log")["data"], json!({"msg": "World triggered \"Round_Start\""}));
    s.seen.retain(|v| v["payload"]["type"] != "player-positions");
    assert_eq!(s.seen.iter().filter(|v| v["type"] == "gameEvent").count(), 0, "nothing arrived twice: {:?}", s.seen);
}

#[test]
fn live_positions_wait_for_the_last_acknowledgement() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    s.ack = false;
    g.identified();
    g.tick(&[(AL_AUTH, "Al")]);
    let first = s.event("player-positions");
    assert_eq!(first["data"], json!({"positions": [{"gameId": AL, "position": {"x": 1500.25, "y": -2500.5, "z": 36.03, "dimension": "de_dust2"}}]}));
    let joined = s.event("player-connected");
    assert_ne!(first["streamId"], joined["streamId"]);
    std::thread::sleep(Duration::from_millis(3100));
    g.tick(&[(AL_AUTH, "Al")]);
    s.ok("getPlayers", json!({}));
    assert!(!s.seen.iter().any(|v| v["payload"]["type"] == "player-positions"), "one at a time");
    s.send(json!({"type": "eventAck", "payload": {"streamId": first["streamId"], "upTo": 1}}));
    s.ok("getPlayers", json!({}));
    g.tick(&[(AL_AUTH, "Al")]);
    s.ok("getPlayers", json!({}));
    assert!(!s.seen.iter().any(|v| v["payload"]["type"] == "player-positions"), "3 s after the answer, not after sending");
    std::thread::sleep(Duration::from_millis(3100));
    g.tick(&[(AL_AUTH, "Al")]);
    assert_eq!(s.event("player-positions")["seq"], 2);
}

#[test]
fn a_position_keeps_the_map_it_was_on() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    g.report("map", json!(["de_nuke", []]));
    g.report("tick", json!([[AL_AUTH, "Al", 0, null, ""]])); // still loading the new map
    assert_eq!(s.ok("getPlayerLocation", json!({"gameId": AL}))["dimension"], "de_dust2");
    g.tick(&[(AL_AUTH, "Al")]);
    assert_eq!(s.ok("getPlayerLocation", json!({"gameId": AL}))["dimension"], "de_nuke");
}

#[test]
fn a_map_reload_sends_no_old_positions_and_no_leave() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.identified();
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    s.event("player-positions");
    std::thread::sleep(Duration::from_millis(5100));
    s.seen.clear();
    g.report("map", json!(["de_dust2", []]));
    g.report("tick", json!([[AL_AUTH, "Al", 0, null, ""]]));
    assert_eq!(s.ok("getPlayers", json!([]))[0]["gameId"], AL);
    let events: Vec<&Value> = s.seen.iter().filter(|v| v["type"] == "gameEvent").collect();
    assert!(events.iter().all(|v| v["payload"]["type"] == "player-positions" && v["payload"]["data"]["positions"] == json!([])), "{events:?}");
}

#[test]
fn a_message_too_long_for_the_chat_is_refused() {
    let t = Takaro::new();
    let _g = game(&t.url(), "");
    let mut s = t.session(1);
    let long = vec!["line"; 80].join("\n");
    assert!(s.ask("sendMessage", json!({"message": long}))["error"].is_object());
}

#[test]
fn goodbyes_takaro_never_got_are_kept_for_the_next_start() {
    let dir = std::env::temp_dir().join(format!("takaro-stop-{}", std::process::id()));
    let cfg = Config::parse("TAKARO_WS_URL=ws://127.0.0.1:1\nREGISTRATION_TOKEN=reg\nSERVER_NAME=Test");
    let app = App::new(cfg, Some(dir.clone()), None);
    app.from_game("map", &json!(["de_dust2", []]).to_string());
    app.from_game("tick", &json!([[AL_AUTH, "Al", 9, [1, 2, 3], ""]]).to_string());
    app.stop();
    std::thread::sleep(Duration::from_millis(300));
    let saved: Value = serde_json::from_str(&std::fs::read_to_string(dir.join("players.json")).unwrap()).unwrap();
    let _ = std::fs::remove_dir_all(&dir);
    assert_eq!((&saved[0]["steamId"], &saved[0]["online"]), (&json!(AL), &json!(true)));
}

#[test]
fn bans_hold_without_takaro() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    let ban = |until: &str| json!({"player": {"gameId": AL}, "reason": "be \"nice\"; quit", "expiresAt": until});
    s.ok("banPlayer", ban("3021-01-01T00:00:00.000Z"));
    s.ok("banPlayer", ban("2099-01-01T00:00:00.000Z"));
    assert_eq!(g.called("kick"), [["1:100", "Banned: be 'nice', quit"], ["1:100", "Banned until 2099-01-01 00:00 UTC: be 'nice', quit"]]);
    let list = s.ok("listBans", json!([]));
    assert_eq!((&list[0]["player"]["name"], &list[0]["reason"], &list[0]["expiresAt"]), (&json!("Al"), &json!("be \"nice\"; quit"), &json!("2099-01-01T00:00:00.000Z")));
    g.report("leave", json!(AL_AUTH));
    s.event("player-disconnected");
    assert_eq!(g.app.ban_text(AL).unwrap(), "Banned until 2099-01-01 00:00 UTC: be 'nice', quit", "the plugin refuses them at the door");
    // Should they get in all the same, they are removed again and never reported as connected.
    g.calls.lock().unwrap().clear();
    let until = Instant::now() + Duration::from_secs(8);
    while g.called("kick").is_empty() && Instant::now() < until {
        g.tick(&[(AL_AUTH, "Al")]);
        std::thread::sleep(Duration::from_millis(100));
    }
    assert_eq!(g.called("kick").len(), 1);
    assert_eq!(s.ok("getPlayers", json!([])), json!([]));
    s.ok("unbanPlayer", json!({"gameId": AL}));
    assert_eq!(s.ok("listBans", json!([])), json!([]));
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
}

#[test]
fn reconnects_and_resends_what_was_not_acknowledged() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    s.ack = false;
    g.tick(&[(AL_AUTH, "Al")]);
    let first = s.event("player-connected");
    drop(s);
    let mut s = t.session(1);
    let again = s.event("player-connected");
    assert_eq!((&first["seq"], &first["streamId"]), (&again["seq"], &again["streamId"]));
    g.report("chat", json!([AL_AUTH, false, "after"]));
    assert_eq!(s.event("chat-message")["seq"], 2);
    s.send(json!({"type": "ping"}));
    while s.read()["type"] != "pong" {}
}

#[test]
fn speaks_protocol_v0_too() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(0);
    g.tick(&[(AL_AUTH, "Al")]);
    let e = s.event("player-connected");
    assert!(e["seq"].is_null());
    let v = s.ask("fly", json!({}));
    assert_eq!((&v["type"], v["payload"]["error"].is_string()), (&json!("error"), true));
}

#[test]
fn a_stopping_server_says_goodbye_for_everyone() {
    let t = Takaro::new();
    let g = game(&t.url(), "");
    let mut s = t.session(1);
    g.tick(&[(AL_AUTH, "Al")]);
    s.event("player-connected");
    let app = g.app.clone();
    let stop = std::thread::spawn(move || app.stop());
    assert_eq!(s.event("player-disconnected")["data"]["player"]["gameId"], AL);
    stop.join().unwrap();
}

#[test]
fn shutdown_answers_first() {
    let t = Takaro::new();
    let g = game(&t.url(), "ENABLE_DESTRUCTIVE_COMMANDS=true");
    let mut s = t.session(1);
    assert_eq!(s.ok("shutdown", json!({})), Value::Null);
    assert_eq!(g.wait("quit", 1).len(), 1);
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
