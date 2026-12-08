using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using ProjectM;
using ProjectM.Network;
using TakaroVRising.Protocol;
using Unity.Collections;
using Stunlock.Core;
using Unity.Entities;

namespace TakaroVRising.Game
{
    /// <summary>
    /// Turns game state into Takaro gameEvents. Presence comes from the connection flag of the User entities, diffed
    /// once a second on the main thread: kicks, bans, timeouts and normal quits all end up there, so each connect and
    /// disconnect is reported exactly once. A connect waits until the character has a name (new players name their
    /// vampire after joining). Chat comes from a prefix on ChatMessageSystem.OnUpdate, before the game consumes the
    /// events. Our own sendMessage output is a system message and never passes through that system (no echo).
    /// </summary>
    public sealed class Events
    {
        readonly Action<string, JObject> _emit;
        readonly ILog _log;
        public Catalog Catalog;
        // SteamID64 -> name reported at connect, for players Takaro currently knows as online.
        readonly Dictionary<ulong, string> _online = new Dictionary<ulong, string>();
        DateTime _nextPoll = DateTime.MinValue;
        bool _primed;

        public Events(Action<string, JObject> emit, ILog log) { _emit = emit; _log = log; }

        /// <summary>Main thread, every frame (cheap until the next poll is due).</summary>
        public void Tick()
        {
            if (DateTime.UtcNow < _nextPoll || !Ecs.Ready) return;
            _nextPoll = DateTime.UtcNow.AddSeconds(1);
            try { PollPresence(); }
            catch (Exception e) { _log.Warn("presence poll failed: " + e.GetType().Name + ": " + e.Message); }
        }

        void PollPresence()
        {
            var seen = new HashSet<ulong>();
            Dictionary<ulong, string> eos = null;
            foreach (Players.Info p in Players.All())
            {
                if (!p.Connected) continue;
                seen.Add(p.PlatformId);
                if (_online.ContainsKey(p.PlatformId) || string.IsNullOrEmpty(p.Name)) continue;
                _online[p.PlatformId] = p.Name;
                eos = eos ?? Players.EosIds();
                // Players already online when the connector starts are reported too, so Takaro's online list is right.
                _log.Info((_primed ? "player connected: " : "player online at start: ") + p.Name + " (" + p.GameId + ")");
                _emit("player-connected", new JObject { ["player"] = Players.ToJson(p, eos) });
            }
            _primed = true;
            var gone = new List<ulong>();
            foreach (var kv in _online) if (!seen.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (ulong id in gone)
            {
                string name = _online[id];
                _online.Remove(id);
                string gid = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                _log.Info("player disconnected: " + name + " (" + gid + ")");
                _emit("player-disconnected", new JObject
                {
                    ["player"] = new JObject { ["gameId"] = gid, ["name"] = name, ["steamId"] = gid, ["platformId"] = "steam:" + gid },
                });
            }
        }

        /// <summary>Main thread, from the ChatMessageSystem.OnUpdate prefix.</summary>
        public void OnChatSystem(ChatMessageSystem sys)
        {
            NativeArray<Entity> arr = sys._ChatMessageQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    Entity e = arr[i];
                    if (!Ecs.TryRead(e, out ChatMessageEvent ev) || !Ecs.TryRead(e, out FromCharacter from)) continue;
                    if (!Ecs.TryRead(from.User, out User u) || u.PlatformId == 0) continue;
                    string text = ev.MessageText.ToString();
                    var p = new Players.Info { PlatformId = u.PlatformId, Name = u.CharacterName.ToString() };
                    string channel = Channel(ev.MessageType);
                    if (channel == null) continue;
                    var data = new JObject
                    {
                        ["player"] = Players.ToJson(p),
                        ["channel"] = channel,
                        ["msg"] = text,
                    };
                    _log.Debug("chat " + ev.MessageType + " from " + p.Name + ": " + LogText.Clip(text, 200));
                    _emit("chat-message", data);
                }
            }
            finally { arr.Dispose(); }
        }

