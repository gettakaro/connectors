//! What the connector tells Takaro about the game and itself.
use base64::Engine;
use serde_json::{json, Value};
use std::sync::Mutex;

pub const VERSION: &str = env!("TAKARO_VERSION");
const ICON: &[u8] = include_bytes!("../../assets/icon-256.png");

#[derive(Default)]
pub struct Profile {
    pub game_version: Mutex<String>,
}

fn revision() -> String {
    ring::digest::digest(&ring::digest::SHA256, ICON).as_ref()[..6].iter().map(|b| format!("{b:02x}")).collect()
}

/// The game version from the server's docs/CHANGES.txt, whose first entry reads "VERSION 1.9.10 - 27/11/26".
pub fn game_version(changes: &str) -> Option<String> {
    let line = changes.lines().find(|l| l.starts_with("VERSION "))?;
    line["VERSION ".len()..].split_whitespace().next().map(String::from)
}

impl Profile {
    pub fn set_game_version(&self, v: &str) {
        let v: String = v.chars().filter(|c| (' '..='~').contains(c)).take(32).collect();
        *self.game_version.lock().unwrap_or_else(|e| e.into_inner()) = v;
    }

    pub fn capability(&self) -> Value {
        let mut p = json!({"name": "Voxel Turf", "icon": {"revision": revision(), "size": ICON.len()}});
        let version = self.game_version.lock().unwrap_or_else(|e| e.into_inner()).clone();
        if !version.is_empty() {
            p["version"] = json!(version);
        }
        json!({"name": "game.profile", "parameters": p})
    }

    pub fn icon_answer(&self) -> Value {
        json!({"revision": revision(), "data": base64::engine::general_purpose::STANDARD.encode(ICON)})
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn reads_the_version_from_the_changelog() {
        assert_eq!(super::game_version("VERSION 1.9.10 - 27/11/26\n===\n- [Misc]\nVERSION 1.9.9e - x").as_deref(), Some("1.9.10"));
        assert_eq!(super::game_version("nothing here"), None);
    }
}
