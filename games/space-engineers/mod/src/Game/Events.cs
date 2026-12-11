using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using TakaroSpaceEngineers.Core;
using TakaroSpaceEngineers.Protocol;

namespace TakaroSpaceEngineers.Game
{
    /// <summary>
    /// Turns game signals (already copied off the game objects by the plugin) into the six Takaro events.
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

        // log budget
        DateTime _logWindow = DateTime.UtcNow;
        int _logCount, _logDropped;

        public Events(PlayerRegistry players, Config cfg, ILog log, Action<string, JObject> emit)
        {
            _players = players; _cfg = cfg; _log = log; _emit = emit;
        }

        static JObject With(PlayerRecord r, JObject data)
        {
            data["player"] = PlayerRegistry.ToTakaro(r);
            JObject pos = PlayerRegistry.PositionOf(r);
            if (pos != null) data["position"] = pos;
            return data;
        }

        /// <summary>Once per session, whatever the game raises twice.</summary>
        public void Connected(OnlinePlayer p)
        {
            PlayerRecord r = _players.Touch(p);
            lock (_lock) if (!_connected.Add(p.GameId)) return;
            _players.Save();
            _emit("player-connected", With(r, new JObject()));
        }

        /// <summary>Kick, ban, crash and leave all end here. The player object is gone by then, so the last known record is used.</summary>
        public void Disconnected(string gameId)
        {
            lock (_lock) if (!_connected.Remove(gameId)) return;
            PlayerRecord r = _players.Get(gameId);
            if (r == null) return;
            JObject data = With(r, new JObject());
            _players.SetOffline(gameId);
            _players.Save();
            _emit("player-disconnected", data);
        }

        /// <summary>Closes every open session (server stop). Returns how many there were.</summary>
        public int DisconnectAll()
        {
            List<string> open;
            lock (_lock) open = _connected.ToList();
            foreach (string id in open) Disconnected(id);
            return open.Count;
        }

        /// <summary>channel is the game's ChatChannel name. Scripted, bot and broadcast-block text is never player chat.</summary>
        public void Chat(OnlinePlayer p, string channel, string text, OnlinePlayer recipient)
        {
            if (string.IsNullOrEmpty(text)) return;
            string to;
            switch (channel)
            {
                case "Global": to = "global"; break;
                case "Faction": to = "team"; break;
                case "Private": to = "whisper"; break;
                default: return;
            }
            JObject data = With(_players.Touch(p), new JObject { ["channel"] = to, ["msg"] = text });
            if (to == "whisper" && recipient != null) data["recipient"] = PlayerRegistry.ToTakaro(_players.Touch(recipient));
            _emit("chat-message", data);
        }

        /// <summary>cause is the game's damage type; killer is the player behind it when there was one (not the victim).</summary>
        public void Death(OnlinePlayer victim, string cause, OnlinePlayer killer)
        {
            JObject data = With(_players.Touch(victim), new JObject());
            if (killer != null && killer.GameId != victim.GameId) data["attacker"] = PlayerRegistry.ToTakaro(_players.Touch(killer));
            // EventPlayerDeath is a whitelist (player, attacker, position): the cause stays in our log only.
            _log.Debug("death of " + victim.GameId + ": " + cause);
            _emit("player-death", data);
        }

        public void EntityKilled(OnlinePlayer killer, string entity, string weapon)
        {
            _emit("entity-killed", With(_players.Touch(killer), new JObject { ["entity"] = entity, ["weapon"] = weapon }));
        }

        static readonly Regex LinePrefix = new Regex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} - Thread:\s*\d+ ->\s*", RegexOptions.Compiled);
        // Periodic statistics, and the internal steps of each autosave ("Autosave initiated" stays as the one line per save).
        static readonly string[] Noise =
        {
            "GC Memory:", "STATISTICS", "MEMORY LEGEND", "MEMORY VALUES", "Loading voxel ", "[Takaro]", "Optimizing physics step",
            "Session snapshot save - ", "Saving world - ", "Saving Sandbox world configuration file", "MyAsyncSaving.InProgress:",
            "Making world state snapshot", "IsServer: ", "Info: GridStorage: copied", "Directory cleanup:", "Checking file access for files",
            "Character state: ", "Before snapshot.", "After snapshot.", "Autosave", "Next activation in", "MyGlobalEvent.RecalculateActivationTime",
            "hkFreeListMemorySystem memory overview", "-------", "Peak usage:",
        };

        /// <summary>The number rows of the physics engine's memory report at world unload ("1234 allocated by heap").</summary>
        static readonly System.Text.RegularExpressions.Regex HavokMemoryRow =
            new System.Text.RegularExpressions.Regex(@"^\d+ +(\( *\d+%\) +)?(allocated by|used in|unused in|peak |reported total|computed total)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>A raw server log line as Takaro should show it, or null for periodic statistics and our own lines.</summary>
        public static string CleanLogLine(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string line = LinePrefix.Replace(raw.TrimEnd(), "").Trim();
            if (line.Length == 0 || (line != "Autosave initiated" && Noise.Any(n => line.StartsWith(n, StringComparison.Ordinal))) || HavokMemoryRow.IsMatch(line)) return null;
            return line.Length > 2000 ? line.Substring(0, 2000) : line;
        }

        /// <summary>Server log lines, at most LogLinesPerMinute (Takaro rate-limits log events per server).</summary>
        public void Log(string raw)
        {
            if (!_cfg.ForwardLog) return;
            string line = CleanLogLine(raw);
            if (line == null) return;
            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                if (now - _logWindow >= TimeSpan.FromMinutes(1))
                {
                    if (_logDropped > 0) _log.Info("log: " + _logDropped + " server log lines over the budget of " + _cfg.LogLinesPerMinute + "/min were not forwarded");
                    _logWindow = now; _logCount = 0; _logDropped = 0;
                }
                if (_logCount >= _cfg.LogLinesPerMinute) { _logDropped++; return; }
                _logCount++;
            }
            _emit("log", new JObject { ["msg"] = line });
        }
    }
}
