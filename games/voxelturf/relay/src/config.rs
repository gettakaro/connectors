//! TakaroConfig.txt (key=value, next to the relay) and the secret the relay shares with the game's Lua.
use std::path::{Path, PathBuf};

pub const FILE_NAME: &str = "TakaroConfig.txt";
pub const DEFAULT_ALLOWLIST: &str = "help,players,status,say,save,motd";
/// The file in the game's mod folder that tells the Lua side the secret.
pub const SETTINGS: &str = "mods/takaro/scripts/takaro_settings.lua";

#[derive(Clone, Debug)]
pub struct Config {
    pub ws_url: String,
    pub identity_token: String,
    pub registration_token: String,
    pub server_name: String,
    pub chat_sender_name: String,
    /// The server folder (where vtserver and mods/ are).
    pub game_dir: PathBuf,
    pub game_host: String,
    pub game_port: u16,
    /// The relay's own UDP port. Fixed: the game answers only the address that reached it first after a start.
    pub relay_port: u16,
    pub console_allowlist: Vec<String>,
    pub enable_destructive: bool,
    pub forward_log: bool,
    pub log_lines_per_minute: u32,
    pub debug: bool,
}

impl Default for Config {
    fn default() -> Self {
        Config {
            ws_url: "wss://connect.takaro.io/".into(),
            identity_token: String::new(),
            registration_token: String::new(),
            server_name: "Voxel Turf".into(),
            chat_sender_name: String::new(),
            game_dir: PathBuf::from("."),
            game_host: "127.0.0.1".into(),
            game_port: 5728,
            relay_port: 5738,
            console_allowlist: split_list(DEFAULT_ALLOWLIST),
            enable_destructive: false,
            forward_log: true,
            log_lines_per_minute: 60,
            debug: false,
        }
    }
}

fn split_list(v: &str) -> Vec<String> {
    v.split([',', ' ']).map(|s| s.trim().trim_start_matches('/').to_lowercase()).filter(|s| !s.is_empty()).collect()
}

fn flag(v: &str) -> bool {
    matches!(v.to_lowercase().as_str(), "1" | "true" | "yes" | "on")
}

impl Config {
    /// `base` is the folder of the config file; a relative GAME_DIR is taken from there.
    pub fn parse(text: &str, base: &Path) -> Config {
        let mut c = Config { game_dir: base.to_path_buf(), ..Config::default() };
        for raw in text.trim_start_matches('\u{feff}').lines() {
            let line = raw.trim();
            if line.is_empty() || line.starts_with('#') {
                continue;
            }
            let Some((k, v)) = line.split_once('=') else { continue };
            let v = v.trim().to_string();
            match k.trim().to_uppercase().as_str() {
                "TAKARO_WS_URL" if !v.is_empty() => c.ws_url = v,
                "IDENTITY_TOKEN" => c.identity_token = v,
                "REGISTRATION_TOKEN" => c.registration_token = v,
                "SERVER_NAME" if !v.is_empty() => c.server_name = v,
                "CHAT_SENDER_NAME" => c.chat_sender_name = v,
                "GAME_DIR" if !v.is_empty() => c.game_dir = base.join(v),
                "GAME_HOST" if !v.is_empty() => c.game_host = v,
                "GAME_PORT" => c.game_port = v.parse().unwrap_or(c.game_port),
                "RELAY_PORT" => c.relay_port = v.parse().unwrap_or(c.relay_port),
                "CONSOLE_ALLOWLIST" => c.console_allowlist = split_list(&v),
                "ENABLE_DESTRUCTIVE_COMMANDS" => c.enable_destructive = flag(&v),
                "FORWARD_LOG" => c.forward_log = flag(&v),
                "LOG_LINES_PER_MINUTE" => c.log_lines_per_minute = v.parse().unwrap_or(c.log_lines_per_minute),
                "DEBUG" => c.debug = flag(&v),
                _ => {}
            }
        }
        if c.identity_token.is_empty() {
            let slug: String = c.server_name.to_lowercase().chars().map(|ch| if ch.is_ascii_alphanumeric() { ch } else { '-' }).collect();
            let slug = slug.split('-').filter(|p| !p.is_empty()).collect::<Vec<_>>().join("-");
            c.identity_token = format!("voxelturf-{slug}");
        }
        c
    }

