//! What the game has: the items a player can carry and the things a player can kill. Counter-Strike 1.6 keeps no list
//! of them, so they are written down here, with the names the game shows in its buy menu.
use serde_json::{json, Value};

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Kind {
    /// The game's weapon number (its bit in the player's weapon mask) and the slot it goes in.
    Weapon { id: u32, slot: Slot },
    /// Thrown weapons: several fit in one place, up to `max`.
    Grenade { id: u32, ammo: usize, max: i64 },
    /// One box: rounds in it, and the most rounds a player carries. `ammo` is the game's number for this ammo.
    Ammo { rounds: i64, max: i64, ammo: usize },
    Gear,
    Money,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Slot {
    Primary,
    Pistol,
    Knife,
    Bomb,
}

pub struct Item {
    pub code: &'static str,
    pub name: &'static str,
    /// The entity the game creates for it.
    pub class: &'static str,
    pub about: &'static str,
    pub kind: Kind,
}

const fn gun(id: u32, code: &'static str, class: &'static str, name: &'static str, about: &'static str) -> Item {
    Item { code, name, class, about, kind: Kind::Weapon { id, slot: Slot::Primary } }
}
const fn pistol(id: u32, code: &'static str, class: &'static str, name: &'static str) -> Item {
    Item { code, name, class, about: "Pistol", kind: Kind::Weapon { id, slot: Slot::Pistol } }
}
const fn grenade(id: u32, code: &'static str, class: &'static str, name: &'static str, ammo: usize, max: i64) -> Item {
    Item { code, name, class, about: "Grenade", kind: Kind::Grenade { id, ammo, max } }
}
const fn ammo(code: &'static str, name: &'static str, about: &'static str, rounds: i64, max: i64, ammo: usize) -> Item {
    Item { code, name, class: code, about, kind: Kind::Ammo { rounds, max, ammo } }
}

pub const ITEMS: &[Item] = &[
    pistol(17, "glock18", "weapon_glock18", "Glock 18"),
    pistol(16, "usp", "weapon_usp", "H&K USP .45 Tactical"),
    pistol(1, "p228", "weapon_p228", "SIG P228"),
    pistol(26, "deagle", "weapon_deagle", "Desert Eagle .50 AE"),
    pistol(11, "fiveseven", "weapon_fiveseven", "FN Five-Seven"),
    pistol(10, "elite", "weapon_elite", "Dual Beretta 96G Elite"),
    gun(21, "m3", "weapon_m3", "Benelli M3 Super 90", "Shotgun"),
    gun(5, "xm1014", "weapon_xm1014", "Benelli XM1014", "Shotgun"),
    gun(19, "mp5navy", "weapon_mp5navy", "H&K MP5 Navy", "Submachine gun"),
    gun(23, "tmp", "weapon_tmp", "Steyr TMP", "Submachine gun"),
    gun(30, "p90", "weapon_p90", "FN P90", "Submachine gun"),
    gun(7, "mac10", "weapon_mac10", "Ingram MAC-10", "Submachine gun"),
    gun(12, "ump45", "weapon_ump45", "H&K UMP45", "Submachine gun"),
    gun(28, "ak47", "weapon_ak47", "AK-47", "Rifle"),
    gun(27, "sg552", "weapon_sg552", "SIG SG-552 Commando", "Rifle"),
    gun(22, "m4a1", "weapon_m4a1", "Colt M4A1 Carbine", "Rifle"),
    gun(8, "aug", "weapon_aug", "Steyr AUG", "Rifle"),
    gun(14, "galil", "weapon_galil", "IMI Galil", "Rifle"),
    gun(15, "famas", "weapon_famas", "FAMAS", "Rifle"),
    gun(3, "scout", "weapon_scout", "Steyr Scout", "Sniper rifle"),
    gun(18, "awp", "weapon_awp", "AI Arctic Warfare/Magnum", "Sniper rifle"),
    gun(24, "g3sg1", "weapon_g3sg1", "H&K G3/SG-1", "Sniper rifle"),
    gun(13, "sg550", "weapon_sg550", "SIG SG-550 Sniper", "Sniper rifle"),
    gun(20, "m249", "weapon_m249", "FN M249 Para", "Machine gun"),
    grenade(4, "hegrenade", "weapon_hegrenade", "HE Grenade", 12, 1),
    grenade(25, "flashbang", "weapon_flashbang", "Flashbang", 11, 2),
    grenade(9, "smokegrenade", "weapon_smokegrenade", "Smoke Grenade", 13, 1),
    Item { code: "knife", name: "Knife", class: "weapon_knife", about: "Knife", kind: Kind::Weapon { id: 29, slot: Slot::Knife } },
    Item { code: "c4", name: "C4 Explosive", class: "weapon_c4", about: "Bomb, Terrorists only", kind: Kind::Weapon { id: 6, slot: Slot::Bomb } },
    Item { code: "kevlar", name: "Kevlar Vest", class: "item_kevlar", about: "Armor", kind: Kind::Gear },
    Item { code: "assaultsuit", name: "Kevlar Vest & Helmet", class: "item_assaultsuit", about: "Armor", kind: Kind::Gear },
    Item { code: "defuser", name: "Defuse Kit", class: "item_thighpack", about: "Counter-Terrorists only", kind: Kind::Gear },
    ammo("ammo_9mm", "9mm Parabellum Ammo", "Box of 30 rounds", 30, 120, 10),
    ammo("ammo_45acp", ".45 ACP Ammo", "Box of 12 rounds", 12, 100, 6),
    ammo("ammo_357sig", ".357 SIG Ammo", "Box of 13 rounds", 13, 52, 9),
    ammo("ammo_50ae", ".50 AE Ammo", "Box of 7 rounds", 7, 35, 8),
    ammo("ammo_57mm", "5.7mm Ammo", "Box of 50 rounds", 50, 100, 7),
    ammo("ammo_buckshot", "12 Gauge Ammo", "Box of 8 shells", 8, 32, 5),
    ammo("ammo_556nato", "5.56mm NATO Ammo", "Box of 30 rounds", 30, 90, 4),
    ammo("ammo_556natobox", "5.56mm Machine Gun Ammo", "Box of 30 rounds", 30, 200, 3),
    ammo("ammo_762nato", "7.62mm NATO Ammo", "Box of 30 rounds", 30, 90, 2),
    ammo("ammo_338magnum", ".338 Lapua Magnum Ammo", "Box of 10 rounds", 10, 30, 1),
    Item { code: "money", name: "Money", class: "", about: "Dollars for the buy menu", kind: Kind::Money },
];

/// Counter-Strike has no creatures: besides other players there are bots and hostages.
pub const ENTITIES: &[(&str, &str, &str)] =
    &[("bot_t", "Terrorist Bot", "hostile"), ("bot_ct", "Counter-Terrorist Bot", "hostile"), ("hostage", "Hostage", "friendly")];

/// The weapon bits of one slot, to know what has to make room.
pub fn slot_mask(slot: Slot) -> u32 {
    ITEMS.iter().fold(0, |mask, i| match i.kind {
        Kind::Weapon { id, slot: s } if s == slot => mask | 1 << id,
        _ => mask,
    })
}

/// An item by code, by the game's entity name, or by its display name.
pub fn find(wanted: &str) -> Option<&'static Item> {
    let w = wanted.trim();
    ITEMS.iter().find(|i| i.code.eq_ignore_ascii_case(w) || (!i.class.is_empty() && i.class.eq_ignore_ascii_case(w)) || i.name.eq_ignore_ascii_case(w))
}

