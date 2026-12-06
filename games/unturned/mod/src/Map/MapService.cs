using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using TakaroUnturned.Game;
using TakaroUnturned.Protocol;

namespace TakaroUnturned.Map
{
    public sealed class MapNotFoundException : Exception
    {
        public MapNotFoundException(string message) : base(message) { }
    }

    /// <summary>
    /// Serves the level's own satellite image (Maps/&lt;Map&gt;/Map.png, the picture the in-game map shows) as Takaro
    /// map tiles, protocol v1. One Dimension, the level. The tile frame is a square of side max(width, depth) of
    /// the captured world rectangle, anchored at its north-west corner; image row 0 is north (+z).
    /// Decoding and tile rendering run on worker threads only.
    /// </summary>
    public sealed class MapService
    {
        public const int TileSize = 256;
        /// <summary>Longest side kept in memory; bigger images (4096 px on Russia/Germany) are box-filtered down.</summary>
        public const int MaxImageSide = 2048;
        const int OverZoom = 1, CacheTiles = 256;

        readonly ILog _log;
        readonly object _lock = new object();
        MapFrame _frame;
        byte[] _rgba;
        int _w, _h;
        readonly Dictionary<string, LinkedListNode<KeyValuePair<string, byte[]>>> _tiles = new Dictionary<string, LinkedListNode<KeyValuePair<string, byte[]>>>();
        readonly LinkedList<KeyValuePair<string, byte[]>> _lru = new LinkedList<KeyValuePair<string, byte[]>>();

        public MapService(ILog log) { _log = log; }

        public string DimensionId { get; private set; }
        public bool Ready { get { lock (_lock) return _rgba != null; } }
        public int MaxZoom { get; private set; }

        /// <summary>Loads the image of a level. Returns false (and logs why) when there is no usable image.</summary>
        public bool Load(MapFrame frame)
        {
            if (frame == null || string.IsNullOrEmpty(frame.ImagePath) || !File.Exists(frame.ImagePath))
            {
                _log.Warn("map: no satellite image for this level" + (frame?.ImagePath != null ? " (" + frame.ImagePath + " missing)" : ""));
                return false;
            }
            if (!(frame.MaxX > frame.MinX) || !(frame.MaxZ > frame.MinZ))
            {
                _log.Warn("map: the level reports no world bounds");
                return false;
            }
            byte[] rgba = PngReader.DecodeRgba(File.ReadAllBytes(frame.ImagePath), out int w, out int h);
            while (Math.Max(w, h) > MaxImageSide) rgba = Half(rgba, ref w, ref h);
            lock (_lock)
            {
                _frame = frame; _rgba = rgba; _w = w; _h = h;
                _tiles.Clear(); _lru.Clear();
                DimensionId = ToDimensionId(frame.LevelName);
                double sidePx = Math.Max(w, h);
                MaxZoom = Math.Max(0, (int)Math.Ceiling(Math.Log(sidePx / TileSize, 2))) + OverZoom;
            }
            _log.Info("map: " + frame.LevelName + " " + w + "x" + h + " px, world x " + frame.MinX + ".." + frame.MaxX + ", z " + frame.MinZ + ".." + frame.MaxZ
                      + ", zoom 0-" + MaxZoom);
            return true;
        }

        /// <summary>Takaro ids allow [A-Za-z0-9_.:-].</summary>
        public static string ToDimensionId(string level)
        {
            string id = Regex.Replace((level ?? "level").Trim(), "[^A-Za-z0-9_.:-]", "_");
            if (id.Length == 0 || !char.IsLetterOrDigit(id[0])) id = "m" + id;
            return id.Length > 64 ? id.Substring(0, 64) : id;
        }

        double Side { get { return Math.Max(_frame.MaxX - _frame.MinX, _frame.MaxZ - _frame.MinZ); } }

        /// <summary>The `map` Capability, or null before the level image is loaded.</summary>
        public JObject Capability()
        {
            lock (_lock)
            {
                if (_rgba == null) return null;
                double side = Side;
                string name = (_frame.LevelName ?? DimensionId).Trim();
                var dim = new JObject
                {
                    ["id"] = DimensionId,
                    ["name"] = name.Length > 64 ? name.Substring(0, 64) : name,
                    ["axes"] = new JObject
                    {
                        ["horizontal"] = new JObject { ["field"] = "x", ["direction"] = "right" },
                        ["vertical"] = new JObject { ["field"] = "z", ["direction"] = "up" },
                    },
                    ["bounds"] = new JObject
                    {
                        ["horizontal"] = new JObject { ["min"] = Math.Round(_frame.MinX, 3), ["max"] = Math.Round(_frame.MinX + side, 3) },
                        ["vertical"] = new JObject { ["min"] = Math.Round(_frame.MaxZ - side, 3), ["max"] = Math.Round(_frame.MaxZ, 3) },
                    },
                    ["source"] = new JObject { ["type"] = "tiled", ["tileSize"] = TileSize, ["minZoom"] = 0, ["maxZoom"] = MaxZoom },
                };
                return new JObject { ["name"] = "map", ["parameters"] = new JObject { ["dimensions"] = new JArray(dim) } };
            }
        }

