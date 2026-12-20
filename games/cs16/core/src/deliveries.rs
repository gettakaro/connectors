//! Items that could not be handed over yet, because the player is dead or has no room for them (deliveries.json).
//! The game would let such an item vanish within a second, so it waits here until the player can have it.
use crate::players::write_atomic;
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Mutex;

type Waiting = BTreeMap<String, Vec<(String, i64)>>;

pub struct Deliveries {
    path: Option<PathBuf>,
    waiting: Mutex<Waiting>,
}

impl Deliveries {
    pub fn new(path: Option<PathBuf>) -> Self {
        let rows: Value = path.as_ref().and_then(|p| std::fs::read_to_string(p).ok()).and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default();
        let mut waiting = Waiting::new();
        for r in rows.as_array().into_iter().flatten() {
            if let (Some(id), Some(code), Some(n)) = (r["steamId"].as_str(), r["code"].as_str(), r["amount"].as_i64()) {
                waiting.entry(id.into()).or_default().push((code.into(), n));
            }
        }
        Deliveries { path, waiting: Mutex::new(waiting) }
    }

    fn change<T>(&self, work: impl FnOnce(&mut Waiting) -> T) -> (T, bool) {
        let mut w = self.waiting.lock().unwrap_or_else(|e| e.into_inner());
        let out = work(&mut w);
        let Some(path) = &self.path else { return (out, true) };
        let rows: Vec<Value> = w.iter().flat_map(|(id, l)| l.iter().map(move |(code, n)| json!({"steamId": id, "code": code, "amount": n}))).collect();
        (out, write_atomic(path, &serde_json::to_string_pretty(&rows).unwrap_or_default()))
    }

    fn put(&self, id: &str, code: &str, n: i64) -> bool {
        let put = |w: &mut Waiting| {
            let list = w.entry(id.into()).or_default();
            match list.iter_mut().find(|(c, _)| c == code) {
                Some(row) => row.1 += n,
                None => list.push((code.into(), n)),
            }
            list.retain(|(_, n)| *n > 0);
            w.retain(|_, l| !l.is_empty());
        };
        self.change(put).1
    }

    /// False when it could not be saved; then nothing was added.
    pub fn add(&self, id: &str, code: &str, amount: i64) -> bool {
        let saved = self.put(id, code, amount);
        if !saved {
            self.put(id, code, -amount);
        }
        saved
    }

    /// The player has it, so it stops waiting also when that cannot be saved.
    pub fn delivered(&self, id: &str, code: &str, amount: i64) {
        self.put(id, code, -amount);
    }

    pub fn of(&self, id: &str) -> Vec<(String, i64)> {
        self.waiting.lock().unwrap_or_else(|e| e.into_inner()).get(id).cloned().unwrap_or_default()
    }

    pub fn amount(&self, id: &str, code: &str) -> i64 {
        self.of(id).iter().find(|(c, _)| c == code).map_or(0, |(_, n)| *n)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn what_waits_survives_a_restart() {
        let path = std::env::temp_dir().join(format!("takaro-deliveries-{}.json", std::process::id()));
        let d = Deliveries::new(Some(path.clone()));
        assert!(d.add("a", "ak47", 1) && d.add("a", "ammo_9mm", 3) && d.add("a", "ammo_9mm", 1));
        d.delivered("a", "ak47", 1);
        let next = Deliveries::new(Some(path.clone()));
        assert_eq!(next.of("a"), [("ammo_9mm".to_string(), 4)]);
        next.delivered("a", "ammo_9mm", 4);
        assert!(Deliveries::new(Some(path.clone())).of("a").is_empty());
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn what_was_handed_over_is_gone_also_when_it_cannot_be_saved() {
        let file = std::env::temp_dir().join(format!("takaro-no-folder-{}", std::process::id()));
        std::fs::write(&file, "a file where the folder should be").unwrap();
        let mut d = Deliveries::new(None);
        assert!(d.add("a", "ak47", 3));
        d.path = Some(file.join("deliveries.json"));
        d.delivered("a", "ak47", 2);
        assert_eq!(d.amount("a", "ak47"), 1);
        assert!(!d.add("a", "ak47", 5) && d.amount("a", "ak47") == 1);
        std::fs::remove_file(file).unwrap();
    }
}
