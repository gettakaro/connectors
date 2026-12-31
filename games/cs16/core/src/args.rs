//! Takaro sends request args as an object, [], null or a JSON-encoded string, and modules send explicit nulls.
use crate::actions::Failure;
use serde_json::{Map, Value};

pub struct Args(Map<String, Value>);

impl Args {
    pub fn parse(raw: &Value) -> Result<Args, Failure> {
        match raw {
            Value::Object(o) => Ok(Args(o.clone())),
            Value::Null | Value::Array(_) => Ok(Args(Map::new())),
            Value::String(s) if s.trim().is_empty() => Ok(Args(Map::new())),
            Value::String(s) => match serde_json::from_str::<Value>(s) {
                Ok(Value::String(_)) | Err(_) => Err(Failure::args("args is not valid JSON")),
                Ok(v) => Args::parse(&v),
            },
            _ => Err(Failure::args("args has an unsupported type")),
        }
    }

    pub fn str(&self, key: &str) -> Option<String> {
        match self.0.get(key)? {
            Value::String(s) => Some(s.clone()),
            v @ (Value::Number(_) | Value::Bool(_)) => Some(v.to_string()),
            _ => None,
        }
    }

    pub fn raw(&self, key: &str) -> Option<&Value> {
        self.0.get(key)
    }

    pub fn num(&self, key: &str) -> Option<f64> {
        let n = match self.0.get(key)? {
            Value::Number(n) => n.as_f64(),
            Value::String(s) => s.trim().parse().ok(),
            _ => None,
        };
        n.filter(|v: &f64| v.is_finite())
    }

    pub fn obj(&self, key: &str) -> Option<Args> {
        self.0.get(key)?.as_object().map(|o| Args(o.clone()))
    }

    /// gameId, player.gameId or player.player.gameId.
    pub fn game_id(&self) -> Option<String> {
        self.str("gameId").filter(|s| !s.is_empty()).or_else(|| self.obj("player")?.game_id())
    }

    pub fn require_game_id(&self) -> Result<String, Failure> {
        self.game_id().ok_or_else(|| Failure::args("missing player gameId"))
    }
}
