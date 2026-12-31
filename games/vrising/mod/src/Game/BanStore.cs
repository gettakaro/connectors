using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TakaroVRising.Protocol;

namespace TakaroVRising.Game
{
    /// <summary>
    /// What the game's ban list cannot hold: reason, expiry and the name at ban time, in bans.json next to the plugin.
    /// Timed bans are lifted by the connector when they expire (Actions.ExpireBans), from the game list too.
    /// A change is on disk or it did not happen: a failed save undoes it and throws. A file that cannot be read is
    /// copied aside and never written over; until the server restarts with it fixed, ban changes and listBans are
    /// refused, because Takaro would take the expiries and reasons the connector lost for the real ones.
    /// No game types, so the contract tests run it.
    /// </summary>
    public sealed class BanStore
    {
        public sealed class Entry { public string Name, Reason; public DateTime? ExpiresAt; }
        readonly string _path;
        readonly Dictionary<ulong, Entry> _map = new Dictionary<ulong, Entry>();
        readonly object _lock = new object();

        /// <summary>Why bans cannot be changed or listed until the server restarts, or null when the store is whole.</summary>
        public string Problem { get; }

        public BanStore(string path, Action<string> warn = null)
        {
            _path = path;
            byte[] bytes = null;
            try { if (File.Exists(path)) bytes = File.ReadAllBytes(path); }
            catch (Exception e) { Problem = Path.GetFileName(path) + " could not be read (" + e.Message + ")"; }
            if (bytes != null)
            {
                string unreadable = Parse(bytes);
                if (unreadable != null)
                {
                    string copy = KeepCopy(bytes);
                    Problem = Path.GetFileName(path) + ": " + unreadable + "; the file as it was is kept in " + Path.GetFileName(copy);
                }
            }
            if (Problem == null)
            {
                string copy = UnrestoredCopy();
                if (copy != null) Problem = "the bans in " + Path.GetFileName(copy) + " could not be read earlier";
            }
            if (Problem != null)
                warn?.Invoke("Stored bans are incomplete: " + Problem + ". Takaro cannot ban, unban or list bans until you stop " +
                             "the server, put those bans back into " + Path.GetFileName(path) + ", delete the copy and start it again");
        }

        /// <summary>Throws while the store is incomplete (see Problem).</summary>
        public void RequireWhole()
        {
            if (Problem != null) throw new InvalidOperationException("stored bans are incomplete, see the connector log: " + Problem);
        }

        public void Put(ulong id, string name, string reason, DateTime? expires)
        {
            Change(id, new Entry { Name = name, Reason = reason, ExpiresAt = expires });
        }

        public void Remove(ulong id) { lock (_lock) if (_map.ContainsKey(id)) Change(id, null); }

        /// <summary>For a ban the game list no longer holds: dropped from memory, and from the file when the store is whole.</summary>
        public void Forget(ulong id)
        {
            lock (_lock)
            {
                if (Problem == null) Remove(id);
                else _map.Remove(id);
            }
        }

        public Entry Get(ulong id) { lock (_lock) return _map.TryGetValue(id, out Entry e) ? e : null; }

        public List<ulong> Expired(DateTime now)
        {
            lock (_lock) return _map.Where(kv => kv.Value.ExpiresAt != null && kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList();
        }

        void Change(ulong id, Entry entry)
        {
            lock (_lock)
            {
                RequireWhole();
                _map.TryGetValue(id, out Entry previous);
                Assign(id, entry);
                try { Save(); }
                catch (Exception e)
                {
                    Assign(id, previous);
                    throw new InvalidOperationException("the ban list could not be saved: " + e.Message);
                }
            }
        }

        void Assign(ulong id, Entry entry)
        {
            if (entry == null) _map.Remove(id);
            else _map[id] = entry;
        }

        // Takes in every entry it can read; returns what was wrong, or null.
        string Parse(byte[] bytes)
        {
            JObject stored;
            try
            {
                using (var reader = new JsonTextReader(new StringReader(new UTF8Encoding(false).GetString(bytes))) { DateParseHandling = DateParseHandling.None })
                    stored = JToken.ReadFrom(reader) as JObject;
            }
            catch (Exception e) { return "not a readable ban list (" + e.Message + ")"; }
            if (stored == null) return "the ban list is empty or cut off";

            int unreadable = 0;
            foreach (var kv in stored)
            {
                if (!ulong.TryParse(kv.Key, out ulong id) || !(kv.Value is JObject o) || !TryEntry(o, out Entry entry)) { unreadable++; continue; }
                _map[id] = entry;
            }
            return unreadable == 0 ? null : unreadable + " of " + stored.Count + " stored bans could not be read";
        }

        // ExpiresAt is always written, null for a permanent ban: an entry without it lost its expiry.
        static bool TryEntry(JObject o, out Entry entry)
        {
            entry = null;
            JToken exp = o["ExpiresAt"], name = o["Name"], reason = o["Reason"];
            if (exp == null || !IsTextOrNull(name) || !IsTextOrNull(reason)) return false;
            DateTime? expires = null;
            if (exp.Type != JTokenType.Null)
            {
                if (exp.Type != JTokenType.String || !Args.TryParseIso8601((string)exp, out DateTime d)) return false;
                expires = d;
            }
            entry = new Entry { Name = (string)name, Reason = (string)reason, ExpiresAt = expires };
            return true;
        }

        static bool IsTextOrNull(JToken t) { return t == null || t.Type == JTokenType.Null || t.Type == JTokenType.String; }

        string UnrestoredCopy()
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(_path));
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder, Path.GetFileNameWithoutExtension(_path) + ".unreadable-*" + Path.GetExtension(_path)).FirstOrDefault()
                : null;
        }

        // Named after the content, so starting again with the same broken file keeps one copy.
        string KeepCopy(byte[] bytes)
        {
            string hash;
            using (var sha = SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").Substring(0, 12).ToLowerInvariant();
            string copy = Path.ChangeExtension(_path, ".unreadable-" + hash + Path.GetExtension(_path));
            if (!File.Exists(copy)) WriteInOneStep(copy, bytes);
            return copy;
        }

        void Save()
        {
            var toStore = _map.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => new JObject
            {
                ["Name"] = kv.Value.Name,
                ["Reason"] = kv.Value.Reason,
                ["ExpiresAt"] = kv.Value.ExpiresAt == null ? null : (JToken)Args.FormatIso8601(kv.Value.ExpiresAt.Value),
            });
            WriteInOneStep(_path, new UTF8Encoding(false).GetBytes(JsonConvert.SerializeObject(toStore, Formatting.Indented)));
        }

        // A failed write leaves the previous file, never half of the new one.
        static void WriteInOneStep(string path, byte[] bytes)
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
