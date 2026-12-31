//! One handler per Takaro action. Runs on worker threads; whatever needs the engine goes through Link::call.
use crate::app::App;
use crate::args::Args;
use crate::bans::Ban;
use crate::players::{identity, is_steam_id, Player};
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

/// Action and the capability that covers it. testReachability needs none; getMapTile belongs to `map`,
/// getGameIcon to `game.profile`.
pub const ACTIONS: &[(&str, Option<&str>)] = &[
    ("testReachability", None),
    ("getPlayers", Some("players.list")),
    ("getPlayer", Some("players.get")),
    ("getPlayerLocation", Some("players.location")),
    ("getPlayerInventory", Some("players.inventory")),
    ("teleportPlayer", Some("players.teleport")),
    ("listItems", Some("items.list")),
    ("giveItem", Some("items.give")),
    ("listEntities", Some("entities.list")),
    ("listLocations", Some("locations.list")),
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

const MAX_GIVE: f64 = 1000.0;

pub fn run(app: &App, action: &str, raw: &Value) -> Answer {
    let a = Args::parse(raw)?;
    match action {
        "testReachability" => Ok(json!({"connectable": true, "reason": null})),
        "getPlayers" => Ok(app.players.online().iter().map(Player::to_takaro).collect()),
        "getPlayer" => get_player(app, &a.require_game_id()?),
        "getPlayerLocation" => Ok(app.position(app.players.get(&a.require_game_id()?).and_then(|p| p.pos))),
        "getPlayerInventory" => inventory(app, &a.require_game_id()?),
        "teleportPlayer" => teleport(app, &a),
        "listItems" => Ok(app.catalog.items_json()),
        "giveItem" => give(app, &a),
        "listEntities" => Ok(app.catalog.entities_json()),
        "listLocations" => Ok(app.catalog.places().into_iter().map(|p| json!({"name": p.name, "code": p.name, "position": app.position(Some(p.pos))})).collect()),
        "sendMessage" => send_message(app, &a),
        "executeConsoleCommand" => Ok(console(app, &a.str("command").unwrap_or_default())),
        "kickPlayer" => kick(app, &a),
        "banPlayer" => ban(app, &a),
        "unbanPlayer" => {
            let id = a.require_game_id()?;
            if !app.bans.remove(&id).map_err(ban_failure)? {
                app.log.info(&format!("unban {id}: no active ban"));
            }
            Ok(Value::Null)
        }
        "listBans" => app.bans.list(crate::time::now_ms()).map_err(ban_failure),
        "shutdown" => shutdown(app),
        "getMapTile" => map_tile(app, &a),
        "getGameIcon" => Ok(app.profile.icon_answer()),
        other => Err(Failure::new("unsupported", &format!("unknown action '{other}'"))),
    }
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

fn inventory(app: &App, id: &str) -> Answer {
    require_online(app, id)?;
    let rows = app.link.call("inventory", json!([id]))?;
    Ok(rows
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|r| {
            let code = r[0].as_str()?;
            let name = app.catalog.item_name(code).or_else(|| r[2].as_str().map(crate::catalog::plain)).filter(|n| !n.is_empty());
            Some(json!({"code": code, "name": name.unwrap_or_else(|| code.into()), "amount": r[1].as_f64().unwrap_or(1.0) as i64}))
        })
        .collect())
}

fn teleport(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let (Some(x), Some(y), Some(z)) = (a.num("x"), a.num("y"), a.num("z")) else {
        return Err(Failure::args("teleportPlayer needs numeric x, y and z"));
    };
    if let Some(d) = a.str("dimension").filter(|d| !d.is_empty()) {
        if app.world().is_some_and(|w| !w.eq_ignore_ascii_case(&d)) {
            return Err(Failure::args(&format!("this server is not running the map '{d}'")));
        }
    }
    require_online(app, &id)?;
    app.link.call("teleport", json!([id, x, y, z]))?;
    Ok(Value::Null)
}

fn give(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let wanted = a.str("item").or_else(|| a.str("code")).or_else(|| a.str("name")).filter(|s| !s.is_empty());
    let wanted = wanted.ok_or_else(|| Failure::args("missing item"))?;
    let amount = a.num("amount").unwrap_or(1.0).round();
    if !(1.0..=MAX_GIVE).contains(&amount) {
        return Err(Failure::args(&format!("amount must be between 1 and {MAX_GIVE}")));
    }
    let item = app.catalog.find_item(&wanted).ok_or_else(|| Failure::not_found(&format!("unknown item '{wanted}' (use the item code)")))?;
    require_online(app, &id)?;
    let r = app.link.call("give", json!([id, item.code, amount as i64]))?;
    let dropped = r[1].as_f64().unwrap_or(0.0);
    app.log.info(&format!("gave {amount}x {} ({}) to {id}, {dropped} on the ground", item.name, item.code));
    if dropped > 0.0 {
        let text = format!("Your inventory is full. On the ground at your feet: {dropped}x {}.", item.name);
        app.after_reply(move |app| {
            if let Err(e) = say(app, default_sender(app), &text, Some(&id)) {
                app.log.warn(&format!("could not tell {id} about the items on the ground: {}", e.message));
            }
        });
    }
    Ok(Value::Null)
}

fn send_message(app: &App, a: &Args) -> Answer {
    let text = a.str("message").filter(|s| !s.trim().is_empty()).ok_or_else(|| Failure::args("missing message"))?;
    let opts = a.obj("opts");
    let recipient = opts.as_ref().and_then(|o| o.obj("recipient")?.game_id().or_else(|| o.game_id()));
    let sender = opts.as_ref().and_then(|o| o.str("senderNameOverride")).filter(|s| !s.is_empty());
    let sender = sender.unwrap_or_else(|| default_sender(app).to_string());
    if let Some(r) = &recipient {
        require_online(app, r)?;
    }
    say(app, &sender, &text, recipient.as_deref())?;
    Ok(Value::Null)
}

fn default_sender(app: &App) -> &str {
    if app.cfg.chat_sender_name.is_empty() { &app.cfg.server_name } else { &app.cfg.chat_sender_name }
}

fn say(app: &App, sender: &str, text: &str, recipient: Option<&str>) -> Answer {
    let lines: Vec<String> = text.lines().filter(|l| !l.trim().is_empty()).map(|l| format!("{sender}: {l}")).collect();
    app.link.call("say", json!([recipient.unwrap_or(""), lines]))
}

fn password(app: &App) -> Result<String, Failure> {
    app.command_password().ok_or_else(|| Failure::game("set serverCommandPassword in server.cfg to allow this, then restart the server"))
}

/// Removes a player from the server. The addon shows them the reason first.
pub fn remove_player(app: &App, id: &str, reason: &str) -> Answer {
    app.link.call("kick", json!([id, reason, password(app)?]))
}

fn kick(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let reason = a.str("reason").filter(|r| !r.is_empty()).unwrap_or_else(|| "Kicked".into());
    require_online(app, &id)?;
    remove_player(app, &id, &reason)?;
    Ok(Value::Null)
}

fn ban_failure(e: crate::bans::BanError) -> Failure {
    Failure::game(&e.0)
}

/// banPlayer's expiresAt: None when absent or null (permanent), else when the ban ends. Anything else is
/// invalid_args, never a permanent ban.
fn ban_expiry(a: &Args) -> Result<Option<i64>, Failure> {
    match a.raw("expiresAt") {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(s)) => crate::time::parse_iso(s).map(Some).ok_or_else(|| Failure::args(&format!("expiresAt '{s}' is not an ISO 8601 date"))),
        Some(v) => Err(Failure::args(&format!("expiresAt {v} is not an ISO 8601 date"))),
    }
}

