//! The world map. Voxel Turf draws its own minimap colours for the top block of every column; the mod samples them
//! chunk by chunk (the chunks players have loaded, and the rest of the world slowly in the background) and sends one
//! colour per block. The relay keeps the picture on disk and cuts tiles from it on request. Protocol v1 only; one
//! Dimension, the world the server runs.
use crate::actions::Failure;
use crate::log::Log;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

const TILE: usize = 256;
/// Unexplored ground: dark grey, so a half-drawn map reads as unexplored, not as sea.
const UNKNOWN: [u8; 3] = [38, 40, 44];
/// Part of the file name: raise it when the stored format changes.
const FORMAT: u32 = 1;

struct World {
    id: String,
    name: String,
    xmin: i64,
    zmin: i64,
    /// Blocks per side of the picture: the world's larger side, rounded up to a power of two (at least one tile).
    side: usize,
    rgb: Vec<u8>,
    known: Vec<bool>,
    dirty: bool,
    tiles: HashMap<(u32, usize, usize), Vec<u8>>,
}

impl World {
    /// The deepest zoom shows two pixels per block.
    fn max_zoom(&self) -> u32 {
        (self.side * 2 / TILE).trailing_zeros()
    }
}

pub struct Map {
    dir: Option<PathBuf>,
    log: Arc<Log>,
    world: Mutex<Option<World>>,
}

/// Takaro ids allow letters, digits and _ . : -
fn dimension_id(name: &str) -> String {
    let id: String = name.chars().map(|c| if c.is_ascii_alphanumeric() || "_.-".contains(c) { c } else { '_' }).take(64).collect();
    if id.is_empty() { "world".into() } else { id }
}

