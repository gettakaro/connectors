//! TakaroConfig.txt (key=value).

pub const FILE_NAME: &str = "TakaroConfig.txt";
pub const DEFAULT_ALLOWLIST: &str = "help,players,status,say,changelevel,sv_restart,timeleft,mp_timelimit,mp_winlimit,mp_maxrounds,mp_roundtime,mp_freezetime,mp_buytime,mp_startmoney,mp_friendlyfire,mp_c4,mp_autoteambalance,sv_gravity";

#[derive(Clone, Debug)]
pub struct Config {
    pub ws_url: String,
    pub identity_token: String,
    pub registration_token: String,
    pub server_name: String,
    pub chat_sender_name: String,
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
            server_name: "Counter-Strike".into(),
            chat_sender_name: String::new(),
            console_allowlist: split_list(DEFAULT_ALLOWLIST),
            enable_destructive: false,
            forward_log: true,
            log_lines_per_minute: 60,
            debug: false,
        }
    }
}

fn split_list(v: &str) -> Vec<String> {
    v.split([',', ' ']).map(|s| s.trim().to_lowercase()).filter(|s| !s.is_empty()).collect()
}

fn flag(v: &str) -> bool {
    matches!(v.to_lowercase().as_str(), "1" | "true" | "yes" | "on")
}

impl Config {
    pub fn parse(text: &str) -> Config {
        let mut c = Config::default();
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
            c.identity_token = format!("cs16-{slug}");
        }
        c
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_the_config() {
        let c = Config::parse("# x\nSERVER_NAME = My  CS #1\nCONSOLE_ALLOWLIST=status, Say\nDEBUG=true\nTAKARO_WS_URL=\n");
        assert_eq!(c.identity_token, "cs16-my-cs-1");
        assert_eq!(c.console_allowlist, ["status", "say"]);
        assert!(c.debug && !c.enable_destructive);
        assert_eq!(c.ws_url, "wss://connect.takaro.io/");
    }
}
