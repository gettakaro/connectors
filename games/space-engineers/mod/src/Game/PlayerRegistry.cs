using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TakaroSpaceEngineers.Game
{
    /// <summary>
    /// What the connector remembers about a player, also while offline (getPlayer, listBans names). PlayerRegistry
    /// hands out copies, so a record never changes under its reader.
    /// </summary>
    public sealed class PlayerRecord
    {
        public string GameId;
        public string Platform;
        public string Name;
        public string LastSeen;
        [JsonIgnore] public bool Online;
        [JsonIgnore] public string Ip;
        [JsonIgnore] public int PingMs;
        public bool HasPosition;
        public double X, Y, Z;
        // PlayerRegistry.Clock when the player was last seen online, and last marked offline.
        [JsonIgnore] internal long TouchedAt, OfflineAt;

        internal PlayerRecord Copy() { return (PlayerRecord)MemberwiseClone(); }
    }

    /// <summary>
    /// Known players keyed by the id the server uses: the SteamID64, or the Xbox / PlayStation account id on a
    /// crossplay server. Saved to players.json so names survive restarts.
    /// </summary>
    public sealed class PlayerRegistry
    {
        readonly string _path;
        readonly object _lock = new object();
        readonly Dictionary<string, PlayerRecord> _byId = new Dictionary<string, PlayerRecord>();
        bool _dirty;
        long _clock;

        public PlayerRegistry(string path)
        {
            _path = path;
            try
            {
                if (path != null && File.Exists(path))
                    foreach (PlayerRecord r in JsonConvert.DeserializeObject<List<PlayerRecord>>(File.ReadAllText(path)) ?? new List<PlayerRecord>())
                        if (IsGameId(r.GameId)) _byId[r.GameId] = r;
            }
            catch (Exception) { }
        }

        public static bool IsSteamId(string s) { return s != null && Regex.IsMatch(s, "^7656\\d{13}$"); }

        /// <summary>Any platform account id the server can hold (unsigned 64 bit).</summary>
        public static bool IsGameId(string s)
        {
            return s != null && Regex.IsMatch(s, "^[1-9]\\d{8,19}$") && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong _);
        }

        /// <summary>A copy of the record, or null.</summary>
        public PlayerRecord Get(string gameId)
        {
            lock (_lock) return gameId != null && _byId.TryGetValue(gameId, out PlayerRecord r) ? r.Copy() : null;
        }

        /// <summary>
        /// Counts every Touch and SetOffline. Read it on the game thread right before taking the snapshot passed to
        /// Update, so Update knows which changes are newer than the snapshot.
        /// </summary>
        public long Clock { get { lock (_lock) return _clock; } }

        /// <summary>Refreshes the records of everyone online and marks everyone else offline, from a snapshot taken now.</summary>
        public List<PlayerRecord> Update(IEnumerable<OnlinePlayer> online) { return Update(online, long.MaxValue); }

        /// <summary>
        /// Refreshes the records of everyone online and marks everyone else offline, from a snapshot taken at Clock
        /// takenAt. A player who disconnected after the snapshot stays offline and is left out; a player who
        /// connected after it stays online. Returns copies.
        /// </summary>
        public List<PlayerRecord> Update(IEnumerable<OnlinePlayer> online, long takenAt)
        {
            var list = new List<PlayerRecord>();
            lock (_lock)
            {
                var seen = new HashSet<string>();
                foreach (OnlinePlayer p in online)
                {
                    if (!IsGameId(p.GameId)) continue;
                    seen.Add(p.GameId);
                    if (_byId.TryGetValue(p.GameId, out PlayerRecord known) && !known.Online && known.OfflineAt > takenAt) continue;
                    list.Add(TouchLocked(p));
                }
                foreach (PlayerRecord r in _byId.Values)
                    if (r.Online && !seen.Contains(r.GameId) && r.TouchedAt <= takenAt) r.Online = false;
            }
            return list;
        }

        /// <summary>Records one online player. A player without a body keeps the last known position. Returns a copy.</summary>
        public PlayerRecord Touch(OnlinePlayer p)
        {
            lock (_lock) return TouchLocked(p);
        }

        PlayerRecord TouchLocked(OnlinePlayer p)
        {
            if (!_byId.TryGetValue(p.GameId, out PlayerRecord r)) { r = new PlayerRecord { GameId = p.GameId }; _byId[p.GameId] = r; _dirty = true; }
            if (r.Name != p.Name || r.Platform != p.Platform) _dirty = true;
            r.Name = p.Name; r.Platform = p.Platform;
            r.Online = true; r.Ip = p.Ip; r.PingMs = p.PingMs;
            if (p.HasPosition) { r.X = p.X; r.Y = p.Y; r.Z = p.Z; r.HasPosition = true; }
            r.LastSeen = DateTime.UtcNow.ToString("o");
            r.TouchedAt = ++_clock;
            return r.Copy();
        }

        public void SetOffline(string gameId)
        {
            lock (_lock) if (_byId.TryGetValue(gameId, out PlayerRecord r)) { r.Online = false; r.OfflineAt = ++_clock; _dirty = true; }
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
            try { JsonFile.Write(_path, json); } catch (Exception) { }
        }

        /// <summary>IGamePlayer identity. platform null: derived from the id (a SteamID64 is unmistakable), otherwise left out.</summary>
        public static JObject Identity(string gameId, string name, string platform = null)
        {
            var o = new JObject { ["gameId"] = gameId, ["name"] = string.IsNullOrEmpty(name) ? gameId : name };
            if (IsSteamId(gameId)) platform = "steam";
            if (platform == "steam") o["steamId"] = gameId;
            if (platform == "xbox") o["xboxLiveId"] = gameId;
            if (!string.IsNullOrEmpty(platform)) o["platformId"] = platform + ":" + gameId;
            return o;
        }

        public static JObject ToTakaro(PlayerRecord r)
        {
            JObject o = Identity(r.GameId, r.Name, r.Platform);
            if (r.Online && r.PingMs > 0) o["ping"] = r.PingMs;
            if (r.Online && !string.IsNullOrEmpty(r.Ip)) o["ip"] = r.Ip;
            return o;
        }

        public static JObject PositionOf(PlayerRecord r)
        {
            return r == null || !r.HasPosition ? null : Position(r.X, r.Y, r.Z);
        }

        public static JObject Position(double x, double y, double z)
        {
            return new JObject { ["x"] = Math.Round(x, 2), ["y"] = Math.Round(y, 2), ["z"] = Math.Round(z, 2) };
        }
    }

    static class JsonFile
    {
        /// <summary>Writes next to the target and swaps it in, so a crash never leaves half a file.</summary>
        public static void Write(string path, string json)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
