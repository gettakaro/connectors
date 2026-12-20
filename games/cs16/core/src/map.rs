//! The map picture. Every official map comes with an overview (overviews/<map>.txt and a .bmp), which the spectator view
//! of the game uses; the server has those files too. The connector turns it north-up and cuts it into tiles. A map
//! without an overview simply has no picture. Protocol v1 only.
use crate::actions::Failure;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

const TILE: usize = 256;
const MAX_ZOOM: u32 = 2;
const SIDE: usize = TILE << MAX_ZOOM;
/// The game draws every overview as 8192 units at zoom 1 over this picture size, whatever the file's own size.
const PICTURE: (usize, usize) = (1024, 768);
const UNITS_PER_PIXEL: f64 = 8.0;

#[derive(Debug, PartialEq)]
struct Overview {
    zoom: f64,
    origin: [f64; 2],
    rotated: bool,
    image: String,
}

struct Ready {
    id: String,
    centre: [f64; 2],
    /// Half the width of the square the picture covers, in game units.
    reach: f64,
    tiles: HashMap<(u32, usize, usize), Vec<u8>>,
}

#[derive(Default)]
pub struct Map {
    game_dir: Option<PathBuf>,
    ready: Mutex<Option<Ready>>,
    /// The map the server runs.
    current: Mutex<String>,
}

impl Overview {
    fn parse(text: &str) -> Option<Overview> {
        let (mut zoom, mut origin, mut rotated, mut image) = (None, None, false, None);
        for line in text.lines() {
            let mut words = line.split("//").next().unwrap_or("").split_whitespace();
            let key = words.next().unwrap_or("").to_uppercase();
            let rest: Vec<&str> = words.collect();
            let num = |i: usize| rest.get(i).and_then(|w| w.parse::<f64>().ok());
            match key.as_str() {
                "ZOOM" => zoom = num(0).filter(|z| *z > 0.01),
                "ORIGIN" => origin = num(0).zip(num(1)).map(|(x, y)| [x, y]),
                "ROTATED" => rotated = num(0).is_some_and(|r| r != 0.0),
                "IMAGE" if image.is_none() => image = Some(rest.join(" ").trim_matches('"').to_string()),
                _ => {}
            }
        }
        Some(Overview { zoom: zoom?, origin: origin?, rotated, image: image? })
    }

    /// Where a point `east` and `north` of the overview's origin is in the picture, in pixels.
    fn pixel(&self, east: f64, north: f64) -> (f64, f64) {
        let scale = self.zoom / UNITS_PER_PIXEL;
        let (right, up) = if self.rotated { (east, north) } else { (-north, east) };
        (PICTURE.0 as f64 / 2.0 + right * scale, PICTURE.1 as f64 / 2.0 - up * scale)
    }
}

struct Picture {
    width: usize,
    height: usize,
    /// One palette entry per pixel, top row first.
    pixels: Vec<u8>,
    palette: Vec<[u8; 4]>,
}

impl Picture {
    /// Reads an uncompressed 8-bit .bmp, the only kind the game takes. Pure green means "nothing here".
    fn read(d: &[u8]) -> Option<Picture> {
        let u32_at = |o: usize| d.get(o..o + 4).map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]));
        let (data, header, width, height) = (u32_at(10)? as usize, u32_at(14)? as usize, u32_at(18)? as usize, u32_at(22)? as i32);
        let bits = u16::from_le_bytes([*d.get(28)?, *d.get(29)?]);
        let (top_down, height) = (height < 0, height.unsigned_abs() as usize);
        if !d.starts_with(b"BM") || bits != 8 || u32_at(30)? != 0 || !(1..=4096).contains(&width) || !(1..=4096).contains(&height) {
            return None;
        }
        let palette = d
            .get(14 + header..data)?
            .chunks_exact(4)
            .map(|c| if c[..3] == [0, 255, 0] { [0; 4] } else { [c[2], c[1], c[0], 255] })
            .collect();
        let row = width.div_ceil(4) * 4;
        let mut pixels = Vec::with_capacity(width * height);
        for y in 0..height {
            let o = data + row * if top_down { y } else { height - 1 - y };
            pixels.extend_from_slice(d.get(o..o + width)?);
        }
        Some(Picture { width, height, pixels, palette })
    }

    fn at(&self, x: f64, y: f64) -> [u8; 4] {
        let (x, y) = (x / PICTURE.0 as f64 * self.width as f64, y / PICTURE.1 as f64 * self.height as f64);
        if x < 0.0 || y < 0.0 || x >= self.width as f64 || y >= self.height as f64 {
            return [0; 4];
        }
        self.palette.get(self.pixels[y as usize * self.width + x as usize] as usize).copied().unwrap_or([0; 4])
    }
}

