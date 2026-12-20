//! The named places of the running map, from the map's own spawn points and zones.
use serde_json::{json, Value};

#[derive(Clone, Debug, PartialEq)]
pub struct Place {
    pub code: String,
    pub name: String,
    pub pos: [f64; 3],
}

/// Zones made of several blocks count as one place when they are this close (a site is at most this wide).
const SAME_PLACE: f64 = 700.0;

fn distance(a: &[f64; 3], b: &[f64; 3]) -> f64 {
    (0..3).map(|i| (a[i] - b[i]).powi(2)).sum::<f64>().sqrt()
}

/// `raw` is `[[entity class, x, y, z], ...]`.
pub fn places(map: &str, raw: &Value) -> Vec<Place> {
    let all = |classes: &[&str]| -> Vec<[f64; 3]> {
        raw.as_array()
            .into_iter()
            .flatten()
            .filter(|r| r[0].as_str().is_some_and(|c| classes.contains(&c)))
            .map(|r| [1, 2, 3].map(|i| r[i].as_f64().unwrap_or(0.0)))
            .collect()
    };
    let mut out = Vec::new();
    // One spawn point stands for the whole spawn area: the one nearest to the middle.
    for (class, code, name) in [
        ("info_player_deathmatch", "t_spawn", "Terrorist Spawn"),
        ("info_player_start", "ct_spawn", "Counter-Terrorist Spawn"),
        ("info_vip_start", "vip_spawn", "VIP Spawn"),
    ] {
        let points = all(&[class]);
        let mid = [0, 1, 2].map(|i| points.iter().map(|p| p[i]).sum::<f64>() / points.len().max(1) as f64);
        if let Some(pos) = points.into_iter().min_by(|a, b| distance(a, &mid).total_cmp(&distance(b, &mid))) {
            out.push(Place { code: format!("{map}:{code}"), name: name.into(), pos });
        }
    }
    for (classes, code, name, apart) in [
        (&["func_bomb_target", "info_bomb_target"][..], "bomb_site", "Bomb Site", SAME_PLACE),
        (&["hostage_entity", "monster_scientist"][..], "hostage", "Hostage", 0.0),
        (&["func_hostage_rescue", "info_hostage_rescue"][..], "rescue_zone", "Hostage Rescue Zone", SAME_PLACE),
        (&["func_vip_safetyzone"][..], "vip_safety", "VIP Safety Zone", SAME_PLACE),
        (&["func_escapezone"][..], "escape_zone", "Escape Zone", SAME_PLACE),
    ] {
        let mut found: Vec<[f64; 3]> = Vec::new();
        for p in all(classes) {
            if found.iter().all(|f| distance(f, &p) > apart) {
                found.push(p);
            }
        }
        let several = found.len() > 1;
        for (i, pos) in found.into_iter().enumerate() {
            let n = i + 1;
            out.push(Place { code: format!("{map}:{code}{}", if several { format!("_{n}") } else { String::new() }), name: if several { format!("{name} {n}") } else { name.into() }, pos });
        }
    }
    out
}

pub fn to_json(list: &[Place], position: impl Fn([f64; 3]) -> Value) -> Value {
    list.iter().map(|p| json!({"code": p.code, "name": p.name, "position": position(p.pos)})).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn spawns_and_zones_become_places() {
        let raw = json!([
            ["info_player_start", 0, 0, 0], ["info_player_start", 100, 0, 0], ["info_player_start", 210, 0, 0],
            ["func_bomb_target", 1000, 0, 0], ["func_bomb_target", 1100, 0, 0], ["func_bomb_target", 5000, 0, 0], ["light", 1, 1, 1],
        ]);
        let got: Vec<_> = places("de_x", &raw).into_iter().map(|p| (p.code, p.name, p.pos[0])).collect();
        let want = [("de_x:ct_spawn", "Counter-Terrorist Spawn", 100.0), ("de_x:bomb_site_1", "Bomb Site 1", 1000.0), ("de_x:bomb_site_2", "Bomb Site 2", 5000.0)];
        assert_eq!(got, want.map(|(c, n, x)| (c.to_string(), n.to_string(), x)));
    }
}
