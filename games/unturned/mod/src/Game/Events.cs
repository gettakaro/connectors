using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using TakaroUnturned.Core;
using TakaroUnturned.Protocol;

namespace TakaroUnturned.Game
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
        readonly Func<string> _dimension;
        readonly object _lock = new object();
        readonly HashSet<string> _connected = new HashSet<string>();

        // log budget
        DateTime _logWindow = DateTime.UtcNow;
        int _logCount, _logDropped;

        public Events(PlayerRegistry players, Config cfg, ILog log, Action<string, JObject> emit, Func<string> dimension)
        {
            _players = players; _cfg = cfg; _log = log; _emit = emit; _dimension = dimension ?? (() => null);
        }

        JObject Position(OnlinePlayer p)
        {
            var o = new JObject { ["x"] = Math.Round(p.X, 2), ["y"] = Math.Round(p.Y, 2), ["z"] = Math.Round(p.Z, 2) };
            string dim = _dimension();
            if (dim != null) o["dimension"] = dim;
            return o;
        }

        /// <summary>Once per session: a reconnect after a crash or a duplicate hook call does not double the event.</summary>
        public void Connected(OnlinePlayer p)
        {
            PlayerRecord r = _players.Touch(p);
            lock (_lock) if (!_connected.Add(p.SteamId)) return;
            _players.Save();
            _emit("player-connected", new JObject { ["player"] = PlayerRegistry.ToTakaro(r), ["position"] = Position(p) });
        }

        /// <summary>Kick, ban and leave all pass through the game's own disconnect hook; this emits once per session.</summary>
        public void Disconnected(OnlinePlayer p)
        {
            lock (_lock) if (!_connected.Remove(p.SteamId)) return;
            PlayerRecord r = _players.Touch(p);
            _players.SetOffline(p.SteamId);
            _players.Save();
            _emit("player-disconnected", new JObject { ["player"] = PlayerRegistry.ToTakaro(r), ["position"] = Position(p) });
        }

        /// <summary>Players already online when the connector starts (module reload) count as connected without an event.</summary>
        public void AlreadyOnline(IEnumerable<OnlinePlayer> online)
        {
            foreach (OnlinePlayer p in online) { _players.Touch(p); lock (_lock) _connected.Add(p.SteamId); }
        }

        /// <summary>mode is Unturned's EChatMode name: GLOBAL, LOCAL, GROUP (WELCOME/SAY are server text, never player chat).</summary>
        public void Chat(OnlinePlayer p, string mode, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string channel;
            switch (mode)
            {
                case "GLOBAL": channel = "global"; break;
                case "LOCAL": channel = "global"; break; // Takaro has no proximity channel
                case "GROUP": channel = "team"; break;
                default: return;
            }
            PlayerRecord r = _players.Touch(p);
            var data = new JObject
            {
                ["player"] = PlayerRegistry.ToTakaro(r),
                ["channel"] = channel,
                ["msg"] = text,
                ["position"] = Position(p),
            };
            _emit("chat-message", data);
        }

        /// <summary>cause is Unturned's EDeathCause name; killer is the instigating player when it was one (not the victim).</summary>
        public void Death(OnlinePlayer victim, string cause, string limb, OnlinePlayer killer)
        {
            PlayerRecord v = _players.Touch(victim);
            var data = new JObject { ["player"] = PlayerRegistry.ToTakaro(v), ["position"] = Position(victim) };
            if (killer != null && killer.SteamId != victim.SteamId)
            {
                PlayerRecord k = _players.Touch(killer);
                data["attacker"] = PlayerRegistry.ToTakaro(k);
            }
            // EventPlayerDeath is a whitelist (player, attacker, position): the cause and limb stay in our log only.
            _log.Debug("death of " + victim.SteamId + ": " + cause + " / " + limb);
            _emit("player-death", data);
        }

        public void EntityKilled(OnlinePlayer killer, string entity, string weapon)
        {
            PlayerRecord r = _players.Touch(killer);
            _emit("entity-killed", new JObject
            {
                ["player"] = PlayerRegistry.ToTakaro(r),
                ["entity"] = string.IsNullOrEmpty(entity) ? "unknown" : entity,
                ["weapon"] = string.IsNullOrEmpty(weapon) ? "fists" : weapon,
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
