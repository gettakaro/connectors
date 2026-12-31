//! One handler per Takaro action. Runs on worker threads; whatever needs the game goes through Link::call.
use crate::app::App;
use crate::args::Args;
use crate::bans::Ban;
use crate::players::{account, identity, is_steam_id, steam64, Player};
use serde_json::{json, Value};

#[derive(Debug, Clone, PartialEq)]
pub struct Failure {
    pub code: &'static str,
    pub message: String,
}

impl Failure {
    pub fn new(code: &'static str, message: &str) -> Self {
        Failure { code, message: message.into() }
    }
    pub fn args(m: &str) -> Self {
        Self::new("invalid_args", m)
    }
    pub fn game(m: &str) -> Self {
        Self::new("game_error", m)
    }
    pub fn not_found(m: &str) -> Self {
        Self::new("not_found", m)
    }
}

type Answer = Result<Value, Failure>;

/// Action and the capability that covers it. testReachability needs none; getGameIcon belongs to `game.profile`.
pub const ACTIONS: &[(&str, Option<&str>)] = &[
    ("testReachability", None),
    ("getPlayers", Some("players.list")),
    ("getPlayer", Some("players.get")),
    ("getPlayerLocation", Some("players.location")),
    ("getPlayerInventory", Some("players.inventory")),
    ("getPlayerProgression", Some("players.progression")),
    ("teleportPlayer", Some("players.teleport")),
    ("listItems", Some("items.list")),
    ("giveItem", Some("items.give")),
    ("listEntities", Some("entities.list")),
    ("sendMessage", Some("chat.send")),
    ("executeConsoleCommand", Some("console.execute")),
    ("kickPlayer", Some("moderation.kick")),
    ("banPlayer", Some("moderation.ban")),
    ("unbanPlayer", Some("moderation.unban")),
    ("listBans", Some("moderation.listBans")),
    ("shutdown", Some("server.shutdown")),
    ("getMapTile", None),
    ("getGameIcon", None),
];

pub const EVENTS: &[&str] = &["player-connected", "player-disconnected", "chat-message", "player-death", "entity-killed", "log"];

/// The people a player can kill besides other players (those are player-death events), as the connector names them in
/// entity-killed: the game's own kinds of AI characters.
pub const ENTITIES: &[(&str, &str, &str)] = &[
    ("bandit", "Bandit", "hostile"),
    ("cdf", "CDF Officer", "hostile"),
    ("civilian", "Civilian", "friendly"),
    ("gangster", "Gangster", "hostile"),
];

const MAX_GIVE: f64 = 10_000.0;

pub fn run(app: &App, action: &str, raw: &Value) -> Answer {
    let a = Args::parse(raw)?;
    match action {
        "testReachability" => Ok(reachability(app)),
        "getPlayers" => Ok(app.players.online().iter().map(Player::to_takaro).collect()),
        "getPlayer" => get_player(app, &a.require_game_id()?),
        "getPlayerLocation" => location(app, &a.require_game_id()?),
        "getPlayerInventory" => inventory(app, &a.require_game_id()?),
        "getPlayerProgression" => progression(app, &a.require_game_id()?),
        "teleportPlayer" => teleport(app, &a),
        "listItems" => items(app),
        "giveItem" => give(app, &a),
        "listEntities" => Ok(ENTITIES.iter().map(|(code, name, kind)| json!({"code": code, "name": name, "type": kind})).collect()),
        "listLocations" => Ok(json!([])),
        "sendMessage" => send_message(app, &a),
        "executeConsoleCommand" => Ok(console(app, &a.str("command").unwrap_or_default())),
        "kickPlayer" => kick(app, &a),
        "banPlayer" => ban(app, &a),
        "unbanPlayer" => unban(app, &a),
        "listBans" => app.bans.list(crate::time::now_ms()).map_err(|e| Failure::game(&e.0)),
        "shutdown" => shutdown(app),
        "getMapTile" => map_tile(app, &a),
        "getGameIcon" => Ok(app.profile.icon_answer()),
        other => Err(Failure::new("unsupported", &format!("unknown action '{other}'"))),
    }
}

