//! The Takaro connection: connect, identify, heartbeat, reconnect, numbered events. Knows nothing about the game.
//!
//! One thread owns the socket. It reads with a short timeout and sends whatever other threads queued in between.
//! On protocol v1 every event carries this process's streamId and a growing seq, and stays buffered until Takaro's
//! eventAck covers it; after a reconnect it is sent again with the same seq.
use crate::actions::Failure;
use crate::log::{clip, Log};
use serde_json::{json, Value};
use std::collections::VecDeque;
use std::io::{ErrorKind, Read, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, Ordering::SeqCst};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tungstenite::{Message, WebSocket};

const POLL: Duration = Duration::from_millis(25);
const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
const OUTBOX: usize = 500;
pub const POSITIONS_EVERY: Duration = Duration::from_secs(3);
const POSITIONS_ACK: Duration = Duration::from_secs(30);

pub struct Options {
    pub url: String,
    /// The identify payload without protocolVersions and capabilities.
    pub identify: Value,
    pub ping_every: Duration,
    /// No frame from Takaro for this long: the link is dead even if TCP says it is open.
    pub silence: Duration,
    pub identify_deadline: Duration,
    /// A connection identified for this long resets the backoff.
    pub stable_after: Duration,
    pub max_backoff: Duration,
}

impl Options {
    pub fn new(url: &str, identify: Value) -> Self {
        Options {
            url: url.into(),
            identify,
            ping_every: Duration::from_secs(10),
            silence: Duration::from_secs(30),
            identify_deadline: Duration::from_secs(20),
            stable_after: Duration::from_secs(10),
            max_backoff: Duration::from_secs(60),
        }
    }
}

/// What the client needs from the rest of the connector.
pub trait Handler: Send + Sync + 'static {
    fn capabilities(&self) -> Value;
    fn request(&self, client: Arc<Client>, reply: ReplyTo, action: String, args: Value);
    fn identified(&self, _game_server_id: &str) {}
}

/// The request a reply belongs to. A reply for an earlier connection is dropped.
#[derive(Clone)]
pub struct ReplyTo {
    epoch: u64,
    request_id: Value,
}

struct Event {
    seq: u64,
    kind: String,
    data: Value,
}

#[derive(Default)]
struct Shared {
    /// Taken from the queues, not yet on the wire.
    sending: bool,
    epoch: u64,
    identified: bool,
    version: i64,
    seq: u64,
    frames: VecDeque<String>,
    outbox: VecDeque<Event>,
    unacked: VecDeque<Event>,
    dropped: u64,
    positions: Positions,
}

/// Live positions are only worth sending while they are fresh: they have their own stream, one at a time, never repeated.
#[derive(Default)]
struct Positions {
    stream_id: String,
    seq: u64,
    next: Option<Instant>,
    /// When the snapshot Takaro has not acknowledged yet was sent.
    pending: Option<Instant>,
}

pub struct Client {
    opt: Options,
    log: Arc<Log>,
    stream_id: String,
    shared: Mutex<Shared>,
    stopping: AtomicBool,
}

trait Stream: Read + Write + Send {
    /// The handle that reads. On Windows a read timeout set on a clone of it has no effect.
    fn tcp(&self) -> &TcpStream;
}
impl Stream for TcpStream {
    fn tcp(&self) -> &TcpStream {
        self
    }
}
impl Stream for rustls::StreamOwned<rustls::ClientConnection, TcpStream> {
    fn tcp(&self) -> &TcpStream {
        &self.sock
    }
}
type Socket = WebSocket<Box<dyn Stream>>;

pub fn random_bytes<const N: usize>() -> [u8; N] {
    use ring::rand::SecureRandom;
    let mut b = [0u8; N];
    let _ = ring::rand::SystemRandom::new().fill(&mut b);
    b
}

fn uuid() -> String {
    let mut b = random_bytes::<16>();
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    let h: String = b.iter().map(|x| format!("{x:02x}")).collect();
    format!("{}-{}-{}-{}-{}", &h[..8], &h[8..12], &h[12..16], &h[16..20], &h[20..])
}

/// The wait before attempt `failures` + 1. After a stable connection the first retry comes almost at once.
pub fn backoff(failures: u32, random01: f64, max: Duration) -> Duration {
    if failures == 0 {
        return Duration::from_millis(50 + (300.0 * random01) as u64);
    }
    let ceiling = (1000.0 * 2f64.powi(failures.min(16) as i32)).min(max.as_millis() as f64);
    Duration::from_millis((ceiling / 2.0 + ceiling / 2.0 * random01) as u64)
}

impl Client {
    pub fn new(opt: Options, log: Arc<Log>) -> Arc<Client> {
        Arc::new(Client { opt, log, stream_id: uuid(), shared: Mutex::default(), stopping: AtomicBool::new(false) })
    }

