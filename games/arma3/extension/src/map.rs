//! The world map. The server has no map picture to hand out, so the connector draws one: the addon surveys the
//! terrain once per map (heights, trees, roads, buildings; a little per frame), a worker thread renders the tiles and
//! they stay on disk. Protocol v1 only; one Dimension, the map the server runs.
use crate::actions::Failure;
use crate::catalog::number;
use crate::log::Log;
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

const TILE: usize = 256;
const MAX_ZOOM: u32 = 4;
const SIDE: usize = TILE << MAX_ZOOM;
/// Height samples per side, and tree densities (trees per 1000 m2, times 10) per side.
const HEIGHTS: usize = 1024;
const TREES: usize = 256;
/// Part of the folder name: raise it when the drawing changes, so old tiles are drawn again.
const STYLE: u32 = 1;

struct Survey {
    heights: Vec<i16>,
    trees: Vec<u16>,
    roads: Vec<[f32; 6]>,
    houses: Vec<[f32; 3]>,
    done: bool,
}

struct World {
    name: String,
    size: f64,
    ready: bool,
    survey: Option<Survey>,
}

pub struct Map {
    dir: Option<PathBuf>,
    log: Arc<Log>,
    world: Mutex<Option<World>>,
}

/// Takaro ids allow letters, digits and _ . : -
fn dimension_id(world: &str) -> String {
    world.chars().map(|c| if c.is_ascii_alphanumeric() || "_.-".contains(c) { c } else { '_' }).take(64).collect()
}

