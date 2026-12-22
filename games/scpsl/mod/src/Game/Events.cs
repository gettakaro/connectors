using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using TakaroScpsl.Core;
using TakaroScpsl.Protocol;

namespace TakaroScpsl.Game
{
    /// <summary>
    /// Turns game signals (already copied off the game objects by the nexus) into the six Takaro events.
    /// Thread-safe; carries no game types so the contract tests can drive it.
    /// </summary>
    public sealed class Events
    {
        readonly PlayerRegistry _players;
        readonly ILog _log;
        readonly Action<string, JObject> _emit;
        readonly Config _cfg;
        readonly object _lock = new object();
        readonly HashSet<string> _connected = new HashSet<string>();

        // A round restart makes every client reconnect. Their leaves are held back; a player who returns in time
        // never left as far as Takaro is concerned.
        public static readonly TimeSpan RestartGrace = TimeSpan.FromSeconds(90);
        readonly Dictionary<string, OnlinePlayer> _held = new Dictionary<string, OnlinePlayer>();
        DateTime _restartUntil = DateTime.MinValue;

        // log budget
        DateTime _logWindow = DateTime.UtcNow;
        int _logCount, _logDropped;

        public Events(PlayerRegistry players, Config cfg, ILog log, Action<string, JObject> emit)
        {
            _players = players; _cfg = cfg; _log = log; _emit = emit;
        }

        JObject Position(OnlinePlayer p)
        {
            return new JObject { ["x"] = Math.Round(p.X, 2), ["y"] = Math.Round(p.Y, 2), ["z"] = Math.Round(p.Z, 2) };
        }

        /// <summary>Once per session: a reconnect after a crash or a duplicate hook call does not double the event.</summary>
        public void Connected(OnlinePlayer p)
        {
            lock (_lock) _held.Remove(p.Id);
            PlayerRecord r = _players.Touch(p);
            lock (_lock) if (!_connected.Add(p.Id)) return;
            _players.Save();
            _emit("player-connected", new JObject { ["player"] = PlayerRegistry.ToTakaro(r), ["position"] = Position(p) });
        }

        /// <summary>Kick, ban and leave all pass through the game's own disconnect hook; this emits once per session.</summary>
        public void Disconnected(OnlinePlayer p)
        {
            lock (_lock)
            {
                if (DateTime.UtcNow < _restartUntil && _connected.Contains(p.Id)) { _held[p.Id] = p; return; }
                if (!_connected.Remove(p.Id)) return;
            }
            PlayerRecord r = _players.Touch(p);
            _players.SetOffline(p.Id);
            _players.Save();
            _emit("player-disconnected", new JObject { ["player"] = PlayerRegistry.ToTakaro(r), ["position"] = Position(p) });
        }

        public void RoundRestarting() { lock (_lock) _restartUntil = DateTime.UtcNow + RestartGrace; }

        /// <summary>Players between two rounds: still online for Takaro.</summary>
        public List<OnlinePlayer> Held() { lock (_lock) return new List<OnlinePlayer>(_held.Values); }

        /// <summary>Reports the held players who did not come back. Called regularly; cheap when nobody is held.</summary>
        public void Tick(DateTime now)
        {
            List<OnlinePlayer> gone;
            lock (_lock)
            {
                if (_held.Count == 0 || now < _restartUntil) return;
                gone = new List<OnlinePlayer>(_held.Values);
                _held.Clear();
                _restartUntil = DateTime.MinValue;
            }
            foreach (OnlinePlayer p in gone) Disconnected(p);
        }

        /// <summary>The server is stopping: nobody held will come back.</summary>
        public void EndRestart() { lock (_lock) _restartUntil = DateTime.MinValue; Tick(DateTime.MaxValue); }

        /// <summary>Players already online when the connector starts count as connected without an event.</summary>
        public void AlreadyOnline(IEnumerable<OnlinePlayer> online)
        {
            foreach (OnlinePlayer p in online) { _players.Touch(p); lock (_lock) _connected.Add(p.Id); }
        }

        /// <summary>A line a player typed for chat (the game has no text chat of its own: client console).</summary>
        public void Chat(OnlinePlayer p, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            PlayerRecord r = _players.Touch(p);
            _emit("chat-message", new JObject
            {
                ["player"] = PlayerRegistry.ToTakaro(r),
                ["channel"] = "global",
                ["msg"] = text.Trim(),
                ["position"] = Position(p),
            });
        }

        /// <summary>killer is the attacking player when there is one (not the victim, not a dummy).</summary>
        public void Death(OnlinePlayer victim, string cause, OnlinePlayer killer)
        {
            PlayerRecord v = _players.Touch(victim);
            var data = new JObject { ["player"] = PlayerRegistry.ToTakaro(v), ["position"] = Position(victim) };
            if (killer != null && killer.Id != victim.Id)
                data["attacker"] = PlayerRegistry.ToTakaro(_players.Touch(killer));
            // EventPlayerDeath is a whitelist (player, attacker, position): the cause stays in our log only.
            _log.Debug("death of " + victim.Id + ": " + cause);
            _emit("player-death", data);
        }

        public void EntityKilled(OnlinePlayer killer, string entity, string weapon)
        {
            PlayerRecord r = _players.Touch(killer);
            _emit("entity-killed", new JObject
            {
                ["player"] = PlayerRegistry.ToTakaro(r),
                ["entity"] = string.IsNullOrEmpty(entity) ? "unknown" : entity,
                ["weapon"] = string.IsNullOrEmpty(weapon) ? "unknown" : weapon,
                ["position"] = Position(killer),
            });
        }

        /// <summary>Set once the level has loaded: the thousands of asset-loading progress lines before it are not forwarded.</summary>
        public volatile bool LogOpen;

        /// <summary>Console lines, at most LogLinesPerMinute (Takaro rate-limits log events per server).</summary>
        public void Log(string line)
        {
            if (!_cfg.ForwardLog || !LogOpen || string.IsNullOrWhiteSpace(line)) return;
            line = line.TrimEnd();
            if (line.StartsWith("[Takaro]", StringComparison.Ordinal)) return; // our own warnings mirrored to the console
            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                if (now - _logWindow >= TimeSpan.FromMinutes(1))
                {
                    if (_logDropped > 0) _log.Info("log: " + _logDropped + " console lines over the budget of " + _cfg.LogLinesPerMinute + "/min were not forwarded");
                    _logWindow = now; _logCount = 0; _logDropped = 0;
                }
                if (_logCount >= _cfg.LogLinesPerMinute) { _logDropped++; return; }
                _logCount++;
            }
            _emit("log", new JObject { ["msg"] = line.Length > 2000 ? line.Substring(0, 2000) : line });
        }
    }
}