impl Map {
    pub fn new(game_dir: Option<PathBuf>) -> Self {
        Map { game_dir, ready: Mutex::new(None), current: Mutex::default() }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, Option<Ready>> {
        self.ready.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn clear(&self, name: &str) {
        let mut ready = self.lock();
        *self.current.lock().unwrap_or_else(|e| e.into_inner()) = name.into();
        *ready = None;
    }

    /// Draws the tiles of a map. Takes a moment, so not on the game thread. False when the map has no overview.
    pub fn load(&self, name: &str) -> bool {
        let ready = self.folders().iter().find_map(|dir| draw(dir, name));
        let found = ready.is_some();
        let mut shown = self.lock();
        // The server may have moved on to the next map while this one was drawn.
        if *self.current.lock().unwrap_or_else(|e| e.into_inner()) == name {
            *shown = ready;
        }
        found
    }

    fn folders(&self) -> Vec<PathBuf> {
        let Some(dir) = &self.game_dir else { return vec![] };
        // The game looks in these folders too; files of custom maps may be in either.
        let downloads = dir.file_name().map(|n| dir.with_file_name(format!("{}_downloads", n.to_string_lossy())));
        std::iter::once(dir.clone()).chain(downloads).collect()
    }

    pub fn capability(&self) -> Option<Value> {
        let guard = self.lock();
        let r = guard.as_ref()?;
        let side = |i: usize| json!({"min": r.centre[i] - r.reach, "max": r.centre[i] + r.reach});
        Some(json!({"name": "map", "parameters": {"dimensions": [{
            "id": r.id,
            "name": r.id,
            "axes": {"horizontal": {"field": "x", "direction": "right"}, "vertical": {"field": "y", "direction": "up"}},
            "bounds": {"horizontal": side(0), "vertical": side(1)},
            "source": {"type": "tiled", "tileSize": TILE, "minZoom": 0, "maxZoom": MAX_ZOOM},
        }]}}))
    }

    pub fn tile(&self, dimension: Option<&str>, zoom: i64, x: i64, y: i64) -> Result<Vec<u8>, Failure> {
        let guard = self.lock();
        let r = guard.as_ref().ok_or_else(|| Failure::not_found("this map has no overview picture"))?;
        if dimension.is_some_and(|d| !d.is_empty() && d != r.id) {
            return Err(Failure::not_found(&format!("no map for dimension '{}'", dimension.unwrap_or(""))));
        }
        if !(0..=i64::from(MAX_ZOOM)).contains(&zoom) || x < 0 || y < 0 || x >= 1 << zoom || y >= 1 << zoom {
            return Err(Failure::args(&format!("tile {zoom}/{x}/{y} is outside zoom 0-{MAX_ZOOM}")));
        }
        r.tiles.get(&(zoom as u32, x as usize, y as usize)).cloned().ok_or_else(|| Failure::not_found(&format!("tile {zoom}/{x}/{y} is missing")))
    }
}

fn draw(dir: &Path, name: &str) -> Option<Ready> {
    let text = std::fs::read(dir.join("overviews").join(format!("{name}.txt"))).ok()?;
    let o = Overview::parse(&String::from_utf8_lossy(&text))?;
    // The name comes from a file of a custom map: keep it inside the game folder.
    if o.image.contains("..") || o.image.starts_with(['/', '\\']) || o.image.contains(':') {
        return None;
    }
    let picture = Picture::read(&std::fs::read(dir.join(o.image.replace('\\', "/"))).ok()?)?;
    let units = UNITS_PER_PIXEL / o.zoom;
    let mut img = Vec::with_capacity(SIDE * SIDE * 4);
    for y in 0..SIDE {
        for x in 0..SIDE {
            let (east, north) = ((x as f64 + 0.5 - SIDE as f64 / 2.0) * units, (SIDE as f64 / 2.0 - y as f64 - 0.5) * units);
            let (px, py) = o.pixel(east, north);
            img.extend_from_slice(&picture.at(px, py));
        }
    }
    Some(Ready { id: name.into(), centre: o.origin, reach: SIDE as f64 / 2.0 * units, tiles: cut(img).ok()? })
}

fn cut(mut img: Vec<u8>) -> std::io::Result<HashMap<(u32, usize, usize), Vec<u8>>> {
    let mut tiles = HashMap::new();
    let mut side = SIDE;
    for z in (0..=MAX_ZOOM).rev() {
        for ty in 0..side / TILE {
            for tx in 0..side / TILE {
                let rows = (0..TILE).map(|y| ((ty * TILE + y) * side + tx * TILE) * 4);
                let tile: Vec<u8> = rows.flat_map(|o| img[o..o + TILE * 4].iter().copied()).collect();
                tiles.insert((z, tx, ty), encode(&tile)?);
            }
        }
        if z > 0 {
            img = half(&img, side);
            side /= 2;
        }
    }
    Ok(tiles)
}

/// Half the size. Empty pixels do not darken the edge of the picture.
fn half(img: &[u8], side: usize) -> Vec<u8> {
    let n = side / 2;
    let mut out = Vec::with_capacity(n * n * 4);
    for y in 0..n {
        for x in 0..n {
            let four = [(0, 0), (1, 0), (0, 1), (1, 1)].map(|(dx, dy)| &img[((y * 2 + dy) * side + x * 2 + dx) * 4..][..4]);
            let alpha: u32 = four.iter().map(|p| u32::from(p[3])).sum();
            for c in 0..3 {
                let sum: u32 = four.iter().map(|p| u32::from(p[c]) * u32::from(p[3])).sum();
                out.push((sum / alpha.max(1)) as u8);
            }
            out.push((alpha / 4) as u8);
        }
    }
    out
}

fn encode(rgba: &[u8]) -> std::io::Result<Vec<u8>> {
    let mut out = Vec::new();
    let mut e = png::Encoder::new(&mut out, TILE as u32, TILE as u32);
    e.set_color(png::ColorType::Rgba);
    e.set_depth(png::BitDepth::Eight);
    e.write_header().and_then(|mut w| w.write_image_data(rgba)).map_err(std::io::Error::other)?;
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 8 x 6 pixels, all empty but one red pixel at column 6, row 1 (counted from the top).
    fn bmp() -> Vec<u8> {
        let mut d = b"BM".to_vec();
        d.extend([0u8; 8]);
        d.extend((14u32 + 40 + 8).to_le_bytes());
        for v in [40u32, 8, 6] {
            d.extend(v.to_le_bytes());
        }
        d.extend([1, 0, 8, 0]);
        d.extend([0u8; 24]);
        d.extend([0, 255, 0, 0, 0, 0, 255, 0]);
        let mut rows = vec![0u8; 48];
        rows[(5 - 1) * 8 + 6] = 1; // the last row comes first
        d.extend(rows);
        d
    }

    fn red(m: &Map) -> (i64, i64) {
        let hit = |x: i64, y: i64| {
            let png = m.tile(None, 2, x, y).unwrap();
            let mut r = png::Decoder::new(std::io::Cursor::new(png)).read_info().unwrap();
            let mut buf = vec![0; r.output_buffer_size()];
            r.next_frame(&mut buf).unwrap();
            buf.chunks_exact(4).any(|p| p == [255, 0, 0, 255])
        };
        let hits: Vec<_> = (0..16).map(|i| (i % 4, i / 4)).filter(|(x, y)| hit(*x, *y)).collect();
        hits[0]
    }

    #[test]
    fn turns_the_overview_north_up() {
        let dir = std::env::temp_dir().join(format!("takaro-overview-{}", std::process::id()));
        std::fs::create_dir_all(dir.join("overviews")).unwrap();
        std::fs::write(dir.join("overviews/a.bmp"), bmp()).unwrap();
        let write = |rotated: u8| std::fs::write(dir.join("overviews/de_x.txt"), format!("// x\nglobal {{\n ZOOM 2.0\n ORIGIN 100 -50 0\n ROTATED {rotated}\n}}\nlayer {{ IMAGE\n IMAGE \"overviews/a.bmp\"\n}}")).unwrap();
        let m = Map::new(Some(dir.clone()));
        m.clear("de_x");
        assert!(!m.load("de_none") && m.capability().is_none());
        assert_eq!(m.tile(None, 0, 0, 0).unwrap_err().code, "not_found");

        write(1); // the picture is north-up: right of the middle, above the middle
        assert!(m.load("de_x"));
        assert_eq!(red(&m), (3, 1));
        let b = m.capability().unwrap()["parameters"]["dimensions"][0]["bounds"].clone();
        assert_eq!(b, json!({"horizontal": {"min": -1948.0, "max": 2148.0}, "vertical": {"min": -2098.0, "max": 1998.0}}));
        assert_eq!(m.tile(Some("de_y"), 0, 0, 0).unwrap_err().code, "not_found");
        assert_eq!(m.tile(None, 3, 0, 0).unwrap_err().code, "invalid_args");

        write(0); // up in the picture is east, right is south
        assert!(m.load("de_x"));
        assert_eq!(red(&m), (2, 3));
        m.clear("de_y");
        assert!(m.load("de_x") && m.capability().is_none(), "the server has moved on to another map");
        let _ = std::fs::remove_dir_all(dir);
    }
}