fn map_tile(app: &App, a: &Args) -> Answer {
    let (Some(z), Some(x), Some(y)) = (a.num("zoom").or_else(|| a.num("z")), a.num("x"), a.num("y")) else {
        return Err(Failure::args("getMapTile takes { dimension, zoom, x, y }"));
    };
    let png = app.map.tile(a.str("dimension").as_deref(), z as i64, x as i64, y as i64)?;
    use base64::Engine;
    Ok(json!({"mimeType": "image/png", "data": base64::engine::general_purpose::STANDARD.encode(png)}))
}

fn reachability(app: &App) -> Value {
    if app.link.connected() {
        json!({"connectable": true, "reason": null})
    } else {
        json!({"connectable": false, "reason": crate::link::NOT_CONNECTED})
    }
}

fn game_account(id: &str) -> Result<u64, Failure> {
    account(id).ok_or_else(|| Failure::args(&format!("'{id}' is not a SteamID64")))
}

fn require_online(app: &App, id: &str) -> Result<Player, Failure> {
    app.players.get(id).filter(|p| p.online).ok_or_else(|| Failure::not_found(&format!("player {id} is not online")))
}

/// Takaro also asks for offline players; the Steam id alone is a valid answer.
fn get_player(app: &App, id: &str) -> Answer {
    Ok(match app.players.get(id) {
        Some(p) => p.to_takaro(),
        None if is_steam_id(id) => identity(id, None),
        None => Value::Null,
    })
}

fn location(app: &App, id: &str) -> Answer {
    let p = app.players.get(id).ok_or_else(|| Failure::not_found(&format!("player {id} was never on this server")))?;
    if p.online && app.link.connected() {
        if let Ok(rows) = app.link.call("players", json!([])) {
            app.update_positions(&rows);
        }
    }
    Ok(app.position(app.players.get(id).and_then(|p| p.pos)))
}

fn inventory(app: &App, id: &str) -> Answer {
    require_online(app, id)?;
    let rows = app.link.call("inventory", json!([game_account(id)?]))?;
    Ok(rows
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|r| {
            let code = r[0].as_i64()?.to_string();
            let name = r[1].as_str().filter(|n| !n.is_empty()).unwrap_or(&code).to_string();
            Some(json!({"code": code, "name": name, "amount": r[2].as_i64().unwrap_or(1)}))
        })
        .collect())
}

/// The character's level (Voxel Turf's RPG level). Unknown players get null, players never read get [].
fn progression(app: &App, id: &str) -> Answer {
    let Some(p) = app.players.get(id) else { return Ok(Value::Null) };
    let level = if p.online && app.link.connected() {
        match app.link.call("players", json!([])) {
            Ok(rows) => {
                app.update_positions(&rows);
                app.players.get(id).and_then(|p| p.level)
            }
            Err(_) => p.level,
        }
    } else {
        p.level
    };
    Ok(match level {
        Some(l) => json!([{"key": "character", "name": "Level", "level": l.max(0)}]),
        None => json!([]),
    })
}

fn teleport(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let (Some(x), Some(y), Some(z)) = (a.num("x"), a.num("y"), a.num("z")) else {
        return Err(Failure::args("teleportPlayer needs numeric x, y and z"));
    };
    require_online(app, &id)?;
    let at = app.link.call("teleport", json!([game_account(&id)?, x, y, z]))?;
    if let Some(a) = at.as_array().filter(|a| a.len() == 3) {
        app.players.moved(&id, [0, 1, 2].map(|i| a[i].as_f64().unwrap_or(0.0)));
    }
    Ok(Value::Null)
}

fn items(app: &App) -> Answer {
    let rows = app.link.call("items", json!([]))?;
    Ok(rows
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|r| {
            let code = r[0].as_i64()?.to_string();
            let name = r[1].as_str()?;
            let kind = if r[2].as_bool() == Some(true) { "Weapon" } else { "Item" };
            Some(json!({"code": code, "name": name, "description": format!("{kind}, stacks to {}", r[3].as_i64().unwrap_or(1))}))
        })
        .collect())
}