    pub fn sender(&self) -> &str {
        if self.chat_sender_name.is_empty() { &self.server_name } else { &self.chat_sender_name }
    }
}

/// The secret in takaro_settings.lua; 0 when there is none yet.
pub fn read_secret(text: &str) -> u32 {
    text.lines()
        .filter(|l| !l.trim_start().starts_with("--"))
        .find_map(|l| l.trim().strip_prefix("TAKARO_SECRET")?.trim().strip_prefix('=')?.trim().parse::<u32>().ok())
        .unwrap_or(0)
}

/// Rewrites takaro_settings.lua with a secret, keeping the other lines.
pub fn with_secret(text: &str, secret: u32) -> String {
    let mut done = false;
    let mut out: Vec<String> = text
        .lines()
        .map(|l| {
            if !done && l.trim_start().starts_with("TAKARO_SECRET") {
                done = true;
                format!("TAKARO_SECRET = {secret}")
            } else {
                l.to_string()
            }
        })
        .collect();
    if !done {
        out.push(format!("TAKARO_SECRET = {secret}"));
    }
    out.join("\n") + "\n"
}

/// The secret both sides use. Made and written into the mod on the first start; the server reads it when it starts.
/// Ok((secret, true)) when it was just written, so the server still runs with the old one until it restarts.
pub fn ensure_secret(game_dir: &Path) -> Result<(u32, bool), String> {
    let path = game_dir.join(SETTINGS);
    let text = std::fs::read_to_string(&path).map_err(|e| format!("cannot read {}: {e} (is GAME_DIR the server folder, with the takaro mod in mods/?)", path.display()))?;
    let secret = read_secret(&text);
    if secret != 0 {
        return Ok((secret, false));
    }
    let mut secret = 0;
    while secret == 0 || secret > 0x7fff_ffff {
        secret = u32::from_le_bytes(crate::client::random_bytes::<4>()) & 0x7fff_ffff;
    }
    if !crate::players::write_atomic(&path, &with_secret(&text, secret)) {
        return Err(format!("cannot write {}", path.display()));
    }
    Ok((secret, true))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_the_config() {
        let c = Config::parse("# x\nSERVER_NAME = My  Turf #1\nCONSOLE_ALLOWLIST=/save, Say\nDEBUG=true\nTAKARO_WS_URL=\nGAME_PORT=5729\nGAME_DIR=srv\n", Path::new("/r"));
        assert_eq!(c.identity_token, "voxelturf-my-turf-1");
        assert_eq!(c.console_allowlist, ["save", "say"]);
        assert!(c.debug && !c.enable_destructive);
        assert_eq!((c.game_port, c.relay_port), (5729, 5738));
        assert_eq!(c.ws_url, "wss://connect.takaro.io/");
        assert_eq!(c.game_dir, PathBuf::from("/r/srv"));
        assert_eq!(c.sender(), "My  Turf #1");
    }

    #[test]
    fn secret_round_trip() {
        let text = "-- comment TAKARO_SECRET = 9\nTAKARO_SECRET = 0\nTAKARO_RELAY_HOST = \"127.0.0.1\"\n";
        assert_eq!(read_secret(text), 0);
        let t2 = with_secret(text, 12345);
        assert_eq!(read_secret(&t2), 12345);
        assert!(t2.contains("TAKARO_RELAY_HOST"));
        let dir = std::env::temp_dir().join(format!("takaro-vt-secret-{}", std::process::id()));
        std::fs::create_dir_all(dir.join("mods/takaro/scripts")).unwrap();
        std::fs::write(dir.join(SETTINGS), text).unwrap();
        let (s, fresh) = ensure_secret(&dir).unwrap();
        assert!(fresh && s != 0);
        assert_eq!(ensure_secret(&dir).unwrap(), (s, false));
        let _ = std::fs::remove_dir_all(dir);
    }
}