impl Map {
    pub fn new(dir: Option<PathBuf>, log: Arc<Log>) -> Self {
        Map { dir, log, world: Mutex::new(None) }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, Option<World>> {
        self.world.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn folder(&self, world: &str) -> Option<PathBuf> {
        Some(self.dir.as_ref()?.join(format!("{}-{STYLE}", dimension_id(world).to_lowercase())))
    }

    /// The server started a mission on this world.
    pub fn select(&self, world: &str, size: f64) {
        if size <= 0.0 || world.is_empty() {
            return;
        }
        let ready = self.folder(world).is_some_and(|d| d.join("complete").is_file());
        *self.lock() = Some(World { name: world.into(), size, ready, survey: None });
    }

    pub fn dimension(&self) -> Option<String> {
        self.lock().as_ref().filter(|w| w.ready).map(|w| dimension_id(&w.name))
    }

    pub fn capability(&self) -> Option<Value> {
        let guard = self.lock();
        let w = guard.as_ref().filter(|w| w.ready)?;
        let side = json!({"min": 0, "max": w.size});
        Some(json!({"name": "map", "parameters": {"dimensions": [{
            "id": dimension_id(&w.name),
            "name": w.name,
            "axes": {"horizontal": {"field": "x", "direction": "right"}, "vertical": {"field": "y", "direction": "up"}},
            "bounds": {"horizontal": side, "vertical": side},
            "source": {"type": "tiled", "tileSize": TILE, "minZoom": 0, "maxZoom": MAX_ZOOM},
        }]}}))
    }

    pub fn tile(&self, dimension: Option<&str>, zoom: i64, x: i64, y: i64) -> Result<Vec<u8>, Failure> {
        let id = self.dimension().ok_or_else(|| Failure::not_found("the map is not ready yet"))?;
        if dimension.is_some_and(|d| !d.is_empty() && d != id) {
            return Err(Failure::not_found(&format!("no map for dimension '{}'", dimension.unwrap_or(""))));
        }
        if !(0..=i64::from(MAX_ZOOM)).contains(&zoom) || x < 0 || y < 0 || x >= 1 << zoom || y >= 1 << zoom {
            return Err(Failure::args(&format!("tile {zoom}/{x}/{y} is outside zoom 0-{MAX_ZOOM}")));
        }
        let name = self.lock().as_ref().map(|w| w.name.clone()).unwrap_or_default();
        let path = self.folder(&name).map(|d| d.join(tile_name(zoom as u32, x as usize, y as usize)));
        path.and_then(|p| std::fs::read(p).ok()).ok_or_else(|| Failure::not_found(&format!("tile {zoom}/{x}/{y} is missing")))
    }

    /// Survey data from the addon, on the game thread: parse and store only.
    pub fn from_game(&self, payload: &str) -> String {
        let (what, rest) = payload.split_once('|').unwrap_or((payload, ""));
        let mut guard = self.lock();
        let Some(w) = guard.as_mut() else { return "off".into() };
        if what == "begin" {
            if w.ready || self.dir.is_none() {
                return "have".into();
            }
            w.survey = Some(Survey { heights: vec![0; HEIGHTS * HEIGHTS], trees: vec![0; TREES * TREES], roads: vec![], houses: vec![], done: false });
            return format!("[{HEIGHTS},{TREES}]");
        }
        let Some(s) = w.survey.as_mut() else { return "off".into() };
        let (row, body) = match what {
            "h" | "t" => rest.split_once('|').map(|(r, b)| (r.parse::<usize>().unwrap_or(usize::MAX), b)).unwrap_or((usize::MAX, "")),
            _ => (0, rest),
        };
        let values: Vec<Value> = if what == "done" { vec![] } else { serde_json::from_str(body).unwrap_or_default() };
        match what {
            "h" if row < HEIGHTS => values.iter().take(HEIGHTS).enumerate().for_each(|(i, v)| s.heights[row * HEIGHTS + i] = number(v) as i16),
            "t" if row < TREES => values.iter().take(TREES).enumerate().for_each(|(i, v)| s.trees[row * TREES + i] = number(v) as u16),
            "r" => s.roads.extend(values.iter().map(|v| [0, 1, 2, 3, 4, 5].map(|i| number(&v[i]) as f32))),
            "o" => s.houses.extend(values.iter().map(|v| [0, 1, 2].map(|i| number(&v[i]) as f32))),
            "done" => s.done = true,
            _ => {}
        }
        String::new()
    }

    /// Renders a finished survey. True when the map became ready. Runs on the housekeeping thread.
    pub fn finish_if_surveyed(&self) -> bool {
        let (survey, name, size) = {
            let mut guard = self.lock();
            let Some(w) = guard.as_mut().filter(|w| w.survey.as_ref().is_some_and(|s| s.done)) else { return false };
            (w.survey.take(), w.name.clone(), w.size)
        };
        let (Some(survey), Some(dir)) = (survey, self.folder(&name)) else { return false };
        let started = std::time::Instant::now();
        if let Err(e) = write_tiles(&dir, render(&survey, size)) {
            self.log.error(&format!("map: cannot write {}: {e}", dir.display()));
            return false;
        }
        self.log.info(&format!(
            "map: drew {name} in {:.1}s ({} roads, {} buildings)",
            started.elapsed().as_secs_f64(),
            survey.roads.len(),
            survey.houses.len()
        ));
        let mut guard = self.lock();
        match guard.as_mut().filter(|w| w.name == name) {
            Some(w) => {
                w.ready = true;
                true
            }
            None => false,
        }
    }
}

fn tile_name(z: u32, x: usize, y: usize) -> String {
    format!("{z}-{x}-{y}.png")
}

fn mix(a: [f32; 3], b: [f32; 3], t: f32) -> [f32; 3] {
    let t = t.clamp(0.0, 1.0);
    [0, 1, 2].map(|i| a[i] + (b[i] - a[i]) * t)
}

/// Bilinear sample of a square grid whose first row is the south edge; u and v run 0..1.
fn sample<T: Copy + Into<f32>>(grid: &[T], n: usize, u: f32, v: f32) -> f32 {
    let (x, y) = ((u * n as f32 - 0.5).clamp(0.0, n as f32 - 1.0), (v * n as f32 - 0.5).clamp(0.0, n as f32 - 1.0));
    let (x0, y0) = (x as usize, y as usize);
    let (x1, y1) = ((x0 + 1).min(n - 1), (y0 + 1).min(n - 1));
    let (fx, fy) = (x - x0 as f32, y - y0 as f32);
    let g = |x: usize, y: usize| -> f32 { grid[y * n + x].into() };
    (g(x0, y0) * (1.0 - fx) + g(x1, y0) * fx) * (1.0 - fy) + (g(x0, y1) * (1.0 - fx) + g(x1, y1) * fx) * fy
}

fn render(s: &Survey, size: f64) -> Vec<u8> {
    let metres_per_px = size as f32 / SIDE as f32;
    let top = s.heights.iter().copied().max().unwrap_or(1).max(1) as f32;
    let mut img = vec![0u8; SIDE * SIDE * 3];
    let step = 1.0 / HEIGHTS as f32;
    let cell = size as f32 * step;
    for py in 0..SIDE {
        let v = 1.0 - (py as f32 + 0.5) / SIDE as f32; // row 0 is north
        for px in 0..SIDE {
            let u = (px as f32 + 0.5) / SIDE as f32;
            let h = sample(&s.heights, HEIGHTS, u, v);
            let colour = if h <= 0.0 {
                mix([148.0, 190.0, 214.0], [74.0, 120.0, 160.0], -h / 60.0)
            } else {
                let t = h / top;
                let land = if t < 0.4 { mix([214.0, 208.0, 178.0], [198.0, 184.0, 146.0], t / 0.4) } else { mix([198.0, 184.0, 146.0], [226.0, 220.0, 210.0], (t - 0.4) / 0.6) };
                let trees = sample(&s.trees, TREES, u, v);
                let land = mix(land, [120.0, 150.0, 92.0], trees / 150.0 * 0.8);
                let dx = sample(&s.heights, HEIGHTS, u + step, v) - sample(&s.heights, HEIGHTS, u - step, v);
                let dy = sample(&s.heights, HEIGHTS, u, v + step) - sample(&s.heights, HEIGHTS, u, v - step);
                let shade = 1.0 + ((dx - dy) / (2.0 * cell) * 0.9).clamp(-0.35, 0.25); // light from the north-west
                land.map(|c| c * shade)
            };
            let o = (py * SIDE + px) * 3;
            for (i, c) in colour.iter().enumerate() {
                img[o + i] = c.clamp(0.0, 255.0) as u8;
            }
        }
    }
    let to_px = |x: f32, y: f32| (x / metres_per_px, SIDE as f32 - y / metres_per_px);
    for [x, y, half] in &s.houses {
        let (cx, cy) = to_px(*x, *y);
        let r = (half / metres_per_px).clamp(0.5, 40.0);
        fill(&mut img, cx - r, cy - r, cx + r, cy + r, [96, 90, 84], |_, _| true);
    }
    // Casings first, so crossings stay open; main roads are drawn wider and warmer.
    for casing in [true, false] {
        for [x1, y1, x2, y2, width, main] in &s.roads {
            let (a, b) = (to_px(*x1, *y1), to_px(*x2, *y2));
            let mut half = (width / metres_per_px / 2.0).max(if *main > 0.0 { 1.1 } else { 0.6 });
            let colour = match (casing, *main > 0.0) {
                (true, _) => [110, 100, 88],
                (false, true) => [238, 190, 110],
                (false, false) => [250, 246, 236],
            };
            if casing {
                half += 0.7;
            }
            line(&mut img, a, b, half, colour);
        }
    }
    img
}

fn fill(img: &mut [u8], x0: f32, y0: f32, x1: f32, y1: f32, c: [u8; 3], inside: impl Fn(f32, f32) -> bool) {
    let clamp = |v: f32| v.clamp(0.0, SIDE as f32) as usize;
    for y in clamp(y0.floor())..clamp(y1.ceil()) {
        for x in clamp(x0.floor())..clamp(x1.ceil()) {
            if inside(x as f32 + 0.5, y as f32 + 0.5) {
                let o = (y * SIDE + x) * 3;
                img[o..o + 3].copy_from_slice(&c);
            }
        }
    }
}

fn line(img: &mut [u8], a: (f32, f32), b: (f32, f32), half: f32, c: [u8; 3]) {
    let (dx, dy) = (b.0 - a.0, b.1 - a.1);
    let len2 = (dx * dx + dy * dy).max(0.0001);
    if len2 > 250_000.0 {
        return; // a broken road piece, not a line across the map
    }
    fill(img, a.0.min(b.0) - half, a.1.min(b.1) - half, a.0.max(b.0) + half, a.1.max(b.1) + half, c, |x, y| {
        let t = (((x - a.0) * dx + (y - a.1) * dy) / len2).clamp(0.0, 1.0);
        let (ex, ey) = (x - a.0 - t * dx, y - a.1 - t * dy);
        ex * ex + ey * ey <= half * half
    });
}

fn half(img: &[u8], side: usize) -> Vec<u8> {
    let n = side / 2;
    let mut out = vec![0u8; n * n * 3];
    for y in 0..n {
        for x in 0..n {
            for c in 0..3 {
                let g = |dx: usize, dy: usize| u32::from(img[((y * 2 + dy) * side + x * 2 + dx) * 3 + c]);
                out[(y * n + x) * 3 + c] = ((g(0, 0) + g(1, 0) + g(0, 1) + g(1, 1) + 2) / 4) as u8;
            }
        }
    }
    out
}

fn write_tiles(dir: &Path, mut img: Vec<u8>) -> std::io::Result<()> {
    std::fs::create_dir_all(dir)?;
    let mut side = SIDE;
    for z in (0..=MAX_ZOOM).rev() {
        for ty in 0..side / TILE {
            for tx in 0..side / TILE {
                let mut tile = Vec::with_capacity(TILE * TILE * 3);
                for y in 0..TILE {
                    let o = ((ty * TILE + y) * side + tx * TILE) * 3;
                    tile.extend_from_slice(&img[o..o + TILE * 3]);
                }
                std::fs::write(dir.join(tile_name(z, tx, ty)), encode(&tile)?)?;
            }
        }
        if z > 0 {
            img = half(&img, side);
            side /= 2;
        }
    }
    std::fs::write(dir.join("complete"), "")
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

    #[test]
    fn draws_north_up_and_serves_tiles() {
        let dir = std::env::temp_dir().join(format!("takaro-map-{}", std::process::id()));
        let m = Map::new(Some(dir.clone()), Arc::new(Log::new(None, false)));
        assert_eq!(m.from_game("begin"), "off");
        m.select("Stratis", 8192.0);
        assert!(m.capability().is_none());
        assert_eq!(m.from_game("begin"), "[1024,256]");
        for row in 0..HEIGHTS {
            let h = if row >= HEIGHTS / 2 { 50 } else { -50 }; // land in the north, sea in the south
            m.from_game(&format!("h|{row}|{}", serde_json::to_string(&vec![h; HEIGHTS]).unwrap()));
        }
        m.from_game("r|[[\"1000\",\"6000\",\"1020\",\"6000\",10,1]]");
        assert!(!m.finish_if_surveyed());
        m.from_game("done");
        assert!(m.finish_if_surveyed());
        assert_eq!(m.capability().unwrap()["parameters"]["dimensions"][0]["bounds"]["vertical"]["max"], 8192.0);
        let pixel = |y: i64| {
            let png = m.tile(Some("Stratis"), 1, 0, y).unwrap();
            let mut r = png::Decoder::new(&png[..]).read_info().unwrap();
            let mut buf = vec![0; r.output_buffer_size()];
            r.next_frame(&mut buf).unwrap();
            [buf[100 * 256 * 3], buf[100 * 256 * 3 + 2]]
        };
        assert!(pixel(0)[0] > pixel(0)[1], "north is land");
        assert!(pixel(1)[0] < pixel(1)[1], "south is sea");
        assert_eq!(m.tile(None, 5, 0, 0).unwrap_err().code, "invalid_args");
        assert_eq!(m.tile(Some("Altis"), 0, 0, 0).unwrap_err().code, "not_found");
        m.select("Stratis", 8192.0);
        assert_eq!(m.from_game("begin"), "have", "a second start uses the tiles on disk");
        let _ = std::fs::remove_dir_all(dir);
    }
}