        /// <summary>
        /// Main thread, from the DeathEventListenerSystem.OnUpdate prefix. A dead player character is player-death (with
        /// the attacking player, when a player or a player's projectile or minion dealt the blow); a creature killed by a
        /// player is entity-killed, with the weapon the killer holds. Structures and resource nodes are ignored.
        /// </summary>
        public void OnDeathSystem(DeathEventListenerSystem sys)
        {
            NativeArray<Entity> arr = sys._DeathEventQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    if (!Ecs.TryRead(arr[i], out DeathEvent ev)) continue;
                    try { OnDeath(ev); }
                    catch (Exception e) { _log.Warn("death event failed: " + e.GetType().Name + ": " + e.Message); }
                }
            }
            finally { arr.Dispose(); }
        }

        void OnDeath(DeathEvent ev)
        {
            Entity killerChar = KillerCharacter(ev.Killer);
            JObject killer = killerChar == Entity.Null ? null : PlayerJson(killerChar);
            if (Ecs.TryRead(ev.Died, out PlayerCharacter _))
            {
                JObject victim = PlayerJson(ev.Died);
                if (victim == null) return;
                var data = new JObject { ["player"] = victim };
                if (killer != null && killerChar != ev.Died) data["attacker"] = killer;
                if (Ecs.TryRead(ev.Died, out Unity.Transforms.Translation t))
                    data["position"] = new JObject { ["x"] = t.Value.x, ["y"] = t.Value.y, ["z"] = t.Value.z };
                _log.Info("player died: " + victim["name"] + (killer != null && killerChar != ev.Died ? " (killed by " + killer["name"] + ")" : ""));
                _emit("player-death", data);
                return;
            }
            if (killer == null || !Ecs.TryRead(ev.Died, out PrefabGUID died)) return;
            Catalog.Entry creature = Catalog?.ByGuid(died);
            if (creature == null || !creature.Code.StartsWith("CHAR_", StringComparison.Ordinal)) return;
            string weapon = "Unarmed";
            if (Ecs.TryRead(killerChar, out Equipment eq) && eq.WeaponSlot.SlotId.GuidHash != 0)
            {
                Catalog.Entry w = Catalog.ByGuid(eq.WeaponSlot.SlotId);
                if (w != null) weapon = w.Name;
            }
            _log.Info("entity killed: " + creature.Name + " by " + killer["name"] + " with " + weapon);
            _emit("entity-killed", new JObject { ["player"] = killer, ["entity"] = creature.Name, ["weapon"] = weapon });
        }

        /// <summary>The player character behind a killer: itself, or the owner of a projectile, summon or area effect.</summary>
        static Entity KillerCharacter(Entity killer)
        {
            for (int hop = 0; hop < 3 && killer != Entity.Null && Ecs.EM.Exists(killer); hop++)
            {
                if (Ecs.Has<PlayerCharacter>(killer)) return killer;
                if (!Ecs.TryRead(killer, out EntityOwner o) || o.Owner == killer) break;
                killer = o.Owner;
            }
            return Entity.Null;
        }

        static JObject PlayerJson(Entity character)
        {
            if (!Ecs.TryRead(character, out PlayerCharacter pc) || !Ecs.TryRead(pc.UserEntity, out User u) || u.PlatformId == 0) return null;
            return Players.ToJson(new Players.Info { PlatformId = u.PlatformId, Name = u.CharacterName.ToString() });
        }

        /// <summary>Takaro's channel enum is global|team|friends|whisper. Local and region chat are public, so global.</summary>
        static string Channel(ChatMessageType t)
        {
            switch (t)
            {
                case ChatMessageType.Global:
                case ChatMessageType.Local:
                case ChatMessageType.Region: return "global";
                case ChatMessageType.Team: return "team";
                case ChatMessageType.Whisper: return "whisper";
                default: return null; // System messages are the server's own
            }
        }
    }
}