        /// <summary>A PNG tile, or null when it lies wholly outside the image (Takaro shows it transparent).</summary>
        public byte[] Tile(int zoom, int x, int y)
        {
            byte[] rgba; int w, h; MapFrame f;
            lock (_lock)
            {
                if (_rgba == null) throw new MapNotFoundException("the map is not loaded yet");
                if (zoom < 0 || zoom > MaxZoom || x < 0 || y < 0 || x >= (1 << zoom) || y >= (1 << zoom))
                    throw new ArgumentOutOfRangeException("tile", "tile " + zoom + "/" + x + "/" + y + " is outside zoom 0-" + MaxZoom);
                string key = zoom + "/" + x + "/" + y;
                if (_tiles.TryGetValue(key, out var node))
                {
                    _lru.Remove(node); _lru.AddFirst(node);
                    return node.Value.Value.Length == 0 ? null : node.Value.Value;
                }
                rgba = _rgba; w = _w; h = _h; f = _frame;
            }
            byte[] tile = Render(rgba, w, h, f, zoom, x, y);
            byte[] png = tile == null ? new byte[0] : Png.EncodeRgba(tile, TileSize, TileSize);
            lock (_lock)
            {
                string key = zoom + "/" + x + "/" + y;
                if (!_tiles.ContainsKey(key))
                {
                    _tiles[key] = _lru.AddFirst(new KeyValuePair<string, byte[]>(key, png));
                    while (_lru.Count > CacheTiles) { _tiles.Remove(_lru.Last.Value.Key); _lru.RemoveLast(); }
                }
            }
            return png.Length == 0 ? null : png;
        }

        /// <summary>Bilinear samples of the image for one tile; null when the tile misses the image.</summary>
        public static byte[] Render(byte[] rgba, int w, int h, MapFrame f, int zoom, int tx, int ty)
        {
            double worldW = f.MaxX - f.MinX, worldH = f.MaxZ - f.MinZ;
            double side = Math.Max(worldW, worldH);
            double perTile = side / (1 << zoom), perPx = perTile / TileSize;
            double x0 = f.MinX + tx * perTile, z0 = f.MaxZ - ty * perTile; // north-west corner of the tile
            if (x0 >= f.MaxX || z0 <= f.MinZ) return null;
            double pxPerMetreX = w / worldW, pxPerMetreZ = h / worldH;
            var outp = new byte[TileSize * TileSize * 4];
            bool any = false;
            for (int py = 0; py < TileSize; py++)
            {
                double wz = z0 - (py + 0.5) * perPx;
                double iy = (f.MaxZ - wz) * pxPerMetreZ - 0.5;
                if (iy < -0.5 || iy > h - 0.5) continue;
                for (int px = 0; px < TileSize; px++)
                {
                    double wx = x0 + (px + 0.5) * perPx;
                    double ix = (wx - f.MinX) * pxPerMetreX - 0.5;
                    if (ix < -0.5 || ix > w - 0.5) continue;
                    Sample(rgba, w, h, ix, iy, outp, (py * TileSize + px) * 4);
                    any = true;
                }
            }
            return any ? outp : null;
        }

        static void Sample(byte[] img, int w, int h, double x, double y, byte[] dst, int o)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            int xa = Clamp(x0, w), xb = Clamp(x0 + 1, w), ya = Clamp(y0, h), yb = Clamp(y0 + 1, h);
            for (int c = 0; c < 4; c++)
            {
                double top = img[(ya * w + xa) * 4 + c] * (1 - fx) + img[(ya * w + xb) * 4 + c] * fx;
                double bot = img[(yb * w + xa) * 4 + c] * (1 - fx) + img[(yb * w + xb) * 4 + c] * fx;
                dst[o + c] = (byte)Math.Round(top * (1 - fy) + bot * fy);
            }
        }

        static int Clamp(int v, int n) { return v < 0 ? 0 : v >= n ? n - 1 : v; }

        /// <summary>Halves the image with a 2x2 box filter.</summary>
        static byte[] Half(byte[] src, ref int w, ref int h)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            var dst = new byte[nw * nh * 4];
            for (int y = 0; y < nh; y++)
                for (int x = 0; x < nw; x++)
                    for (int c = 0; c < 4; c++)
                    {
                        int sx = x * 2, sy = y * 2, sx1 = Math.Min(sx + 1, w - 1), sy1 = Math.Min(sy + 1, h - 1);
                        int sum = src[(sy * w + sx) * 4 + c] + src[(sy * w + sx1) * 4 + c] + src[(sy1 * w + sx) * 4 + c] + src[(sy1 * w + sx1) * 4 + c];
                        dst[(y * nw + x) * 4 + c] = (byte)((sum + 2) / 4);
                    }
            w = nw; h = nh;
            return dst;
        }
    }
}
