//! One handler per Takaro action. Runs on worker threads; whatever needs the game goes through Link::call.
use crate::app::App;
use crate::args::Args;
use crate::bans::Ban;
use crate::catalog::{self, Item, Kind};
use crate::places;
use crate::players::{auth_tail, identity, is_steam_id, Player};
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


pub fn run(app: &App, action: &str, raw: &Value) -> Answer {
    let a = Args::parse(raw)?;
    match action {
        "testReachability" => Ok(match app.link.running() {
            true => json!({"connectable": true, "reason": null}),
            false => json!({"connectable": false, "reason": "the server is loading a map"}),
        }),
        "getPlayers" => Ok(app.players.online().iter().map(Player::to_takaro).collect()),
        "getPlayer" => get_player(app, &a.require_game_id()?),
        "getPlayerLocation" => Ok(app.players.get(&a.require_game_id()?).map_or(Value::Null, |p| app.position_of(&p))),
        "getPlayerInventory" => inventory(app, &a.require_game_id()?),
        "teleportPlayer" => teleport(app, &a),
        "listItems" => Ok(catalog::items_json()),
        "giveItem" => give(app, &a),
        "listEntities" => Ok(catalog::entities_json()),
        "listLocations" => Ok(places::to_json(&app.places(), |p| app.position(Some(p)))),
        "sendMessage" => send_message(app, &a),
        "executeConsoleCommand" => Ok(console(app, &a.str("command").unwrap_or_default())),
        "kickPlayer" => kick(app, &a),
        "banPlayer" => ban(app, &a),
        "unbanPlayer" => {
            let id = a.require_game_id()?;
            if !app.bans.remove(&id).map_err(|_| unsaved())? {
                app.log.info(&format!("unban {id}: no active ban"));
            }
            Ok(Value::Null)
        }
        "listBans" => app.bans.list(crate::time::now_ms()).map_err(|e| Failure::game(&e.0)),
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

/// How the plugin finds a player: the part of the SteamID that does not depend on the universe digit.
fn auth(id: &str) -> Result<String, Failure> {
    auth_tail(id).ok_or_else(|| Failure::args(&format!("'{id}' is not a SteamID64")))
}

fn inventory(app: &App, id: &str) -> Answer {
    require_online(app, id)?;
    Ok(catalog::inventory(&app.link.call("inventory", &[&auth(id)?])?))
}

/// No map of this engine reaches further.
const MAP_EDGE: f64 = 16384.0;

fn teleport(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let (Some(x), Some(y), Some(z)) = (a.num("x"), a.num("y"), a.num("z")) else {
        return Err(Failure::args("teleportPlayer needs numeric x, y and z"));
    };
    if [x, y, z].iter().any(|v| v.abs() > MAP_EDGE) {
        return Err(Failure::args("that position is outside the map"));
    }
    if let Some(d) = a.str("dimension").filter(|d| !d.is_empty()) {
        if !app.map_name().eq_ignore_ascii_case(&d) {
            return Err(Failure::args(&format!("this server is not running the map '{d}'")));
        }
    }
    require_online(app, &id)?;
    let at = app.link.call("teleport", &[&auth(&id)?, &x.to_string(), &y.to_string(), &z.to_string()])?;
    app.players.moved(&id, &app.map_name(), [0, 1, 2].map(|i| at[i].as_f64().unwrap_or(0.0)));
    Ok(Value::Null)
}

/// The most of one item in one go. Money comes in dollars, everything else in pieces.
fn max_give(item: &Item) -> f64 {
    match item.kind {
        Kind::Money => 16000.0,
        Kind::Ammo { .. } => 100.0,
        _ => 20.0,
    }
}

fn give(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let wanted = a.str("item").or_else(|| a.str("code")).or_else(|| a.str("name")).filter(|s| !s.is_empty());
    let wanted = wanted.ok_or_else(|| Failure::args("missing item"))?;
    let item = catalog::find(&wanted).ok_or_else(|| Failure::not_found(&format!("unknown item '{wanted}' (use the item code)")))?;
    let amount = a.num("amount").unwrap_or(1.0).round();
    let max = max_give(item);
    if !(1.0..=max).contains(&amount) {
        return Err(Failure::args(&format!("amount must be between 1 and {max} for {}", item.name)));
    }
    let amount = amount as i64;
    require_online(app, &id)?;
    // What already waits for the player goes first.
    let (given, why) = match app.deliveries.amount(&id, item.code) {
        0 => hand_over(app, &id, item, amount)?,
        _ => (0, "full".to_string()),
    };
    let rest = amount - given;
    app.log.info(&format!("gave {given}x {} ({}) to {id}, {rest} waiting", item.name, item.code));
    if rest > 0 {
        if !app.deliveries.add(&id, item.code, rest) {
            return Err(Failure::game(&format!("{given} of {amount} given; the rest could not be kept for later")));
        }
        let text = waiting_text(item, rest, &why);
        app.after_reply(move |app| tell(app, &id, &text));
    }
    Ok(Value::Null)
}

fn counted(item: &Item, n: i64) -> String {
    if item.kind == Kind::Money { format!("${n}") } else { format!("{n}x {}", item.name) }
}

fn waiting_text(item: &Item, n: i64, why: &str) -> String {
    let what = counted(item, n);
    match (why, item.kind) {
        ("dead", _) => format!("{what} is waiting. You get it when you are alive again."),
        ("team", _) => format!("{what} is waiting. You cannot use it right now."),
        (_, Kind::Weapon { .. }) => format!("{what} is waiting. Drop the weapon in its place to get it."),
        (_, Kind::Money) => format!("{what} is waiting. You get it when you have spent some money."),
        _ => format!("{what} is waiting. You get it when you have room for it."),
    }
}

fn tell(app: &App, id: &str, text: &str) {
    if let Err(e) = say(app, default_sender(app), text, Some(id)) {
        app.log.warn(&format!("could not tell {id} about a waiting item: {}", e.message));
    }
}

/// Gives as many as the player can take now. Returns how many, and why not all of them.
fn hand_over(app: &App, id: &str, item: &Item, amount: i64) -> Result<(i64, String), Failure> {
    // kind, the game's number for it, what may not be in the player's hands (or the most rounds), rounds per piece
    let (kind, number, limit, each) = match item.kind {
        Kind::Weapon { id, slot } => ("weapon", id as usize, i64::from(catalog::slot_mask(slot)), 1),
        Kind::Grenade { ammo, max, .. } => ("ammo", ammo, max, 1),
        Kind::Ammo { rounds, max, ammo } => ("ammo", ammo, max, rounds),
        Kind::Gear => ("gear", 0, 0, 1),
        Kind::Money => ("money", 0, 0, 1),
    };
    let r = app.link.call("give", &[&auth(id)?, kind, item.class, &amount.to_string(), &number.to_string(), &limit.to_string(), &each.to_string()])?;
    Ok((r[0].as_i64().unwrap_or(0).clamp(0, amount), r[1].as_str().unwrap_or("").to_string()))
}

/// Tries again to hand over what waits for a player.
pub fn deliver(app: &App, id: &str) {
    for (code, amount) in app.deliveries.of(id) {
        let Some(item) = catalog::find(&code) else {
            app.deliveries.delivered(id, &code, amount);
            continue;
        };
        match hand_over(app, id, item, amount) {
            Ok((0, _)) => {}
            Ok((given, _)) => {
                app.deliveries.delivered(id, &code, given);
                app.log.info(&format!("delivered {given}x {} to {id}, {} waiting", item.name, amount - given));
                tell(app, id, &format!("You got {}.", counted(item, given)));
            }
            Err(e) => app.log.debug(&format!("could not deliver {code} to {id}: {}", e.message)),
        }
    }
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

/// The game drops a chat message over 190 bytes.
const CHAT_BYTES: usize = 170;

/// Breaks one line into pieces of at most `max` bytes, between words where it can.
pub fn wrap(text: &str, max: usize) -> Vec<String> {
    let mut out = vec![String::new()];
    for word in text.split_whitespace() {
        let mut word = word;
        while !word.is_empty() {
            let line = out.last_mut().expect("never empty");
            let gap = usize::from(!line.is_empty());
            if line.len() + gap + word.len() <= max {
                if gap == 1 {
                    line.push(' ');
                }
                line.push_str(word);
                break;
            }
            if !line.is_empty() {
                out.push(String::new());
                continue;
            }
            let mut cut = max;
            while !word.is_char_boundary(cut) {
                cut -= 1;
            }
            line.push_str(&word[..cut]);
            word = &word[cut..];
            if !word.is_empty() {
                out.push(String::new());
            }
        }
    }
    out.retain(|l| !l.is_empty());
    out
}

/// Colour codes are control characters, and the game fills in %s1 itself: neither may come from outside.
fn chat_safe(text: &str) -> String {
    text.chars().map(|c| if c.is_control() { ' ' } else if c == '%' { '\u{ff05}' } else { c }).collect()
}

fn say(app: &App, sender: &str, text: &str, recipient: Option<&str>) -> Answer {
    let sender: String = chat_safe(sender).trim().chars().take(32).collect();
    let mut args = vec![recipient.map(auth).transpose()?.unwrap_or_default()];
    for line in text.lines() {
        args.extend(wrap(&chat_safe(line), CHAT_BYTES - sender.len()).into_iter().map(|l| format!("\u{4}{sender}\u{1}: {l}")));
    }
    if args.len() > 60 || args.iter().map(|a| a.len() + 1).sum::<usize>() > 7000 {
        return Err(Failure::args("the message is too long for the game chat"));
    }
    app.link.call("say", &args.iter().map(String::as_str).collect::<Vec<_>>())
}

/// Text for a server command: a quote or a semicolon would start the next command.
pub fn command_safe(text: &str) -> String {
    text.chars().map(|c| match c { '"' => '\'', ';' => ',', c if c.is_control() => ' ', c => c }).collect()
}

/// Removes a player from the server. The game shows them the reason.
pub fn remove_player(app: &App, id: &str, reason: &str) -> Answer {
    let reason: String = command_safe(reason).chars().take(100).collect();
    app.link.call("kick", &[&auth(id)?, &reason])
}

fn kick(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    let reason = a.str("reason").filter(|r| !r.is_empty()).unwrap_or_else(|| "Kicked".into());
    require_online(app, &id)?;
    remove_player(app, &id, &reason)?;
    Ok(Value::Null)
}

fn unsaved() -> Failure {
    Failure::game("the ban list could not be saved to disk")
}

fn ban(app: &App, a: &Args) -> Answer {
    let id = a.require_game_id()?;
    if !is_steam_id(&id) {
        return Err(Failure::args(&format!("cannot ban '{id}': not a SteamID64")));
    }
    let reason = a.str("reason").unwrap_or_default();
    // Only a missing or null expiresAt is a permanent ban; anything else that is not a date is a mistake.
    let expires = match a.raw("expiresAt") {
        None | Some(Value::Null) => None,
        Some(Value::String(s)) if crate::time::parse_iso(s).is_some() => crate::time::parse_iso(s),
        Some(v) => return Err(Failure::args(&format!("expiresAt {v} is not an ISO 8601 date"))),
    };
    let known = app.players.get(&id);
    let name = known.as_ref().map(|p| p.name.clone()).or_else(|| a.obj("player")?.str("name")).unwrap_or_default();
    app.bans.add(&id, Ban { name, reason, expires }).map_err(|_| unsaved())?;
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
    if !app.link.running() {
        return Err(Failure::game("the server is loading a map"));
    }
    app.after_reply(|app| app.link.send("quit", &[]));
    Ok(Value::Null)
}

fn map_tile(app: &App, a: &Args) -> Answer {
    let (Some(z), Some(x), Some(y)) = (a.num("zoom").or_else(|| a.num("z")), a.num("x"), a.num("y")) else {
        return Err(Failure::args("getMapTile takes { dimension, zoom, x, y }"));
    };
    let png = app.overview.tile(a.str("dimension").as_deref(), z as i64, x as i64, y as i64)?;
    use base64::Engine;
    Ok(json!({"mimeType": "image/png", "data": base64::engine::general_purpose::STANDARD.encode(png)}))
}

fn console(app: &App, command: &str) -> Value {
    let fail = |m: &str| json!({"success": false, "rawResult": "", "errorMessage": m});
    let command = command.trim();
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
        _ if command.contains([';', '\n', '\r']) => Err(Failure::args("one command at a time")),
        _ => app.link.call("command", &[format!("{verb} {rest}").trim()]).and_then(|v| {
            let text = v.as_str().unwrap_or("").trim().to_string();
            // The game has no result codes; these are its own words for "nothing happened".
            if text.starts_with("Unknown command") || text.starts_with("changelevel failed") {
                return Err(Failure::game(&text));
            }
            Ok(text)
        }),
    };
    match result {
        Ok(text) => json!({"success": true, "rawResult": text, "errorMessage": null}),
        Err(e) => fail(&e.message),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn long_lines_break_between_words() {
        assert_eq!(wrap("aa bb cc", 5), ["aa bb", "cc"]);
        assert_eq!(wrap("  ", 5), Vec::<String>::new());
        assert_eq!(wrap("é".repeat(5).as_str(), 5), ["éé", "éé", "é"]);
        assert!(wrap(&"word ".repeat(100), 150).iter().all(|l| l.len() <= 150));
    }

    #[test]
    fn nothing_from_outside_breaks_out_of_a_command() {
        assert_eq!(command_safe("a\"; quit\n"), "a', quit ");
        assert_eq!(chat_safe("\u{3}50%s1"), " 50\u{ff05}s1");
    }
}