/// The name of what killed somebody, from the kill message ("ak47", "grenade", "worldspawn", "door_rotating").
pub fn weapon_name(icon: &str) -> String {
    let known = match icon {
        "grenade" => Some("HE Grenade"),
        "worldspawn" | "world" => Some("World"),
        "trigger_hurt" => Some("Damage area"),
        "env_explosion" => Some("Explosion"),
        "func_vehicle" | "vehicle" | "tank" => Some("Vehicle"),
        _ => find(icon).map(|i| i.name),
    };
    if let Some(k) = known {
        return k.into();
    }
    // A name a server plugin made up: readable words are the best that can be done.
    let words = icon.trim_start_matches("weapon_").trim_start_matches("func_").replace('_', " ");
    let mut c = words.trim().chars();
    c.next().map(|f| f.to_uppercase().collect::<String>() + c.as_str()).unwrap_or_else(|| "Unknown weapon".into())
}

pub fn items_json() -> Value {
    ITEMS.iter().map(|i| json!({"code": i.code, "name": i.name, "description": i.about})).collect()
}

pub fn entities_json() -> Value {
    ENTITIES.iter().map(|(code, name, kind)| json!({"code": code, "name": name, "type": kind})).collect()
}

/// What the player carries, from what the plugin read in the game.
pub fn inventory(v: &Value) -> Value {
    let bits = v["weapons"].as_i64().unwrap_or(0) as u32;
    let rounds = |ammo: usize| v["ammo"][ammo].as_i64().unwrap_or(0);
    let armor = v["armor"].as_f64().unwrap_or(0.0) > 0.0;
    let helmet = v["helmet"] == true;
    ITEMS
        .iter()
        .filter_map(|i| {
            let amount = match i.kind {
                Kind::Weapon { id, .. } => i64::from(bits >> id & 1),
                Kind::Grenade { id, ammo, .. } if bits >> id & 1 == 1 => rounds(ammo).max(1),
                Kind::Grenade { .. } => 0,
                Kind::Ammo { rounds: box_of, ammo, .. } => rounds(ammo) / box_of,
                Kind::Money => v["money"].as_i64().unwrap_or(0),
                Kind::Gear => i64::from(match i.code {
                    "kevlar" => armor && !helmet,
                    "assaultsuit" => armor && helmet,
                    _ => v["defuser"] == true,
                }),
            };
            (amount > 0).then(|| json!({"code": i.code, "name": i.name, "amount": amount}))
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn codes_and_weapon_numbers_are_unique() {
        for (n, a) in ITEMS.iter().enumerate() {
            for b in &ITEMS[n + 1..] {
                assert!(a.code != b.code && a.name != b.name, "{} {}", a.code, b.code);
                if let (Kind::Weapon { id: x, .. } | Kind::Grenade { id: x, .. }, Kind::Weapon { id: y, .. } | Kind::Grenade { id: y, .. }) = (a.kind, b.kind) {
                    assert_ne!(x, y, "{} {}", a.code, b.code);
                }
            }
        }
        assert_eq!(slot_mask(Slot::Pistol).count_ones(), 6);
        assert_eq!(slot_mask(Slot::Primary).count_ones(), 18);
    }

    #[test]
    fn names_are_readable() {
        assert_eq!(weapon_name("ak47"), "AK-47");
        assert_eq!(weapon_name("grenade"), "HE Grenade");
        assert_eq!(weapon_name("laser_mine"), "Laser mine");
        assert_eq!(weapon_name(""), "Unknown weapon");
        assert_eq!(find("weapon_AWP").unwrap().code, "awp");
        assert_eq!(find("defuse kit").unwrap().class, "item_thighpack");
    }

    #[test]
    fn inventory_counts_what_the_player_sees() {
        let bits = 1 << 28 | 1 << 25 | 1 << 29;
        let v = json!({"weapons": bits, "ammo": [0, 0, 65, 0, 0, 0, 0, 0, 0, 0, 0, 2], "armor": 80, "helmet": true, "defuser": false, "money": 800});
        let got: Vec<(String, i64)> = inventory(&v).as_array().unwrap().iter().map(|r| (r["code"].as_str().unwrap().into(), r["amount"].as_i64().unwrap())).collect();
        let want = [("ak47", 1), ("flashbang", 2), ("knife", 1), ("assaultsuit", 1), ("ammo_762nato", 2), ("money", 800)];
        assert_eq!(got, want.map(|(c, n)| (c.to_string(), n)));
    }
}
