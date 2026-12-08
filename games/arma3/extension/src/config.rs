//! TakaroConfig.txt (key=value) and the few things read from the server's own start parameters and server.cfg.
use std::path::{Path, PathBuf};

pub const FILE_NAME: &str = "TakaroConfig.txt";
pub const DEFAULT_ALLOWLIST: &str = "help,players,status,say,time,lock,unlock,restart,reassign,mission";

#[derive(Clone, Debug)]
pub struct Config {
    pub ws_url: String,
    pub identity_token: String,
    pub registration_token: String,
    pub server_name: String,
    pub chat_sender_name: String,
    pub server_command_password: String,
    pub console_allowlist: Vec<String>,
    pub enable_destructive: bool,
    pub relay_all_chat: bool,
    pub forward_log: bool,
    pub log_lines_per_minute: u32,
    pub map: bool,
    pub debug: bool,
}

impl Default for Config {
    fn default() -> Self {
        Config {
            ws_url: "wss://connect.takaro.io/".into(),
            identity_token: String::new(),
            registration_token: String::new(),
            server_name: "Arma 3".into(),
            chat_sender_name: String::new(),
            server_command_password: String::new(),
            console_allowlist: split_list(DEFAULT_ALLOWLIST),
            enable_destructive: false,
            relay_all_chat: true,
            forward_log: true,
            log_lines_per_minute: 60,
            map: true,
            debug: false,
        }
    }
}

fn split_list(v: &str) -> Vec<String> {
    v.split([',', ' ']).map(|s| s.trim().trim_start_matches('#').to_lowercase()).filter(|s| !s.is_empty()).collect()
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
                "SERVER_COMMAND_PASSWORD" => c.server_command_password = v,
                "CONSOLE_ALLOWLIST" => c.console_allowlist = split_list(&v),
                "ENABLE_DESTRUCTIVE_COMMANDS" => c.enable_destructive = flag(&v),
                "RELAY_ALL_CHAT" => c.relay_all_chat = flag(&v),
                "FORWARD_LOG" => c.forward_log = flag(&v),
                "LOG_LINES_PER_MINUTE" => c.log_lines_per_minute = v.parse().unwrap_or(c.log_lines_per_minute),
                "MAP" => c.map = flag(&v),
                "DEBUG" => c.debug = flag(&v),
                _ => {}
            }
        }
        if c.identity_token.is_empty() {
            let slug: String = c.server_name.to_lowercase().chars().map(|ch| if ch.is_ascii_alphanumeric() { ch } else { '-' }).collect();
            let slug = slug.split('-').filter(|p| !p.is_empty()).collect::<Vec<_>>().join("-");
            c.identity_token = format!("arma3-{slug}");
        }
        c
    }
}

/// The value of `-name=value` on the server's command line.
pub fn start_param(args: &[String], name: &str) -> Option<String> {
    let prefix = format!("-{}=", name.to_lowercase());
    args.iter().find_map(|a| {
        let a = a.trim_matches('"');
        a.get(..prefix.len()).filter(|p| p.to_lowercase() == prefix).map(|_| a[prefix.len()..].trim_matches('"').to_string())
    })
}

/// Where this server keeps its Takaro files: `<-profiles>/Takaro` when the server has its own profiles folder
/// (several servers can then share one install), else `<mod folder>/data`.
pub fn data_dir(args: &[String], cwd: &Path, mod_dir: &Path) -> PathBuf {
    match start_param(args, "profiles").filter(|p| !p.is_empty()) {
        Some(p) => cwd.join(p).join("Takaro"),
        None => mod_dir.join("data"),
    }
}

/// What the connector takes from server.cfg: the script password and the world of the first mission.
#[derive(Default, Debug, PartialEq)]
pub struct ServerCfg {
    pub command_password: Option<String>,
    pub first_world: Option<String>,
}

impl ServerCfg {
    pub fn parse(text: &str) -> ServerCfg {
        let text = strip_comments(text);
        let value = |key: &str| -> Option<String> {
            let lower = text.to_lowercase();
            let key = key.to_lowercase();
            let mut from = 0;
            while let Some(i) = lower.get(from..)?.find(&key) {
                let at = from + i;
                from = at + key.len();
                let before_ok = at == 0 || !text[..at].ends_with(|c: char| c.is_alphanumeric() || c == '_');
                let rest = text[from..].trim_start();
                if !before_ok || !rest.starts_with('=') {
                    continue;
                }
                let rest = rest[1..].trim_start();
                if let Some(body) = rest.strip_prefix('"') {
                    return body.find('"').map(|e| body[..e].to_string());
                }
                return rest.find([';', '\n']).map(|e| rest[..e].trim().to_string());
            }
            None
        };
        ServerCfg {
            command_password: value("serverCommandPassword").filter(|v| !v.is_empty()),
            first_world: value("template").and_then(|t| t.rsplit_once('.').map(|(_, w)| w.to_string())).filter(|w| !w.is_empty()),
        }
    }
}

/// Removes // and /* */ comments outside of strings.
fn strip_comments(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut chars = text.chars().peekable();
    let mut in_string = false;
    while let Some(c) = chars.next() {
        if c == '"' {
            in_string = !in_string;
        } else if !in_string && c == '/' && chars.peek() == Some(&'/') {
            for n in chars.by_ref() {
                if n == '\n' {
                    out.push('\n');
                    break;
                }
            }
            continue;
        } else if !in_string && c == '/' && chars.peek() == Some(&'*') {
            chars.next();
            let mut prev = ' ';
            for n in chars.by_ref() {
                if prev == '*' && n == '/' {
                    break;
                }
                prev = n;
            }
            continue;
        }
        out.push(c);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_the_config() {
        let c = Config::parse("# x\nSERVER_NAME = My  Arma #1\nCONSOLE_ALLOWLIST=#lock, Say\nDEBUG=true\nTAKARO_WS_URL=\n");
        assert_eq!(c.identity_token, "arma3-my-arma-1");
        assert_eq!(c.console_allowlist, ["lock", "say"]);
        assert!(c.debug && !c.enable_destructive);
        assert_eq!(c.ws_url, "wss://connect.takaro.io/");
    }

    #[test]
    fn reads_server_cfg() {
        let cfg = ServerCfg::parse(
            "// serverCommandPassword = \"old\";\nhostname = \"http://x\";\npasswordAdmin=\"a\";\nserverCommandPassword = \"s3/*c\";\nclass Missions { class M1 { template = \"MP_Zeus.Altis\"; }; };",
        );
        assert_eq!(cfg.command_password.as_deref(), Some("s3/*c"));
        assert_eq!(cfg.first_world.as_deref(), Some("Altis"));
        assert_eq!(ServerCfg::parse("hostname=\"x\";"), ServerCfg::default());
    }

    #[test]
    fn finds_start_parameters() {
        let args: Vec<String> = ["./arma3server_x64", "-Config=server.cfg", "\"-profiles=/p a\""].iter().map(|s| s.to_string()).collect();
        assert_eq!(start_param(&args, "config").as_deref(), Some("server.cfg"));
        assert_eq!(data_dir(&args, Path::new("/srv"), Path::new("/m")), PathBuf::from("/p a/Takaro"));
        assert_eq!(data_dir(&args[..1], Path::new("/srv"), Path::new("/m")), PathBuf::from("/m/data"));
    }
}