fn ban(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    if !is_steam_id(&id) {
        return Err(Failure::args(&format!("cannot ban '{id}': not a SteamID64")));
    }
    let reason = a.str("reason").unwrap_or_default();
    let expires = ban_expiry(a)?;
    if let Some(e) = expires.filter(|e| *e <= crate::time::now_ms()) {
        // To Takaro a ban past its expiry is valid but not in force, so this is a success.
        app.log.info(&format!("ban for {id} already ended at {}; nothing to apply", crate::time::iso(e)));
        return Ok(Value::Null);
    }
    password(app)?; // without it the ban could not be enforced
    let known = app.players.get(&id);
    let name = known.as_ref().map(|p| p.name.clone()).or_else(|| a.obj("player")?.str("name")).unwrap_or_default();
    app.bans.add(&id, Ban { name, reason, expires }).map_err(ban_failure)?;
    app.log.info(&format!("banned {id} until {}", expires.map_or("forever".into(), crate::time::iso)));
    if known.is_some_and(|p| p.online) {
        app.enforce_ban(&id)?;
    }
    Ok(Value::Null)
}

fn shutdown(app: &App) -> Answer {
    if !app.cfg.enable_destructive {
        return Err(Failure::game("shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in TakaroConfig.txt to allow it"));
    }
    let pw = password(app)?;
    if !app.link.running() {
        return Err(Failure::game(crate::game::NO_MISSION));
    }
    app.after_reply(move |app| {
        if let Err(e) = app.link.call("command", json!([pw, "#shutdown"])) {
            app.log.error(&format!("shutdown failed: {}", e.message));
        }
    });
    Ok(Value::Null)
}