impl Map {
    pub fn new(dir: Option<PathBuf>, log: Arc<Log>) -> Self {
        Map { dir, log, world: Mutex::new(None) }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, Option<World>> {
        self.world.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn file(&self, id: &str, xmin: i64, zmin: i64, side: usize) -> Option<PathBuf> {
        Some(self.dir.as_ref()?.join(format!("{}_{xmin}_{zmin}_{side}-{FORMAT}.rgb", id.to_lowercase())))
    }

    /// The game told the relay which world it runs and its bounds (blocks). True when that changed the map.
    pub fn select(&self, name: &str, xmin: i64, xmax: i64, zmin: i64, zmax: i64) -> bool {
        let size = (xmax - xmin).max(zmax - zmin);
        if size <= 0 || size > 1 << 15 {
            return false;
        }
        let id = dimension_id(name);
        let side = (size as usize).next_power_of_two().max(TILE);
        if self.lock().as_ref().is_some_and(|w| w.id == id && w.xmin == xmin && w.zmin == zmin && w.side == side) {
            return false;
        }
        let mut rgb = vec![0u8; side * side * 3];
        let mut known = vec![false; side * side];
        let saved = self.file(&id, xmin, zmin, side).and_then(|f| std::fs::read(f).ok());
        match saved {
            Some(b) if b.len() == side * side * 4 => {
                for i in 0..side * side {
                    rgb[i * 3..i * 3 + 3].copy_from_slice(&b[i * 4..i * 4 + 3]);
                    known[i] = b[i * 4 + 3] != 0;
                }
            }
            _ => {}
        }
        let drawn = known.iter().filter(|k| **k).count();
        self.log.info(&format!("map: world {name}, {side}x{side} blocks, {drawn} already drawn"));
        *self.lock() = Some(World { id, name: name.into(), xmin, zmin, side, rgb, known, dirty: false, tiles: HashMap::new() });
        true
    }

    pub fn dimension(&self) -> Option<String> {
        self.lock().as_ref().map(|w| w.id.clone())
    }

    pub fn capability(&self) -> Option<Value> {
        let guard = self.lock();
        let w = guard.as_ref()?;
        let span = |min: i64| json!({"min": min, "max": min + w.side as i64});
        Some(json!({"name": "map", "parameters": {"dimensions": [{
            "id": w.id,
            "name": w.name,
            // the game's own map: z runs to the right, x runs up
            "axes": {"horizontal": {"field": "z", "direction": "right"}, "vertical": {"field": "x", "direction": "up"}},
            "bounds": {"horizontal": span(w.zmin), "vertical": span(w.xmin)},
            "source": {"type": "tiled", "tileSize": TILE, "minZoom": 0, "maxZoom": w.max_zoom()},
        }]}}))
    }

    /// One sampled area: its corner in blocks, its size and one "rrggbb" per block, row by row (z), then x.
    pub fn area(&self, x0: i64, z0: i64, xs: usize, zs: usize, hex: &str) {
        let mut guard = self.lock();
        let Some(w) = guard.as_mut() else { return };
        let hex = hex.as_bytes();
        if xs == 0 || zs == 0 || xs > 256 || zs > 256 || hex.len() < xs * zs * 6 {
            return;
        }
        let nib = |c: u8| match c {
            b'0'..=b'9' => c - b'0',
            b'a'..=b'f' => c - b'a' + 10,
            b'A'..=b'F' => c - b'A' + 10,
            _ => 0,
        };
        for dz in 0..zs {
            for dx in 0..xs {
                let (bx, bz) = (x0 + dx as i64 - w.xmin, z0 + dz as i64 - w.zmin);
                if bx < 0 || bz < 0 || bx >= w.side as i64 || bz >= w.side as i64 {
                    continue;
                }
                let i = bz as usize * w.side + bx as usize;
                let h = &hex[(dz * xs + dx) * 6..];
                for c in 0..3 {
                    w.rgb[i * 3 + c] = nib(h[c * 2]) << 4 | nib(h[c * 2 + 1]);
                }
                w.known[i] = true;
            }
        }
        w.dirty = true;
    }

    /// Saves a changed picture and forgets the tiles cut from the old one. Runs on the housekeeping thread.
    pub fn flush(&self) {
        let (bytes, path) = {
            let mut guard = self.lock();
            let Some(w) = guard.as_mut().filter(|w| w.dirty) else { return };
            w.dirty = false;
            w.tiles.clear();
            let mut b = vec![0u8; w.side * w.side * 4];
            for i in 0..w.side * w.side {
                b[i * 4..i * 4 + 3].copy_from_slice(&w.rgb[i * 3..i * 3 + 3]);
                b[i * 4 + 3] = u8::from(w.known[i]);
            }
            (b, self.file(&w.id, w.xmin, w.zmin, w.side))
        };
        if let Some(p) = path {
            let tmp = p.with_extension("tmp");
            if let Err(e) = std::fs::write(&tmp, bytes).and_then(|_| std::fs::rename(&tmp, &p)) {
                self.log.warn(&format!("map: cannot save {}: {e}", p.display()));
            }
        }
    }

    pub fn tile(&self, dimension: Option<&str>, zoom: i64, x: i64, y: i64) -> Result<Vec<u8>, Failure> {
        let mut guard = self.lock();
        let w = guard.as_mut().ok_or_else(|| Failure::not_found("the map is not ready yet"))?;
        if dimension.is_some_and(|d| !d.is_empty() && d != w.id) {
            return Err(Failure::not_found(&format!("no map for dimension '{}'", dimension.unwrap_or(""))));
        }
        let max = i64::from(w.max_zoom());
        if !(0..=max).contains(&zoom) || x < 0 || y < 0 || x >= 1 << zoom || y >= 1 << zoom {
            return Err(Failure::args(&format!("tile {zoom}/{x}/{y} is outside zoom 0-{max}")));
        }
        let key = (zoom as u32, x as usize, y as usize);
        if let Some(t) = w.tiles.get(&key) {
            return Ok(t.clone());
        }
        let png = encode(&cut(w, key.0, key.1, key.2)).map_err(|e| Failure::new("internal", &format!("cannot draw the tile: {e}")))?;
        if w.tiles.len() > 2048 {
            w.tiles.clear();
        }
        w.tiles.insert(key, png.clone());
        Ok(png)
    }
}

/// One tile: every pixel is the average of the blocks it covers, or one block drawn larger when zoomed in.
/// Drawn like the game's own map: z to the right, x up (the top row is the highest x).
fn cut(w: &World, zoom: u32, tx: usize, ty: usize) -> Vec<u8> {
    // Blocks per tile side at this zoom, and per pixel (in 1/256 to allow two pixels per block).
    let per_tile = w.side >> zoom;
    let mut out = vec![0u8; TILE * TILE * 3];
    for py in 0..TILE {
        for px in 0..TILE {
            let b0z = tx * per_tile + px * per_tile / TILE;
            let down = ty * per_tile + py * per_tile / TILE;
            let n = (per_tile / TILE).max(1);
            let (mut sum, mut count) = ([0u32; 3], 0u32);
            for bz in b0z..b0z + n {
                for bx in w.side - down - n..w.side - down {
                    let i = bz * w.side + bx;
                    if w.known[i] {
                        for c in 0..3 {
                            sum[c] += u32::from(w.rgb[i * 3 + c]);
                        }
                        count += 1;
                    }
                }
            }
            let o = (py * TILE + px) * 3;
            // A pixel counts as drawn when at least half of its blocks are.
            if count * 2 >= (n * n) as u32 && count > 0 {
                for c in 0..3 {
                    out[o + c] = ((sum[c] + count / 2) / count) as u8;
                }
            } else {
                out[o..o + 3].copy_from_slice(&UNKNOWN);
            }
        }
    }
    out
}

fn encode(rgb: &[u8]) -> std::io::Result<Vec<u8>> {
    let mut out = Vec::new();
    let mut e = png::Encoder::new(&mut out, TILE as u32, TILE as u32);
    e.set_color(png::ColorType::Rgb);
    e.set_depth(png::BitDepth::Eight);
    e.write_header().and_then(|mut w| w.write_image_data(rgb)).map_err(std::io::Error::other)?;
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pixel(png: &[u8], x: usize, y: usize) -> [u8; 3] {
        let mut r = png::Decoder::new(png).read_info().unwrap();
        let mut buf = vec![0; r.output_buffer_size()];
        r.next_frame(&mut buf).unwrap();
        let o = (y * TILE + x) * 3;
        [buf[o], buf[o + 1], buf[o + 2]]
    }

    #[test]
    fn draws_sampled_chunks_and_keeps_them() {
        let dir = std::env::temp_dir().join(format!("takaro-vtmap-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let m = Map::new(Some(dir.clone()), Arc::new(Log::new(None, false)));
        assert!(m.capability().is_none());
        assert!(m.select("world0", -512, 512, -512, 512));
        let cap = m.capability().unwrap();
        let d = &cap["parameters"]["dimensions"][0];
        assert_eq!(d["bounds"]["horizontal"], json!({"min": -512, "max": 512}));
        assert_eq!(d["axes"]["horizontal"]["field"], "z");
        assert_eq!(d["axes"]["vertical"], json!({"field": "x", "direction": "up"}));
        assert_eq!(d["source"]["maxZoom"], 3, "1024 blocks at two pixels per block is 8 tiles");
        // like the game's map: z to the right, x up. Red is the lowest x and z (bottom left), blue the highest
        // (top right), green a strip at the lowest z and the highest x (top left).
        m.area(-512, -512, 32, 32, &"ff0000".repeat(32 * 32));
        m.area(480, 480, 32, 32, &"0000ff".repeat(32 * 32));
        m.area(508, -512, 4, 8, &"00ff00".repeat(4 * 8));
        m.flush();
        let t = m.tile(Some("world0"), 0, 0, 0).unwrap();
        assert_eq!(pixel(&t, 2, 253), [255, 0, 0], "low x and z: bottom left");
        assert_eq!(pixel(&t, 253, 2), [0, 0, 255], "high x and z: top right");
        assert_eq!(pixel(&t, 0, 0), [0, 255, 0], "high x, low z: top left");
        assert_eq!(pixel(&t, 128, 128), UNKNOWN, "the rest is unexplored");
        let deep = m.tile(None, 3, 0, 7).unwrap();
        assert_eq!(pixel(&deep, 63, 192), [255, 0, 0], "two pixels per block at the deepest zoom");
        assert_eq!(pixel(&deep, 64, 191), UNKNOWN);
        let corner = m.tile(None, 3, 0, 0).unwrap();
        assert_eq!(pixel(&corner, 15, 0), [0, 255, 0], "z -505 is the 8th block from the left");
        assert_eq!(pixel(&corner, 16, 0), UNKNOWN);
        assert_eq!(pixel(&corner, 0, 7), [0, 255, 0], "x 508 is the 4th block from the top");
        assert_eq!(pixel(&corner, 0, 8), UNKNOWN);
        assert_eq!(m.tile(None, 4, 0, 0).unwrap_err().code, "invalid_args");
        assert_eq!(m.tile(Some("world1"), 0, 0, 0).unwrap_err().code, "not_found");
        // a restart keeps what was drawn
        let again = Map::new(Some(dir.clone()), Arc::new(Log::new(None, false)));
        again.select("world0", -512, 512, -512, 512);
        assert_eq!(pixel(&again.tile(None, 0, 0, 0).unwrap(), 2, 253), [255, 0, 0]);
        assert!(!again.select("world0", -512, 512, -512, 512), "the same world again changes nothing");
        let _ = std::fs::remove_dir_all(dir);
    }
}
