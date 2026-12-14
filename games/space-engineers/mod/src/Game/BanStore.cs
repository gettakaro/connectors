using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using TakaroSpaceEngineers.Protocol;

namespace TakaroSpaceEngineers.Game
{
    public sealed class BanNote
    {
        public string Reason;
        public DateTime? ExpiresAt;
    }

    /// <summary>
    /// Reason and expiry of bans, in bans.json. The server's own ban list (the Banned section of
    /// SpaceEngineers-Dedicated.cfg) decides who may join; it holds ids only, so the connector lifts timed bans itself.
    /// </summary>
    public sealed class BanStore
    {
        readonly string _path;
        readonly ILog _log;
        readonly object _lock = new object();
        readonly Dictionary<string, BanNote> _notes = new Dictionary<string, BanNote>();

        public BanStore(string path, ILog log)
        {
            _path = path; _log = log;
            if (path == null || !File.Exists(path)) return;
            try
            {
                var read = JsonConvert.DeserializeObject<Dictionary<string, BanNote>>(File.ReadAllText(path),
                    new JsonSerializerSettings { DateTimeZoneHandling = DateTimeZoneHandling.Utc });
                foreach (KeyValuePair<string, BanNote> e in read ?? new Dictionary<string, BanNote>()) if (e.Value != null) _notes[e.Key] = e.Value;
            }
            catch (Exception e)
            {
                // Keep the unreadable file: the next write would otherwise erase every expiry.
                string aside = path + ".broken";
                try { File.Copy(path, aside, true); } catch (Exception) { }
                log.Error("bans.json is unreadable (" + e.Message + "); kept a copy as " + aside + ". Timed bans in it will not be lifted.");
            }
        }

        public BanNote Get(string gameId) { lock (_lock) return _notes.TryGetValue(gameId, out BanNote n) ? n : null; }

        /// <summary>Throws ActionFailure, and keeps the previous note, when bans.json cannot be written.</summary>
        public void Set(string gameId, string reason, DateTime? expiresAt)
        {
            lock (_lock)
            {
                _notes.TryGetValue(gameId, out BanNote before);
                _notes[gameId] = new BanNote { Reason = reason, ExpiresAt = expiresAt };
                try { Write(); }
                catch (Exception)
                {
                    if (before == null) _notes.Remove(gameId); else _notes[gameId] = before;
                    throw;
                }
            }
        }

        /// <summary>Throws ActionFailure, and keeps the note, when bans.json cannot be written.</summary>
        public void Remove(string gameId) { lock (_lock) RemoveLocked(gameId); }

        void RemoveLocked(string gameId)
        {
            if (!_notes.TryGetValue(gameId, out BanNote before)) return;
            _notes.Remove(gameId);
            try { Write(); }
            catch (Exception) { _notes[gameId] = before; throw; }
        }

        /// <summary>
        /// Runs unban and drops the note in one step under the store lock, so a ban set meanwhile is neither lifted
        /// nor loses its note. when sees the current note (null: none) and decides; unban runs only if it agrees.
        /// Returns null when when declined, otherwise what unban returned.
        /// </summary>
        public bool? Lift(string gameId, Func<BanNote, bool> when, Func<bool> unban)
        {
            lock (_lock)
            {
                _notes.TryGetValue(gameId, out BanNote note);
                if (when != null && !when(note)) return null;
                bool removed = unban();
                RemoveLocked(gameId);
                return removed;
            }
        }

        public List<string> Expired(DateTime nowUtc)
        {
            lock (_lock) return _notes.Where(e => e.Value.ExpiresAt != null && e.Value.ExpiresAt <= nowUtc).Select(e => e.Key).ToList();
        }

        void Write()
        {
            if (_path == null) return;
            try { JsonFile.Write(_path, JsonConvert.SerializeObject(_notes, Formatting.Indented)); }
            catch (Exception e)
            {
                _log.Error("cannot write " + _path + ": " + e.Message);
                throw new ActionFailure("cannot save the ban note to " + Path.GetFileName(_path) + ": " + e.Message);
            }
        }
    }
}