    pub fn start(self: &Arc<Self>, handler: Arc<dyn Handler>) -> std::io::Result<std::thread::JoinHandle<()>> {
        let me = self.clone();
        std::thread::Builder::new().name("takaro-ws".into()).spawn(move || me.run(handler))
    }

    pub fn stop(&self) {
        self.stopping.store(true, SeqCst);
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, Shared> {
        self.shared.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn identified(&self) -> bool {
        self.lock().identified
    }

    pub fn reply(&self, to: &ReplyTo, result: Result<Value, Failure>) {
        let mut s = self.lock();
        if !s.identified || s.epoch != to.epoch {
            return;
        }
        let frame = match result {
            Ok(payload) => json!({"type": "response", "requestId": to.request_id, "payload": payload}),
            Err(f) if s.version >= 1 => {
                json!({"type": "response", "requestId": to.request_id, "payload": null, "error": {"code": f.code, "message": f.message}})
            }
            Err(f) => json!({"type": "error", "requestId": to.request_id, "payload": {"error": f.message}}),
        };
        s.frames.push_back(frame.to_string());
    }

    /// Queues an event. While Takaro is away the newest OUTBOX events are kept.
    pub fn event(&self, kind: &str, data: Value) {
        let mut s = self.lock();
        if s.outbox.len() >= OUTBOX {
            // Log lines are the ones to lose, not joins, chat and kills.
            let victim = s.outbox.iter().position(|e| e.kind == "log").unwrap_or(0);
            s.outbox.remove(victim);
            s.dropped += 1;
        }
        s.outbox.push_back(Event { seq: 0, kind: kind.into(), data });
    }

    /// Sends a snapshot of live positions when one is due: protocol v1 only, the last one acknowledged at least 3 s ago.
    pub fn positions(&self, data: impl FnOnce() -> Value) {
        let mut s = self.lock();
        let now = Instant::now();
        let waiting = s.positions.pending.is_some_and(|t| now - t < POSITIONS_ACK);
        if !s.identified || s.version < 1 || waiting || s.positions.next.is_some_and(|t| now < t) {
            return;
        }
        s.positions.seq += 1;
        s.positions.pending = Some(now);
        s.positions.next = Some(now + POSITIONS_EVERY);
        let frame = json!({"type": "gameEvent", "payload": {"type": "player-positions", "data": data(), "streamId": s.positions.stream_id, "seq": s.positions.seq}});
        s.frames.push_back(frame.to_string());
    }

    /// Tells Takaro the capabilities changed (the map became ready). Ignored on protocol v0.
    pub fn send_capabilities(&self, capabilities: Value) {
        let mut s = self.lock();
        if s.identified && s.version >= 1 {
            s.frames.push_back(json!({"type": "capabilities", "requestId": uuid(), "payload": {"capabilities": capabilities}}).to_string());
        }
    }

    /// True once everything queued has left (and on v1 was acknowledged).
    pub fn drained(&self) -> bool {
        let s = self.lock();
        !s.sending && s.frames.is_empty() && s.outbox.is_empty() && s.unacked.is_empty()
    }

    fn run(self: Arc<Self>, handler: Arc<dyn Handler>) {
        let mut failures = 0u32;
        while !self.stopping.load(SeqCst) {
            let mut identified_at = None;
            if let Err(why) = self.session(&handler, &mut identified_at) {
                if !self.stopping.load(SeqCst) {
                    self.log.warn(&format!("connection ended: {}", clip(&why, 400)));
                }
            }
            {
                let mut s = self.lock();
                s.identified = false;
                s.frames.clear();
            }
            if identified_at.is_some_and(|t: Instant| t.elapsed() >= self.opt.stable_after) {
                failures = 0;
            }
            let r = f64::from(u16::from_le_bytes(random_bytes::<2>())) / 65536.0;
            let wait = backoff(failures, r, self.opt.max_backoff);
            failures += 1;
            if self.stopping.load(SeqCst) {
                return;
            }
            self.log.info(&format!("reconnecting in {:.2}s (attempt {failures})", wait.as_secs_f64()));
            let until = Instant::now() + wait;
            while Instant::now() < until && !self.stopping.load(SeqCst) {
                std::thread::sleep(POLL);
            }
        }
    }

    fn session(self: &Arc<Self>, handler: &Arc<dyn Handler>, identified_at: &mut Option<Instant>) -> Result<(), String> {
        let mut ws = connect(&self.opt.url)?;
        ws.get_ref().tcp().set_read_timeout(Some(POLL)).map_err(|e| e.to_string())?;
        let epoch = {
            let mut s = self.lock();
            s.epoch += 1;
            s.version = 0;
            s.epoch
        };
        let mut hello = self.opt.identify.clone();
        hello["protocolVersions"] = json!([0, 1]);
        hello["capabilities"] = handler.capabilities();
        send(&mut ws, json!({"type": "identify", "payload": hello}).to_string())?;
        self.log.info(&format!("connected to {}, identify sent", self.opt.url));

        let opened = Instant::now();
        let mut last_in = Instant::now();
        let mut last_ping = Instant::now();
        while !self.stopping.load(SeqCst) {
            match ws.read() {
                Ok(Message::Text(text)) => {
                    last_in = Instant::now();
                    if self.frame(handler, epoch, text.as_str())? {
                        *identified_at = Some(Instant::now());
                        last_ping = Instant::now();
                    }
                }
                Ok(Message::Close(c)) => return Err(format!("Takaro closed the connection ({c:?})")),
                Ok(_) => last_in = Instant::now(),
                Err(tungstenite::Error::Io(e)) if matches!(e.kind(), ErrorKind::WouldBlock | ErrorKind::TimedOut | ErrorKind::Interrupted) => {}
                Err(e) => return Err(e.to_string()),
            }
            if identified_at.is_none() {
                if opened.elapsed() > self.opt.identify_deadline {
                    return Err("no answer to identify".into());
                }
                continue;
            }
            if last_in.elapsed() > self.opt.silence {
                return Err(format!("no frame from Takaro for {}s, closing the dead link", last_in.elapsed().as_secs()));
            }
            if last_ping.elapsed() >= self.opt.ping_every {
                last_ping = Instant::now();
                send(&mut ws, "{\"type\":\"ping\"}".into())?;
            }
            for frame in self.outgoing() {
                self.log.debug(&format!("SEND {}", clip(&frame, 600)));
                send(&mut ws, frame)?;
            }
            self.lock().sending = false;
        }
        let _ = ws.close(None);
        let _ = ws.flush();
        Ok(())
    }

    /// Takes the queued replies and events; numbers the events on v1.
    fn outgoing(&self) -> Vec<String> {
        let mut s = self.lock();
        let mut out: Vec<String> = s.frames.drain(..).collect();
        while let Some(mut e) = s.outbox.pop_front() {
            if s.version >= 1 {
                s.seq += 1;
                e.seq = s.seq;
                out.push(self.event_frame(&e));
                s.unacked.push_back(e);
                if s.unacked.len() > OUTBOX {
                    s.unacked.pop_front();
                    s.dropped += 1;
                }
            } else {
                out.push(json!({"type": "gameEvent", "payload": {"type": e.kind, "data": e.data}}).to_string());
            }
        }
        s.sending = !out.is_empty();
        out
    }

    fn event_frame(&self, e: &Event) -> String {
        json!({"type": "gameEvent", "payload": {"type": e.kind, "data": e.data, "streamId": self.stream_id, "seq": e.seq}}).to_string()
    }

    /// Handles one frame. True when it confirmed the identify.
    fn frame(self: &Arc<Self>, handler: &Arc<dyn Handler>, epoch: u64, text: &str) -> Result<bool, String> {
        let Ok(msg) = serde_json::from_str::<Value>(text) else {
            self.log.warn(&format!("unreadable frame: {}", clip(text, 200)));
            return Ok(false);
        };
        let kind = msg["type"].as_str().unwrap_or("");
        if kind != "pong" {
            self.log.debug(&format!("RECV {}", clip(text, 600)));
        }
        match kind {
            "identifyResponse" => {
                let payload = &msg["payload"];
                let err = [&payload["error"], &msg["error"]].into_iter().find(|e| !e.is_null());
                if let Some(err) = err {
                    let why = err["message"].as_str().or(err.as_str()).map(String::from).unwrap_or_else(|| err.to_string());
                    let code = err["code"].as_str().unwrap_or("");
                    let hint = if code == "conflict" || err["http"] == 409 || why.contains("409") {
                        " - choose another SERVER_NAME, or use that server's IDENTITY_TOKEN"
                    } else if why.contains("401") || why.contains("403") {
                        " - check REGISTRATION_TOKEN"
                    } else {
                        ""
                    };
                    self.log.error(&format!("Takaro rejected identify: {}{hint}", clip(&why, 300)));
                    return Err("identify rejected".into());
                }
                let id = payload["gameServerId"].as_str().unwrap_or("").to_string();
                let version = {
                    let mut s = self.lock();
                    s.version = i64::from(payload["protocolVersion"].as_i64() == Some(1));
                    s.identified = true;
                    s.positions = Positions { stream_id: uuid(), ..Default::default() };
                    if s.version >= 1 {
                        let again: Vec<String> = s.unacked.iter().map(|e| self.event_frame(e)).collect();
                        s.frames.extend(again);
                    } else {
                        s.unacked.clear();
                    }
                    if s.dropped > 0 {
                        self.log.warn(&format!("{} events were dropped while Takaro was away", s.dropped));
                        s.dropped = 0;
                    }
                    s.version
                };
                self.log.info(&format!("identified as game server {id}, protocol version {version}"));
                handler.identified(&id);
                return Ok(true);
            }
            "request" => {
                let reply = ReplyTo { epoch, request_id: msg["requestId"].clone() };
                let action = msg["payload"]["action"].as_str().unwrap_or("").to_string();
                handler.request(self.clone(), reply, action, msg["payload"]["args"].clone());
            }
            "eventAck" => {
                let p = &msg["payload"];
                {
                    let mut s = self.lock();
                    if p["streamId"].as_str() == Some(&s.positions.stream_id) && p["upTo"].as_u64() == Some(s.positions.seq) {
                        s.positions.pending = None;
                        // Takaro measures from arrival, so count from its answer: the way there takes a different time each time.
                        s.positions.next = Some(Instant::now() + POSITIONS_EVERY);
                    }
                }
                if p["streamId"].as_str() == Some(&self.stream_id) {
                    if let Some(up_to) = p["upTo"].as_u64() {
                        self.lock().unacked.retain(|e| e.seq > up_to);
                    }
                }
            }
            "ping" => self.lock().frames.push_back("{\"type\":\"pong\"}".into()),
            "eventError" | "error" => self.log.warn(&format!("Takaro reported: {}", clip(text, 600))),
            "capabilitiesResponse" if !msg["error"].is_null() => {
                self.log.error(&format!("Takaro rejected the capabilities: {}", clip(&msg["error"].to_string(), 400)))
            }
            _ => {}
        }
        Ok(false)
    }
}

fn send(ws: &mut Socket, text: String) -> Result<(), String> {
    ws.send(Message::Text(text)).map_err(|e| format!("send failed: {e}"))
}

fn connect(url: &str) -> Result<Socket, String> {
    let (tls, rest) = match url.split_once("://") {
        Some(("wss", r)) => (true, r),
        Some(("ws", r)) => (false, r),
        _ => return Err(format!("TAKARO_WS_URL '{url}' must start with wss://")),
    };
    let authority = rest.split('/').next().unwrap_or("");
    let (host, port) = match authority.rsplit_once(':') {
        Some((h, p)) => (h, p.parse::<u16>().map_err(|_| "bad port in TAKARO_WS_URL".to_string())?),
        None => (authority, if tls { 443 } else { 80 }),
    };
    let mut addrs: Vec<_> = (host, port).to_socket_addrs().map_err(|e| format!("cannot resolve {host}: {e}"))?.collect();
    addrs.sort_by_key(|a| a.is_ipv6());
    let mut last = format!("{host} has no address");
    let tcp = addrs
        .iter()
        .find_map(|a| TcpStream::connect_timeout(a, CONNECT_TIMEOUT).map_err(|e| last = format!("cannot connect to {host}: {e}")).ok())
        .ok_or_else(|| last.clone())?;
    let io = |e: std::io::Error| e.to_string();
    tcp.set_nodelay(true).map_err(io)?;
    tcp.set_read_timeout(Some(CONNECT_TIMEOUT)).map_err(io)?;
    tcp.set_write_timeout(Some(CONNECT_TIMEOUT)).map_err(io)?;
    let stream: Box<dyn Stream> = if tls {
        let roots = rustls::RootCertStore { roots: webpki_roots::TLS_SERVER_ROOTS.to_vec() };
        #[allow(deprecated)] // ring builds for both platforms without cmake or nasm
        let provider = rustls::crypto::ring::default_provider();
        let config = rustls::ClientConfig::builder_with_provider(Arc::new(provider))
            .with_safe_default_protocol_versions()
            .map_err(|e| e.to_string())?
            .with_root_certificates(roots)
            .with_no_client_auth();
        let name = rustls::pki_types::ServerName::try_from(host.to_string()).map_err(|e| e.to_string())?;
        let conn = rustls::ClientConnection::new(Arc::new(config), name).map_err(|e| e.to_string())?;
        Box::new(rustls::StreamOwned::new(conn, tcp))
    } else {
        Box::new(tcp)
    };
    let (ws, _) = tungstenite::client(url, stream).map_err(|e| format!("WebSocket handshake with {host} failed: {e}"))?;
    Ok(ws)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn backoff_is_fast_once_then_grows_to_the_cap() {
        let max = Duration::from_secs(60);
        assert!(backoff(0, 0.99, max) < Duration::from_millis(350));
        assert_eq!(backoff(1, 0.0, max), Duration::from_secs(1));
        assert!(backoff(3, 0.0, max) >= Duration::from_secs(4));
        assert!(backoff(30, 0.999, max) <= max);
    }
}
