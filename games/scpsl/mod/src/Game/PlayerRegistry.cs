using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TakaroScpsl.Game
{
    /// <summary>What the connector remembers about a player, also while offline (getPlayer, listBans names).</summary>
    public sealed class PlayerRecord
    {
        public string Id;
        public string Name;
        public string LastSeen;
        [JsonIgnore] public bool Online;
        [JsonIgnore] public string Ip;
        [JsonIgnore] public int PingMs;
        public bool HasPosition;
        public float X, Y, Z;
    }

    /// <summary>Known players keyed by gameId, saved to players.json so names survive restarts.</summary>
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
                        if (IsGameId(r.Id)) _byId[r.Id] = r;
            }
            catch (Exception) { }
        }

        public static bool IsSteamId(string s) { return s != null && Regex.IsMatch(s, "^7656\\d{13}$"); }

        /// <summary>A SteamID64, or the game's full user id of a non-Steam account (123@discord, name@northwood).</summary>
        public static bool IsGameId(string s) { return IsSteamId(s) || (s != null && Regex.IsMatch(s, "^[^@\\s]+@(discord|northwood)$")); }

        /// <summary>The game's user id ("7656...@steam") for a gameId.</summary>
        public static string ToUserId(string gameId) { return IsSteamId(gameId) ? gameId + "@steam" : gameId; }

        /// <summary>The gameId for a game user id; null for ids Takaro should not see (server host, dummies).</summary>
        public static string FromUserId(string userId)
        {
            if (userId == null) return null;
            string id = userId.EndsWith("@steam", StringComparison.Ordinal) ? userId.Substring(0, userId.Length - 6) : userId;
            return IsGameId(id) ? id : null;
        }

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
                    if (!IsGameId(p.Id)) continue;
                    list.Add(Touch(p));
                    seen.Add(p.Id);
                }
                foreach (PlayerRecord r in _byId.Values)
                    if (r.Online && !seen.Contains(r.Id)) r.Online = false;
            }
            return list;
        }

        /// <summary>Records one online player. Caller may hold the lock.</summary>
        public PlayerRecord Touch(OnlinePlayer p)
        {
            lock (_lock)
            {
                if (!_byId.TryGetValue(p.Id, out PlayerRecord r)) { r = new PlayerRecord { Id = p.Id }; _byId[p.Id] = r; _dirty = true; }
                if (r.Name != p.Name) _dirty = true;
                r.Name = p.Name;
                r.Online = true; r.Ip = p.Ip; r.PingMs = p.PingMs;
                // A player without a body (spectator, lobby) is reported at exactly 0,0,0: keep the last real position.
                if (p.X != 0 || p.Y != 0 || p.Z != 0) { r.X = p.X; r.Y = p.Y; r.Z = p.Z; }
                r.HasPosition = true;
                r.LastSeen = DateTime.UtcNow.ToString("o");
                return r;
            }
        }

        public void SetOffline(string id)
        {
            lock (_lock) if (_byId.TryGetValue(id, out PlayerRecord r)) { r.Online = false; _dirty = true; }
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

        /// <summary>IGamePlayer identity: Steam players get gameId = SteamID64 plus steamId and platformId steam:&lt;id&gt;.</summary>
        public static JObject Identity(string gameId, string name)
        {
            var o = new JObject { ["gameId"] = gameId, ["name"] = string.IsNullOrEmpty(name) ? gameId : name };
            if (IsSteamId(gameId)) { o["steamId"] = gameId; o["platformId"] = "steam:" + gameId; }
            else
            {
                int at = gameId.LastIndexOf('@');
                if (at > 0) o["platformId"] = gameId.Substring(at + 1) + ":" + gameId.Substring(0, at);
            }
            return o;
        }

        public static JObject ToTakaro(PlayerRecord r)
        {
            JObject o = Identity(r.Id, r.Name);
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
