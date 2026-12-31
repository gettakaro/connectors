//! The link to the game: Voxel Turf's external API, UDP datagrams to the game port that the game's Lua answers.
//!
//! The mirror of mod/takaro/scripts/takaro/link.lua. Every datagram to the game starts with the byte 103
//! (N_EXTERNAL) and the secret as a little-endian u32; the game's answers start with 103. The game answers only the
//! first address that reached it after a start, so the relay always uses the same local port. Datagrams over about
//! 8 kB are dropped by the engine, so messages travel in numbered parts that the other side acknowledges.
//!
//!   H <relayEpoch> [new]                  hello, every second; the game answers H <gameEpoch> <relayEpoch>.
//!                                         "new": the relay works for another Takaro game server, drop the queue
//!   D <epoch> <id> <part> <total> <text>  one part of a message
//!   A <epoch> <id> <part>                 acknowledgement of one part
use crate::actions::Failure;
use crate::log::{clip, Log};
use serde_json::Value;
use std::collections::{HashMap, HashSet, VecDeque};
use std::net::{SocketAddr, UdpSocket};
use std::sync::mpsc::{sync_channel, SyncSender};
use std::sync::atomic::{AtomicBool, Ordering::SeqCst};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

pub const N_EXTERNAL: u8 = 103;
const CHUNK: usize = 1000;
const HELLO_EVERY: Duration = Duration::from_secs(1);
const RESEND: Duration = Duration::from_millis(500);
/// The game is gone when it has not answered a hello for this long.
const QUIET: Duration = Duration::from_secs(6);
/// Takaro gives up on a request after 10 s.
const ANSWER_TIMEOUT: Duration = Duration::from_secs(8);
const MAX_QUEUE: usize = 500;

pub const NOT_CONNECTED: &str = "the game server is not connected to the Takaro relay (is it running, with the same secret?)";

/// What the link hands to the rest of the relay: one whole message from the game.
pub type OnMessage = Box<dyn Fn(&str, &str) + Send + Sync>;

struct Out {
    id: u64,
    parts: Vec<String>,
    acked: Vec<bool>,
    sent: Vec<Option<Instant>>,
}

#[derive(Default)]
struct State {
    queue: VecDeque<Out>,
    next_id: u64,
    inbox: HashMap<(String, u64), (usize, Vec<Option<String>>, Instant)>,
    done: HashSet<(String, u64)>,
    done_order: VecDeque<(String, u64)>,
    game_epoch: Option<String>,
    heard: Option<Instant>,
    next_call: u64,
    pending: HashMap<u64, SyncSender<Result<Value, String>>>,
}

pub struct Link {
    sock: UdpSocket,
    game: SocketAddr,
    secret: u32,
    epoch: String,
    log: Arc<Log>,
    state: Mutex<State>,
    /// Set while the relay works for another Takaro game server than the last time: every hello then asks the game
    /// to drop what it queued for the earlier one.
    fresh: AtomicBool,
}

impl Link {
    pub fn new(bind: SocketAddr, game: SocketAddr, secret: u32, log: Arc<Log>) -> std::io::Result<Arc<Link>> {
        let sock = UdpSocket::bind(bind)?;
        sock.set_read_timeout(Some(Duration::from_millis(50)))?;
        let epoch = crate::time::now_ms().to_string();
        Ok(Arc::new(Link { sock, game, secret, epoch, log, state: Mutex::default(), fresh: AtomicBool::new(false) }))
    }