fn give(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let wanted = a.str("item").or_else(|| a.str("code")).or_else(|| a.str("name")).filter(|s| !s.trim().is_empty());
    let wanted = wanted.ok_or_else(|| Failure::args("missing item"))?;
    let amount = a.num("amount").unwrap_or(1.0).round();
    if !(1.0..=MAX_GIVE).contains(&amount) {
        return Err(Failure::args(&format!("amount must be between 1 and {MAX_GIVE}")));
    }
    require_online(app, &id)?;
    let r = app.link.call("give", json!([game_account(&id)?, wanted.trim(), amount as i64]))?;
    app.log.info(&format!("gave {}x {} ({}) to {id}", r[2], r[1].as_str().unwrap_or("?"), r[0]));
    Ok(Value::Null)
}

fn send_message(app: &App, a: &Args) -> Answer {
    let text = a.str("message").filter(|s| !s.trim().is_empty()).ok_or_else(|| Failure::args("missing message"))?;
    let opts = a.obj("opts");
    let recipient = opts.as_ref().and_then(|o| o.obj("recipient")?.game_id().or_else(|| o.game_id()));
    let sender = opts.as_ref().and_then(|o| o.str("senderNameOverride")).filter(|s| !s.is_empty());
    let sender = sender.unwrap_or_else(|| app.cfg.sender().to_string());
    let to = match &recipient {
        Some(r) => {
            require_online(app, r)?;
            Some(game_account(r)?)
        }
        None => None,
    };
    say(app, &sender, &text, to)?;
    Ok(Value::Null)
}

/// One game chat line per line of text.
pub fn say(app: &App, sender: &str, text: &str, to: Option<u64>) -> Answer {
    for line in text.lines().filter(|l| !l.trim().is_empty()) {
        app.link.call("say", json!([line, to, sender]))?;
    }
    Ok(Value::Null)
}

/// Removes a player from the server, showing the reason first.
pub fn remove_player(app: &App, id: &str, reason: &str) -> Answer {
    app.link.call("kick", json!([game_account(id)?, reason]))
}

fn kick(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let reason = a.str("reason").filter(|r| !r.is_empty()).unwrap_or_else(|| "Kicked".into());
    require_online(app, &id)?;
    remove_player(app, &id, &reason)?;
    Ok(Value::Null)
}

fn ban(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    game_account(&id)?;
    let reason = a.str("reason").unwrap_or_default();
    let expires = ban_expiry(a.raw("expiresAt"))?;
    let name = app.players.get(&id).map(|p| p.name).or_else(|| a.obj("player")?.str("name")).unwrap_or_default();
    app.bans.add(&id, Ban { name: name.clone(), reason: reason.clone(), expires }).map_err(|e| Failure::game(&e.0))?;
    app.log.info(&format!("banned {id} until {}", expires.map_or("forever".into(), crate::time::iso)));
    // The game's own ban list only takes bans from a player of higher rank, so the relay keeps the ban and turns the
    // player away itself: now if online, and at every join until the ban ends. Takaro bans offline players too.
    if app.link.connected() && app.players.get(&id).is_some_and(|p| p.online) {
        app.enforce_ban(&id)?;
    }
    Ok(Value::Null)
}

/// banPlayer's expiresAt: None when absent or null (permanent), else the moment the ban ends. Anything that is not
/// an ISO date is invalid_args, never a permanent ban.
pub fn ban_expiry(v: Option<&Value>) -> Result<Option<i64>, Failure> {
    match v {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(s)) => crate::time::parse_iso(s).map(Some).ok_or_else(|| Failure::args(&format!("expiresAt '{s}' is not an ISO 8601 date"))),
        Some(other) => Err(Failure::args(&format!("expiresAt must be an ISO 8601 date string, not {other}"))),
    }
}

fn unban(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let acc = game_account(&id)?;
    let name = app.bans.active(&id, i64::MIN).map(|b| b.name).or_else(|| app.players.get(&id).map(|p| p.name)).unwrap_or_default();
    if !app.bans.remove(&id).map_err(|e| Failure::game(&e.0))? {
        app.log.info(&format!("unban {id}: no ban in bans.json"));
    }
    if app.link.connected() {
        app.link.call("unban", json!([acc, name]))?;
    } else {
        app.queue_unban(&id, &name);
    }
    Ok(Value::Null)
}

fn shutdown(app: &App) -> Answer {
    if !app.cfg.enable_destructive {
        return Err(Failure::game("shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in TakaroConfig.txt to allow it"));
    }
    app.link.call("shutdown", json!([]))?;
    Ok(Value::Null)
}

