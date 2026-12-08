//! Items, entities and named places, read by the addon from the game config when the server starts.
use serde_json::{json, Value};
use std::collections::hash_map::Entry::Vacant;
use std::collections::HashMap;
use std::sync::Mutex;

#[derive(Clone, Debug, PartialEq)]
pub struct Entry {
    pub code: String,
    pub name: String,
    pub description: String,
}

#[derive(Clone, Debug)]
pub struct Place {
    pub name: String,
    pub pos: [f64; 3],
}

#[derive(Default)]
struct Data {
    items: Vec<Entry>,
    entities: Vec<Entry>,
    by_code: HashMap<String, usize>,
    entity_by_code: HashMap<String, usize>,
    places: Vec<Place>,
}

#[derive(Default)]
pub struct Catalog(Mutex<Data>);

/// Config text carries markup: "<br />" and other tags, and non-breaking spaces.
pub fn plain(text: &str) -> String {
    let mut out = String::new();
    let mut tag = false;
    for c in text.replace("\\n", " ").chars() {
        match c {
            '<' => {
                tag = true;
                out.push(' ');
            }
            '>' if tag => tag = false,
            _ if tag => {}
            '\u{a0}' | '\r' | '\n' | '\t' => out.push(' '),
            c => out.push(c),
        }
    }
    out.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn rows(v: &Value) -> impl Iterator<Item = Entry> + '_ {
    v.as_array().into_iter().flatten().filter_map(|r| {
        let s = |i: usize| r[i].as_str().unwrap_or("");
        let (code, name) = (s(0), plain(s(1)));
        (!code.is_empty() && !name.is_empty()).then(|| Entry { code: code.into(), name, description: plain(s(2)) })
    })
}

impl Catalog {
    fn lock(&self) -> std::sync::MutexGuard<'_, Data> {
        self.0.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn clear(&self) {
        *self.lock() = Data::default();
    }

    pub fn add_items(&self, v: &Value) {
        let d = &mut *self.lock();
        for e in rows(v) {
            let (at, key) = (d.items.len(), e.code.to_lowercase());
            if let Vacant(v) = d.by_code.entry(key) {
                v.insert(at);
                d.items.push(e);
            }
        }
    }

    /// Soldiers of every side share names ("Rifleman"), so the faction (the description) becomes part of the name.
    pub fn add_entities(&self, v: &Value) {
        let d = &mut *self.lock();
        for mut e in rows(v) {
            if !e.description.is_empty() {
                e.name = format!("{} ({})", e.name, e.description);
                e.description.clear();
            }
            let (at, key) = (d.entities.len(), e.code.to_lowercase());
            if let Vacant(v) = d.entity_by_code.entry(key) {
                v.insert(at);
                d.entities.push(e);
            }
        }
    }

    pub fn set_places(&self, v: &Value) {
        self.lock().places = v
            .as_array()
            .into_iter()
            .flatten()
            .map(|r| Place { name: plain(r[0].as_str().unwrap_or("")), pos: [1, 2, 3].map(|i| number(&r[i])) })
            .filter(|p| !p.name.is_empty())
            .collect();
    }

    pub fn counts(&self) -> (usize, usize, usize) {
        let d = self.lock();
        (d.items.len(), d.entities.len(), d.places.len())
    }

    /// An item by class name, or by its display name when only one item has it.
    pub fn find_item(&self, wanted: &str) -> Option<Entry> {
        let d = self.lock();
        if let Some(e) = d.by_code.get(&wanted.trim().to_lowercase()).and_then(|i| d.items.get(*i)) {
            return Some(e.clone());
        }
        let mut hits = d.items.iter().filter(|e| e.name.eq_ignore_ascii_case(wanted.trim()));
        let first = hits.next().cloned();
        if hits.next().is_some() {
            return None;
        }
        first
    }

    pub fn item_name(&self, code: &str) -> Option<String> {
        let d = self.lock();
        d.by_code.get(&code.to_lowercase()).and_then(|i| d.items.get(*i)).map(|e| e.name.clone())
    }

    pub fn entity_name(&self, code: &str) -> Option<String> {
        let d = self.lock();
        d.entity_by_code.get(&code.to_lowercase()).and_then(|i| d.entities.get(*i)).map(|e| e.name.clone())
    }

    pub fn items_json(&self) -> Value {
        list(&self.lock().items)
    }

    pub fn entities_json(&self) -> Value {
        list(&self.lock().entities)
    }

    pub fn places(&self) -> Vec<Place> {
        self.lock().places.clone()
    }
}

fn list(entries: &[Entry]) -> Value {
    entries
        .iter()
        .map(|e| {
            let mut o = json!({"code": e.code, "name": e.name});
            if !e.description.is_empty() {
                o["description"] = json!(e.description);
            }
            o
        })
        .collect()
}

/// SQF numbers print with 6 digits, so the addon sends coordinates as text.
pub fn number(v: &Value) -> f64 {
    v.as_f64().or_else(|| v.as_str()?.trim().parse().ok()).filter(|n: &f64| n.is_finite()).unwrap_or(0.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_readable_and_found() {
        let c = Catalog::default();
        c.add_items(&json!([["30Rnd_x", "6.5 mm 30Rnd", "Caliber: 6.5 mm<br />Rounds: 30"], ["A", "Same", ""], ["B", "Same", ""], ["", "x", ""], ["C", "", ""]]));
        c.add_entities(&json!([["B_Soldier_F", "Rifleman", "NATO"], ["Sheep_random_F", "Sheep", ""]]));
        assert_eq!(c.counts().0, 3);
        assert_eq!(c.find_item("30RND_X").unwrap().description, "Caliber: 6.5 mm Rounds: 30");
        assert_eq!(c.find_item("6.5 mm 30rnd").unwrap().code, "30Rnd_x");
        assert!(c.find_item("Same").is_none(), "an ambiguous name is refused");
        assert_eq!(c.entity_name("b_soldier_f").unwrap(), "Rifleman (NATO)");
        assert_eq!(c.entity_name("Sheep_random_F").unwrap(), "Sheep");
    }
}
