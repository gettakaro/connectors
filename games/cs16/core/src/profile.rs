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

impl Profile {
    pub fn set_game_version(&self, v: &str) {
        // "1.1.2.7/Stdio,48,4419": the first part is the version players know
        let v: String = v.split(['/', ',']).next().unwrap_or("").chars().filter(|c| (' '..='~').contains(c)).take(32).collect();
        *self.game_version.lock().unwrap_or_else(|e| e.into_inner()) = v;
    }

    pub fn capability(&self) -> Value {
        let mut p = json!({"name": "Counter-Strike 1.6", "icon": {"revision": revision(), "size": ICON.len()}});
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