fn console(app: &App, command: &str) -> Value {
    let fail = |m: &str| json!({"success": false, "rawResult": "", "errorMessage": m});
    let command = command.trim().trim_start_matches('/');
    if command.is_empty() {
        return fail("missing command");
    }
    let (verb, rest) = command.split_once(char::is_whitespace).unwrap_or((command, ""));
    let (verb, rest) = (verb.to_lowercase(), rest.trim());
    if !app.cfg.console_allowlist.contains(&verb) {
        return fail(&format!("command_not_allowed: '{verb}' is not in CONSOLE_ALLOWLIST"));
    }
    let result: Result<String, Failure> = match verb.as_str() {
        "help" => Ok(format!("Commands Takaro may run: {}", app.cfg.console_allowlist.join(", "))),
        "players" => {
            let online = app.players.online();
            let mut lines = vec![format!("{} player(s) online", online.len())];
            lines.extend(online.iter().map(|p| format!("{} {}", p.steam_id, p.name)));
            Ok(lines.join("\n"))
        }
        "say" if rest.is_empty() => Err(Failure::args("usage: say <text>")),
        "say" => say(app, app.cfg.sender(), rest, None).map(|_| format!("said: {rest}")),
        "status" => app.link.call("status", json!([])).map(|v| {
            format!(
                "{} players of {}, mode {}, {} world(s), up {} s",
                v["players"], v["maxPlayers"], v["gameMode"].as_str().unwrap_or("?"), v["worlds"], v["uptime"]
            )
        }),
        "save" => app.link.call("save", json!([])).map(|v| v.as_str().unwrap_or("saved").to_string()),
        "motd" if rest.is_empty() => Err(Failure::args("usage: motd <text>")),
        "motd" => app.link.call("motd", json!([rest])).map(|v| v.as_str().unwrap_or("").to_string()),
        _ => Err(Failure::args(&format!("unknown command '{verb}'"))),
    };
    match result {
        Ok(text) => json!({"success": true, "rawResult": text, "errorMessage": null}),
        Err(e) => fail(&e.message),
    }
}

/// The SteamID64 of a game player id, for the game's messages.
pub fn steam_of(v: &Value) -> Option<String> {
    v.as_u64().or_else(|| v.as_f64().filter(|f| *f >= 1.0).map(|f| f as u64)).and_then(steam64)
}

#[cfg(test)]
mod coverage {
    use std::collections::BTreeSet;

    /// capabilities.json says live-supported for exactly the actions and events the relay declares to Takaro.
    #[test]
    fn capabilities_json_matches_the_code() {
        let caps: serde_json::Value = serde_json::from_str(include_str!("../../capabilities.json")).unwrap();
        let supported = |kind: &str| -> BTreeSet<String> {
            caps[kind].as_object().unwrap().iter().filter(|(_, v)| v["status"] == "live-supported").map(|(k, _)| k.clone()).collect()
        };
        let actions: BTreeSet<String> = super::ACTIONS.iter().map(|(a, _)| a.to_string()).collect();
        let events: BTreeSet<String> = super::EVENTS.iter().map(|e| e.to_string()).collect();
        assert_eq!(supported("actions"), actions);
        assert_eq!(supported("events"), events);
    }
}

#[cfg(test)]
mod tests {
    use super::ban_expiry;
    use serde_json::{json, Value};

    #[test]
    fn only_absent_or_null_expiry_is_permanent() {
        let e = |v: Value| ban_expiry(Some(&v));
        assert_eq!(ban_expiry(None), Ok(None));
        assert_eq!(e(Value::Null), Ok(None));
        assert_eq!(e(json!("3021-01-01T00:00:00.000Z")), Ok(Some(33_166_368_000_000)));
        assert_eq!(e(json!("2026-12-31T12:00:00+02:00")), e(json!("2026-12-31T10:00:00Z")));
        for bad in [json!(""), json!("garbage"), json!(1_798_000_000_000_i64), json!(true), json!({}), json!([])] {
            assert_eq!(e(bad.clone()).map_err(|f| f.code), Err("invalid_args"), "{bad}");
        }
    }
}
