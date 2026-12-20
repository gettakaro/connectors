//! The link to the game: requests wait here until the Metamod plugin takes them on the next server frame.
use crate::actions::Failure;
use serde_json::Value;
use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicUsize, Ordering::SeqCst};
use std::sync::mpsc::{sync_channel, SyncSender};
use std::sync::Mutex;
use std::time::{Duration, Instant};

/// Takaro gives up on a request after 10 s.
const ANSWER_TIMEOUT: Duration = Duration::from_secs(8);
/// The plugin reports every second while a map runs.
const ALIVE_FOR: Duration = Duration::from_secs(5);

#[derive(Default)]
struct Queue {
    last: u32,
    waiting: VecDeque<(u32, String)>,
    pending: HashMap<u32, SyncSender<Result<Value, String>>>,
}

#[derive(Default)]
pub struct Link {
    queue: Mutex<Queue>,
    /// Length of `waiting`, so that an idle server frame costs one atomic read.
    len: AtomicUsize,
    last_tick: Mutex<Option<Instant>>,
}

/// One request as lines. A line break inside an argument would start the next one.
fn pack(function: &str, args: &[&str]) -> String {
    let mut line = function.to_string();
    for a in args {
        line.push('\n');
        line.extend(a.chars().map(|c| if c == '\n' || c == '\r' || c == '\0' { ' ' } else { c }));
    }
    line
}

impl Link {
    fn lock(&self) -> std::sync::MutexGuard<'_, Queue> {
        self.queue.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn tick(&self) {
        *self.last_tick.lock().unwrap_or_else(|e| e.into_inner()) = Some(Instant::now());
    }

    pub fn running(&self) -> bool {
        self.last_tick.lock().unwrap_or_else(|e| e.into_inner()).is_some_and(|t| t.elapsed() < ALIVE_FOR)
    }

    fn push(&self, q: &mut Queue, id: u32, line: String) {
        q.waiting.push_back((id, line));
        self.len.store(q.waiting.len(), SeqCst);
    }

    /// Asks the game for something nobody waits for.
    pub fn send(&self, function: &str, args: &[&str]) {
        let mut q = self.lock();
        if q.waiting.len() < 200 {
            self.push(&mut q, 0, pack(function, args));
        }
    }

    /// Runs `function` in the plugin. Never call this from the game thread: it waits for the next frame.
    pub fn call(&self, function: &str, args: &[&str]) -> Result<Value, Failure> {
        let (tx, rx) = sync_channel(1);
        let id = {
            let mut q = self.lock();
            q.last = q.last % 0x7fff_0000 + 1;
            let id = q.last;
            q.pending.insert(id, tx);
            self.push(&mut q, id, pack(function, args));
            id
        };
        let answer = rx.recv_timeout(ANSWER_TIMEOUT);
        {
            // A request that was given up on must not run later: Takaro would do it again.
            let mut q = self.lock();
            q.pending.remove(&id);
            q.waiting.retain(|(i, _)| *i != id);
            self.len.store(q.waiting.len(), SeqCst);
        }
        match answer {
            Ok(Ok(v)) => Ok(v),
            Ok(Err(e)) => Err(Failure::game(&e)),
            Err(_) => Err(Failure::game(&format!("the game did not answer '{function}' in time"))),
        }
    }

    pub fn next(&self) -> Option<(u32, String)> {
        if self.len.load(SeqCst) == 0 {
            return None;
        }
        let mut q = self.lock();
        let next = q.waiting.pop_front();
        self.len.store(q.waiting.len(), SeqCst);
        next
    }

    pub fn answer(&self, id: u32, result: Result<Value, String>) {
        if let Some(tx) = self.lock().pending.remove(&id) {
            let _ = tx.try_send(result);
        }
    }
}