fn map_tile(app: &App, a: &Args) -> Answer {
    let (Some(z), Some(x), Some(y)) = (a.num("zoom").or_else(|| a.num("z")), a.num("x"), a.num("y")) else {
        return Err(Failure::args("getMapTile takes { dimension, zoom, x, y }"));
    };
    let png = app.map.tile(a.str("dimension").as_deref(), z as i64, x as i64, y as i64)?;
    use base64::Engine;
    Ok(json!({"mimeType": "image/png", "data": base64::engine::general_purpose::STANDARD.encode(png)}))
}

/// The server's own commands that take no player input worth worrying about, and how the engine spells them.
const ENGINE_COMMANDS: &[&str] = &["lock", "unlock", "restart", "reassign", "mission", "missions"];

fn console(app: &App, command: &str) -> Value {
    let fail = |m: &str| json!({"success": false, "rawResult": "", "errorMessage": m});
    let command = command.trim().trim_start_matches('#');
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
            lines.extend(online.iter().map(|p| format!("{} {} ping {}", p.steam_id, p.name, p.ping)));
            Ok(lines.join("\n"))
        }
        "say" if rest.is_empty() => Err(Failure::args("usage: say <text>")),
        "say" => {
            say(app, default_sender(app), rest, None).map(|_| format!("said: {rest}"))
        }
        "status" | "time" | "sqf" => app.link.call(&verb, json!([rest])).map(|v| v.as_str().map(String::from).unwrap_or_else(|| v.to_string())),
        v if ENGINE_COMMANDS.contains(&v) => password(app).and_then(|pw| {
            let line = format!("#{v} {rest}").trim().to_string();
            app.link.call("command", json!([pw, line])).map(|_| format!("the server accepted {line}"))
        }),
        _ => Err(Failure::args(&format!("unknown command '{verb}'"))),
    };
    match result {
        Ok(text) => json!({"success": true, "rawResult": text, "errorMessage": null}),
        Err(e) => fail(&e.message),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn expiry(args: Value) -> Result<Option<i64>, String> {
        ban_expiry(&Args::parse(&args).map_err(|e| e.message)?).map_err(|e| e.message)
    }

    #[test]
    fn only_a_missing_expiry_is_permanent() {
        assert_eq!(expiry(json!({"gameId": "1"})), Ok(None));
        assert_eq!(expiry(json!({"expiresAt": null})), Ok(None));
        assert_eq!(expiry(json!({"expiresAt": "3021-01-01T00:00:00.000Z"})), Ok(Some(33_166_368_000_000)));
        assert_eq!(expiry(json!({"expiresAt": "2026-12-31T13:00:00+01:00"})), expiry(json!({"expiresAt": "2026-12-31T12:00:00Z"})));
        for bad in [json!(""), json!("garbage"), json!("2027-13-45T00:00:00Z"), json!(1_800_000_000_000_i64), json!({}), json!([]), json!(true)] {
            assert!(expiry(json!({"expiresAt": bad})).is_err(), "{bad} must not be a permanent ban");
        }
    }
}