    pub fn local_addr(&self) -> Option<SocketAddr> {
        self.sock.local_addr().ok()
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// See `fresh`: on until the game's hello shows it started over.
    pub fn set_fresh(&self, on: bool) {
        self.fresh.store(on, SeqCst);
    }

    pub fn is_fresh(&self) -> bool {
        self.fresh.load(SeqCst)
    }

    pub fn connected(&self) -> bool {
        self.lock().heard.is_some_and(|t| t.elapsed() < QUIET)
    }

    fn raw(&self, text: &str) {
        let mut d = Vec::with_capacity(5 + text.len());
        d.push(N_EXTERNAL);
        d.extend_from_slice(&self.secret.to_le_bytes());
        d.extend_from_slice(text.as_bytes());
        let _ = self.sock.send_to(&d, self.game);
    }

    /// Queues `<command>|<payload>` for the game.
    pub fn send(&self, command: &str, payload: &str) {
        let text = format!("{command}|{payload}");
        let mut s = self.lock();
        if s.queue.len() >= MAX_QUEUE {
            s.queue.pop_front();
        }
        s.next_id += 1;
        let id = s.next_id;
        let parts = split(&text, CHUNK);
        let n = parts.len();
        s.queue.push_back(Out { id, parts, acked: vec![false; n], sent: vec![None; n] });
        drop(s);
        self.flush();
    }

    fn flush(&self) {
        let mut frames = Vec::new();
        {
            let mut s = self.lock();
            if !s.heard.is_some_and(|t| t.elapsed() < QUIET) {
                return;
            }
            for m in s.queue.iter_mut() {
                let total = m.parts.len();
                for i in 0..total {
                    if !m.acked[i] && m.sent[i].is_none_or(|t| t.elapsed() >= RESEND) {
                        m.sent[i] = Some(Instant::now());
                        frames.push(format!("D {} {} {} {} {}", self.epoch, m.id, i + 1, total, m.parts[i]));
                    }
                }
            }
        }
        for f in frames {
            self.raw(&f);
        }
    }

    /// Runs `function` in the game's Lua with `args` and waits for its answer.
    pub fn call(&self, function: &str, args: Value) -> Result<Value, Failure> {
        if !self.connected() {
            return Err(Failure::game(NOT_CONNECTED));
        }
        let (tx, rx) = sync_channel(1);
        let id = {
            let mut s = self.lock();
            s.next_call += 1;
            let id = s.next_call;
            s.pending.insert(id, tx);
            id
        };
        self.send("req", &serde_json::json!([id, function, args]).to_string());
        let answer = rx.recv_timeout(ANSWER_TIMEOUT);
        self.lock().pending.remove(&id);
        match answer {
            Ok(Ok(v)) => Ok(v),
            Ok(Err(e)) => Err(Failure::game(&e)),
            Err(_) => Err(Failure::game(&format!("the game did not answer '{function}' in time"))),
        }
    }

    /// `<id>|ok|<json>` or `<id>|err|<text>`
    fn answer(&self, payload: &str) {
        let mut parts = payload.splitn(3, '|');
        let (Some(id), Some(status), Some(body)) = (parts.next().and_then(|i| i.parse::<u64>().ok()), parts.next(), parts.next()) else { return };
        let result = match status {
            "ok" => serde_json::from_str(body).map_err(|e| format!("unreadable answer from the game: {e}")),
            _ => Err(body.to_string()),
        };
        if let Some(tx) = self.lock().pending.remove(&id) {
            let _ = tx.try_send(result);
        }
    }

    /// One datagram from the game. Returns whole messages that completed.
    fn receive(&self, d: &[u8]) -> Vec<(String, String)> {
        let Some((&N_EXTERNAL, rest)) = d.split_first() else { return Vec::new() };
        let text = String::from_utf8_lossy(rest);
        let mut out = Vec::new();
        if let Some(h) = text.strip_prefix("H ") {
            let mut w = h.split(' ');
            let (game, relay) = (w.next().unwrap_or(""), w.next().unwrap_or(""));
            if relay != self.epoch {
                return out;
            }
            let mut s = self.lock();
            if s.game_epoch.as_deref() != Some(game) {
                if s.game_epoch.is_some() {
                    self.log.info("the game restarted");
                }
                s.game_epoch = Some(game.to_string());
                s.inbox.clear();
                for m in s.queue.iter_mut() {
                    m.sent.iter_mut().for_each(|t| *t = None);
                }
            }
            if s.heard.is_none_or(|t| t.elapsed() >= QUIET) {
                self.log.info("the game answers the relay");
            }
            s.heard = Some(Instant::now());
        } else if let Some(a) = text.strip_prefix("A ") {
            let w: Vec<&str> = a.split(' ').collect();
            if w.len() == 3 && w[0] == self.epoch {
                let (Ok(id), Ok(part)) = (w[1].parse::<u64>(), w[2].parse::<usize>()) else { return out };
                let mut s = self.lock();
                if let Some(qi) = s.queue.iter().position(|m| m.id == id) {
                    if let Some(a) = s.queue[qi].acked.get_mut(part.wrapping_sub(1)) {
                        *a = true;
                    }
                    if s.queue[qi].acked.iter().all(|a| *a) {
                        s.queue.remove(qi);
                    }
                }
            }
        } else if let Some(body) = text.strip_prefix("D ") {
            let mut w = body.splitn(5, ' ');
            let (Some(epoch), Some(id), Some(part), Some(total)) = (w.next(), w.next(), w.next(), w.next()) else { return out };
            let chunk = w.next().unwrap_or("");
            let (Ok(id), Ok(part), Ok(total)) = (id.parse::<u64>(), part.parse::<usize>(), total.parse::<usize>()) else { return out };
            if part == 0 || part > total || total > 4096 {
                return out;
            }
            self.raw(&format!("A {epoch} {id} {part}"));
            let key = (epoch.to_string(), id);
            let mut s = self.lock();
            s.heard = Some(Instant::now());
            if s.done.contains(&key) {
                return out;
            }
            let entry = s.inbox.entry(key.clone()).or_insert_with(|| (total, vec![None; total], Instant::now()));
            if entry.1.len() != total {
                return out;
            }
            entry.1[part - 1] = Some(chunk.to_string());
            if entry.1.iter().all(Option::is_some) {
                let whole: String = entry.1.iter().flatten().map(String::as_str).collect();
                s.inbox.remove(&key);
                s.done.insert(key.clone());
                s.done_order.push_back(key);
                if s.done_order.len() > 2000 {
                    if let Some(old) = s.done_order.pop_front() {
                        s.done.remove(&old);
                    }
                }
                let (cmd, payload) = whole.split_once('|').unwrap_or((whole.as_str(), ""));
                out.push((cmd.to_string(), payload.to_string()));
            }
        }
        out
    }

    /// The link's own thread: hello, receive, resend. Whole messages go to `on_message`, answers to `call`.
    pub fn start(self: &Arc<Self>, on_message: OnMessage) -> std::io::Result<std::thread::JoinHandle<()>> {
        let me = self.clone();
        std::thread::Builder::new().name("takaro-link".into()).spawn(move || {
            let mut buf = vec![0u8; 65536];
            let mut last_hello: Option<Instant> = None;
            let mut warned_at: Option<Instant> = None;
            loop {
                if last_hello.is_none_or(|t| t.elapsed() >= HELLO_EVERY) {
                    last_hello = Some(Instant::now());
                    let fresh = if me.fresh.load(SeqCst) { " new" } else { "" };
                    me.raw(&format!("H {}{fresh}", me.epoch));
                    let mut s = me.lock();
                    s.inbox.retain(|_, v| v.2.elapsed() < Duration::from_secs(60));
                    let quiet = !s.heard.is_some_and(|t| t.elapsed() < QUIET);
                    drop(s);
                    if quiet && warned_at.is_none_or(|t| t.elapsed() >= Duration::from_secs(60)) {
                        warned_at = Some(Instant::now());
                        me.log.warn(&format!("no answer from the game at {} yet. {NOT_CONNECTED}", me.game));
                    }
                }
                match me.sock.recv_from(&mut buf) {
                    Ok((n, from)) if from.ip() == me.game.ip() => {
                        for (cmd, payload) in me.receive(&buf[..n]) {
                            me.log.debug(&format!("GAME {cmd} {}", clip(&payload, 400)));
                            if cmd == "res" {
                                me.answer(&payload);
                            } else {
                                on_message(&cmd, &payload);
                            }
                        }
                    }
                    Ok(_) => {}
                    Err(e) if matches!(e.kind(), std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut) => {}
                    // Windows reports an ICMP "port unreachable" from the last send as an error on the next receive.
                    Err(e) if e.kind() == std::io::ErrorKind::ConnectionReset => {}
                    Err(e) => {
                        me.log.warn(&format!("UDP receive failed: {e}"));
                        std::thread::sleep(Duration::from_millis(200));
                    }
                }
                me.flush();
            }
        })
    }
}

/// Splits on character boundaries into pieces of at most `max` bytes.
fn split(text: &str, max: usize) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    for ch in text.chars() {
        if cur.len() + ch.len_utf8() > max {
            out.push(std::mem::take(&mut cur));
        }
        cur.push(ch);
    }
    if !cur.is_empty() || out.is_empty() {
        out.push(cur);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn split_keeps_characters_whole() {
        assert_eq!(split("", 4), vec![""]);
        assert_eq!(split("abcdefg", 3), vec!["abc", "def", "g"]);
        let parts = split("ééé", 3);
        assert_eq!(parts, vec!["é", "é", "é"]);
        assert!(parts.iter().all(|p| p.len() <= 3));
    }
}
