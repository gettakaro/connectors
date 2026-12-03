using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TakaroUnturned.Game
{
    /// <summary>What the connector remembers about a player, also while offline (getPlayer, listBans names).</summary>
    public sealed class PlayerRecord
    {
        public string SteamId;
        public string Name;
        public string SteamName;
        public int CharacterId;
        public string LastSeen;
        [JsonIgnore] public bool Online;
        [JsonIgnore] public string Ip;
        [JsonIgnore] public int PingMs;
        public bool HasPosition;
        public float X, Y, Z;
    }

    /// <summary>Known players keyed by SteamID64, saved to players.json so names survive restarts.</summary>
    public sealed class PlayerRegistry
    {
        readonly string _path;
        readonly object _lock = new object();
        readonly Dictionary<string, PlayerRecord> _byId = new Dictionary<string, PlayerRecord>();
        bool _dirty;

        public PlayerRegistry(string path)
        {
            _path = path;
            try
            {
                if (path != null && File.Exists(path))
                    foreach (PlayerRecord r in JsonConvert.DeserializeObject<List<PlayerRecord>>(File.ReadAllText(path)) ?? new List<PlayerRecord>())
                        if (IsSteamId(r.SteamId)) _byId[r.SteamId] = r;
            }
            catch (Exception) { }
        }

        public static bool IsSteamId(string s) { return s != null && Regex.IsMatch(s, "^7656\\d{13}$"); }

        public PlayerRecord Get(string steamId)
        {
            lock (_lock) return steamId != null && _byId.TryGetValue(steamId, out PlayerRecord r) ? r : null;
        }

        public List<PlayerRecord> All() { lock (_lock) return _byId.Values.ToList(); }

        /// <summary>Refreshes the records of everyone online and marks everyone else offline.</summary>
        public List<PlayerRecord> Update(IEnumerable<OnlinePlayer> online)
        {
            var list = new List<PlayerRecord>();
            lock (_lock)
            {
                var seen = new HashSet<string>();
                foreach (OnlinePlayer p in online)
                {
                    if (!IsSteamId(p.SteamId)) continue;
                    list.Add(Touch(p));
                    seen.Add(p.SteamId);
                }
                foreach (PlayerRecord r in _byId.Values)
                    if (r.Online && !seen.Contains(r.SteamId)) r.Online = false;
            }
            return list;
        }

        /// <summary>Records one online player. Caller may hold the lock.</summary>
        public PlayerRecord Touch(OnlinePlayer p)
        {
            lock (_lock)
            {
                if (!_byId.TryGetValue(p.SteamId, out PlayerRecord r)) { r = new PlayerRecord { SteamId = p.SteamId }; _byId[p.SteamId] = r; _dirty = true; }
                string name = string.IsNullOrEmpty(p.CharacterName) ? p.SteamName : p.CharacterName;
                if (r.Name != name || r.SteamName != p.SteamName || r.CharacterId != p.CharacterId) _dirty = true;
                r.Name = name; r.SteamName = p.SteamName; r.CharacterId = p.CharacterId;
                r.Online = true; r.Ip = p.Ip; r.PingMs = p.PingMs;
                r.X = p.X; r.Y = p.Y; r.Z = p.Z; r.HasPosition = true;
                r.LastSeen = DateTime.UtcNow.ToString("o");
                return r;
            }
        }

        public void SetOffline(string steamId)
        {
            lock (_lock) if (_byId.TryGetValue(steamId, out PlayerRecord r)) { r.Online = false; _dirty = true; }
        }

        public void Save()
        {
            string json;
            lock (_lock)
            {
                if (!_dirty || _path == null) return;
                json = JsonConvert.SerializeObject(_byId.Values.ToList(), Formatting.Indented);
                _dirty = false;
            }
            try
            {
                string tmp = _path + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(_path)) File.Delete(_path);
                File.Move(tmp, _path);
            }
            catch (Exception) { }
        }

        /// <summary>IGamePlayer identity: gameId = SteamID64, also steamId and platformId.</summary>
        public static JObject Identity(string steamId, string name)
        {
            return new JObject
            {
                ["gameId"] = steamId,
                ["name"] = string.IsNullOrEmpty(name) ? steamId : name,
                ["steamId"] = steamId,
                ["platformId"] = "steam:" + steamId,
            };
        }

        public static JObject ToTakaro(PlayerRecord r)
        {
            JObject o = Identity(r.SteamId, r.Name);
            if (r.Online && r.PingMs > 0) o["ping"] = r.PingMs;
            if (r.Online && !string.IsNullOrEmpty(r.Ip)) o["ip"] = r.Ip;
            return o;
        }

        public static JObject PositionOf(PlayerRecord r)
        {
            if (r == null || !r.HasPosition) return null;
            return new JObject { ["x"] = Math.Round(r.X, 2), ["y"] = Math.Round(r.Y, 2), ["z"] = Math.Round(r.Z, 2) };
        }
    }
}
