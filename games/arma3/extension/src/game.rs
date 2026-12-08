//! The link to the game: asks the addon to run one function on the game's main thread and waits for its answer.
use crate::actions::Failure;
use serde_json::Value;
use std::collections::HashMap;
use std::sync::mpsc::{sync_channel, SyncSender};
use std::sync::Mutex;
use std::time::{Duration, Instant};

/// Takaro gives up on a request after 10 s.
const ANSWER_TIMEOUT: Duration = Duration::from_secs(8);
/// The addon reports every 2 s while a mission runs.
const ALIVE_FOR: Duration = Duration::from_secs(15);

pub const NO_MISSION: &str = "no mission is running on the server";

/// Hands one request to the game. False when the engine's callback queue is full or no callback is registered.
pub type Push = Box<dyn Fn(&str, &str) -> bool + Send + Sync>;

#[derive(Default)]
pub struct Link {
    push: Mutex<Option<Push>>,
    pending: Mutex<(u64, HashMap<u64, SyncSender<Result<Value, String>>>)>,
    last_tick: Mutex<Option<Instant>>,
}

impl Link {
    pub fn set_push(&self, push: Push) {
        *self.push.lock().unwrap_or_else(|e| e.into_inner()) = Some(push);
    }

    pub fn tick(&self) {
        *self.last_tick.lock().unwrap_or_else(|e| e.into_inner()) = Some(Instant::now());
    }

    pub fn mission_ended(&self) {
        *self.last_tick.lock().unwrap_or_else(|e| e.into_inner()) = None;
    }

    pub fn running(&self) -> bool {
        self.last_tick.lock().unwrap_or_else(|e| e.into_inner()).is_some_and(|t| t.elapsed() < ALIVE_FOR)
    }

    /// Runs `function` in the addon. Never call this from the game thread: it waits for the next frame.
    pub fn call(&self, function: &str, args: Value) -> Result<Value, Failure> {
        if !self.running() {
            return Err(Failure::game(NO_MISSION));
        }
        let (tx, rx) = sync_channel(1);
        let id = {
            let mut p = self.pending.lock().unwrap_or_else(|e| e.into_inner());
            p.0 += 1;
            let id = p.0;
            p.1.insert(id, tx);
            id
        };
        let until = Instant::now() + ANSWER_TIMEOUT;
        let data = serde_json::json!([id.to_string(), args]).to_string();
        let mut sent = false;
        while !sent && Instant::now() < until {
            sent = self.push.lock().unwrap_or_else(|e| e.into_inner()).as_ref().is_some_and(|push| push(function, &data));
            if !sent {
                std::thread::sleep(Duration::from_millis(20)); // the engine takes 100 callbacks per frame
            }
        }
        let answer = rx.recv_timeout(until.saturating_duration_since(Instant::now()));
        self.pending.lock().unwrap_or_else(|e| e.into_inner()).1.remove(&id);
        match answer {
            Ok(Ok(v)) => Ok(v),
            Ok(Err(e)) => Err(Failure::game(&e)),
            Err(_) => Err(Failure::game(&format!("the game did not answer '{function}' in time"))),
        }
    }

    pub fn answer(&self, id: u64, result: Result<Value, String>) {
        if let Some(tx) = self.pending.lock().unwrap_or_else(|e| e.into_inner()).1.remove(&id) {
            let _ = tx.try_send(result);
        }
    }
}
