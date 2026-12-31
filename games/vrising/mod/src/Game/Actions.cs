using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectM;
using TakaroVRising.Core;
using TakaroVRising.Protocol;
using Stunlock.Network;
using Unity.Collections;
using Unity.Mathematics;

namespace TakaroVRising.Game
{
    public sealed class NotFoundException : Exception { public NotFoundException(string m) : base(m) { } }
    public sealed class UnsupportedException : Exception { public UnsupportedException(string m) : base(m) { } }

    /// <summary>Takaro actions. Each one that touches the game hops to the main thread through MainThread.Run.</summary>
    public sealed class Actions
    {
        readonly Config _cfg;
        readonly ILog _log;
        readonly BanStore _bans;
        public GameProfile Profile;
        public Catalog Catalog;

        /// <summary>The actions this build declares (the live-supported entries of the coverage registry).</summary>
        public static string[] Declared { get { return Coverage.DeclaredActions; } }

        public Actions(Config cfg, ILog log, BanStore bans) { _cfg = cfg; _log = log; _bans = bans; }

        public async Task<JToken> Run(string action, Args a)
        {
            switch (action)
            {
                case "testReachability": return await MainThread.Run<JToken>(Reachability);
                case "getPlayers": return await MainThread.Run<JToken>(GetPlayers);
                case "getPlayer": { string id = a.RequirePlayerGameId(); return await MainThread.Run<JToken>(() => GetPlayer(id)); }
                case "getPlayerLocation": { string id = a.RequirePlayerGameId(); return await MainThread.Run<JToken>(() => Location(id)); }
                case "teleportPlayer": return await Teleport(a);
                case "sendMessage": return await SendMessage(a);
                case "executeConsoleCommand": return await Console(a.Str("command"));
                case "kickPlayer": return await Kick(a);
                case "banPlayer": return await Ban(a);
                case "unbanPlayer": return await Unban(a);
                case "listBans": return await MainThread.Run<JToken>(ListBans);
                case "getPlayerInventory": { string id = a.RequirePlayerGameId(); return await MainThread.Run<JToken>(() => Inventory.Read(id, Catalog)); }
                case "giveItem": return await GiveItem(a);
                case "listItems": return await MainThread.Run<JToken>(() => Catalog.Items());
                case "listEntities": return await MainThread.Run<JToken>(() => Catalog.Entities());
                case "getPlayerProgression": { string id = a.RequirePlayerGameId(); return await MainThread.Run<JToken>(() => Progression.Read(id)); }
                case "getGameIcon":
                    {
                        JObject icon = Profile?.IconAnswer();
                        if (icon == null) throw new NotFoundException("no icon");
                        return icon;
                    }
                case "shutdown": return Shutdown();
                case "listLocations": return new JArray();
                default: throw new UnsupportedException("action " + action + " is not supported by the V Rising connector");
            }
        }

        public static void Classify(Exception e, out string code, out string message)
        {
            if (e is AggregateException ag && ag.InnerException != null) e = ag.InnerException;
            message = e.Message;
            if (e is ArgsException) code = ErrorCodes.InvalidArgs;
            else if (e is NotFoundException) code = ErrorCodes.NotFound;
            else if (e is UnsupportedException) code = ErrorCodes.Unsupported;
            else code = ErrorCodes.GameError;
        }

        JToken Reachability()
        {
            bool ok = Ecs.Ready && MainThread.Frames > 0;
            return new JObject { ["connectable"] = ok, ["reason"] = ok ? null : "server world not running" };
        }

        JToken GetPlayers()
        {
            var eos = Players.EosIds();
            var arr = new JArray();
            foreach (Players.Info p in Players.All())
                if (p.Connected && !string.IsNullOrEmpty(p.Name)) arr.Add(Players.ToJson(p, eos));
            return arr;
        }

        JToken GetPlayer(string id)
        {
            if (!Players.TryFind(id, out Players.Info p) || string.IsNullOrEmpty(p.Name)) return JValue.CreateNull();
            return Players.ToJson(p, Players.EosIds());
        }

        static Players.Info Require(string id)
        {
            if (!Players.TryFind(id, out Players.Info p)) throw new NotFoundException("no player with gameId " + id + " on this server");
            return p;
        }

        JToken Location(string id)
        {
            Players.Info p = Require(id);
            if (!Players.TryPosition(p, out float3 pos)) return JValue.CreateNull();
            return new JObject { ["x"] = R(pos.x), ["y"] = R(pos.y), ["z"] = R(pos.z) };
        }

        static double R(float f) { return Math.Round(f, 2); }

        async Task<JToken> Teleport(Args a)
        {
            string id = a.RequirePlayerGameId();
            double? x = a.Num("x"), y = a.Num("y"), z = a.Num("z");
            if (x == null || y == null || z == null) throw new ArgsException("teleportPlayer needs x, y and z");
            await MainThread.Run(() =>
            {
                Players.Info p = Require(id);
                if (!p.Connected) throw new InvalidOperationException("player is offline");
                Players.Teleport(p, new float3((float)x, (float)y, (float)z));
            });
            return JValue.CreateNull();
        }

        // ------------------------------------------------------------ chat

        async Task<JToken> SendMessage(Args a)
        {
            string msg = a.Str("message") ?? "";
            JObject opts = a.Obj("opts");
            string sender = opts != null && opts["senderNameOverride"]?.Type == JTokenType.String ? (string)opts["senderNameOverride"] : null;
            if (string.IsNullOrWhiteSpace(sender)) sender = _cfg.ChatSenderName;
            string recipient = null;
            if (opts?["recipient"] is JObject r)
            {
                recipient = r["gameId"]?.Type == JTokenType.String || r["gameId"]?.Type == JTokenType.Integer ? r["gameId"].ToString() : null;
                if (recipient == null && r["player"] is JObject rp && rp["gameId"] != null) recipient = rp["gameId"].ToString();
            }
            string text = Chat.Fit(string.IsNullOrEmpty(sender) ? msg : sender + ": " + msg);
            await MainThread.Run(() =>
            {
                if (recipient == null) Chat.ToAll(text);
                else
                {
                    Players.Info p = Require(recipient);
                    if (!p.Connected) throw new InvalidOperationException("recipient is offline");
                    Chat.ToUser(p, text);
                }
            });
            return JValue.CreateNull();
        }

        // ------------------------------------------------------------ console

        /// <summary>
        /// The dedicated server has no console a mod can drive, so executeConsoleCommand runs a small set of connector
        /// commands (CONSOLE_ALLOWLIST) and refuses the rest with command_not_allowed.
        /// </summary>
        async Task<JToken> Console(string command)
        {
            command = (command ?? "").Trim();
            string verb = command.Split(' ')[0].ToLowerInvariant();
            string rest = command.Length > verb.Length ? command.Substring(verb.Length).Trim() : "";
            if (verb.Length == 0 || !_cfg.ConsoleAllowlist.Contains(verb))
                return new JObject { ["success"] = false, ["rawResult"] = "", ["errorMessage"] = "command_not_allowed: '" + verb + "' is not in CONSOLE_ALLOWLIST" };
            if (verb == "nearby")
                return new JObject { ["success"] = true, ["rawResult"] = await Nearby(rest), ["errorMessage"] = null };
            string output = await MainThread.Run(() =>
            {
                switch (verb)
                {
                    case "help": return "connector commands: " + string.Join(", ", _cfg.ConsoleAllowlist.OrderBy(s => s));
                    case "version": return "V Rising " + (Profile?.GameVersion ?? "?") + ", takaro-vrising " + Plugin.Version;
                    case "players":
                        {
                            var sb = new StringBuilder();
                            int n = 0;
                            foreach (Players.Info p in Players.All())
                                if (p.Connected) { n++; sb.Append(p.Name).Append(" (").Append(p.GameId).Append(p.IsAdmin ? ", admin" : "").Append(")\n"); }
                            return n + " online\n" + sb;
                        }
                    case "say":
                        if (rest.Length == 0) throw new ArgsException("say needs a message");
                        Chat.ToAll(Chat.Fit(rest));
                        return "sent";
                    case "bans":
                        return string.Join("\n", ((JArray)ListBans()).Select(b => b["player"]?["gameId"] + " " + b["player"]?["name"] + " expires " + (b["expiresAt"]?.ToString() ?? "never")));
                    default: throw new UnsupportedException("unknown connector command " + verb);
                }
            });
            return new JObject { ["success"] = true, ["rawResult"] = output, ["errorMessage"] = null };
        }

        /// <summary>"nearby &lt;player name or id&gt; [count]": the closest living creatures to a player, with positions.</summary>
        async Task<string> Nearby(string rest)
        {
            string[] parts = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) throw new ArgsException("nearby needs a player name or id");
            int count = parts.Length > 1 && int.TryParse(parts[1], out int c) ? Math.Max(1, Math.Min(c, 50)) : 10;
            var (p, me, units) = await MainThread.Run(() =>
            {
                Players.Info pl = Players.All().FirstOrDefault(x => x.Connected && (x.GameId == Players.StripPlatform(parts[0]) || x.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase)));
                if (pl.PlatformId == 0) throw new NotFoundException("no online player " + parts[0]);
                if (!Players.TryPosition(pl, out float3 pos)) throw new InvalidOperationException("player has no position");
                // AggroConsumer is on creatures only. UnitLevel is also on ~200,000 world objects, and scanning those took longer
                // than Takaro waits for an answer.
                return (pl, pos, Ecs.All<AggroConsumer>());
            });
            // In chunks, so a server with many players and active creatures does not stall a frame.
            var found = new List<(float d, string name, float3 pos)>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int from = 0; from < units.Count; from += NearbyChunk)
            {
                int start = from;
                await MainThread.Run(() =>
                {
                    for (int i = start; i < Math.Min(start + NearbyChunk, units.Count); i++)
                    {
                        Unity.Entities.Entity e = units[i];
                        if (!Ecs.TryRead(e, out Unity.Transforms.Translation t) || math.distance(me, t.Value) > NearbyRadius) continue;
                        if (Ecs.Has<PlayerCharacter>(e)) continue;
                        if (Ecs.TryRead(e, out Health h) && h.IsDead) continue;
                        if (!Ecs.TryRead(e, out Stunlock.Core.PrefabGUID g)) continue;
                        Catalog.Entry entry = Catalog.ByGuid(g);
                        if (entry != null) found.Add((math.distance(me, t.Value), entry.Name, t.Value));
                    }
                });
            }
            var sb = new StringBuilder();
            foreach (var f in found.OrderBy(x => x.d).Take(count))
                sb.Append(f.name).Append(" at ").Append(F(f.pos.x)).Append(' ').Append(F(f.pos.y)).Append(' ').Append(F(f.pos.z))
                  .Append(" (").Append(F(f.d)).Append(" away)\n");
            _log.Debug("nearby: " + units.Count + " units scanned in " + clock.ElapsedMilliseconds + " ms");
            return found.Count + " creatures within " + NearbyRadius + " m of " + p.Name + " at " + F(me.x) + " " + F(me.y) + " " + F(me.z) + ":\n" + sb;
        }

        const int NearbyChunk = 600;
        const float NearbyRadius = 150f;

        static string F(float v) { return v.ToString("0.#", CultureInfo.InvariantCulture); }

        // ------------------------------------------------------------ moderation

        async Task<JToken> Kick(Args a)
        {
            string id = a.RequirePlayerGameId();
            string reason = a.Str("reason");
            await MainThread.Run(() =>
            {
                Players.Info p = Require(id);
                if (!p.Connected) throw new InvalidOperationException("player is offline");
                if (!string.IsNullOrEmpty(reason)) Chat.ToUser(p, Chat.Fit("Kicked: " + reason));
                Moderation.Kick(p.PlatformId, ConnectionStatusChangeReason.Kicked);
            });
            return JValue.CreateNull();
        }

        async Task<JToken> Ban(Args a)
        {
            string id = Players.StripPlatform(a.RequirePlayerGameId());
            if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong platformId)) throw new ArgsException("gameId is not a SteamID64");
            string reason = a.Str("reason");
            DateTime? expires = a.BanExpiry();
            if (expires != null && expires <= DateTime.UtcNow)
            {
                // To Takaro a ban past its expiry is valid but not in force, so this is a success.
                _log.Info("ban on " + platformId + " already ended at " + Args.FormatIso8601(expires.Value) + "; nothing to apply");
                return JValue.CreateNull();
            }
            _bans.RequireWhole();
            await MainThread.Run(() =>
            {
                string name = Players.TryFind(id, out Players.Info p) ? p.Name : null;
                _bans.Put(platformId, name, reason, expires);
                Moderation.AddBan(platformId);
                if (p.Connected)
                {
                    if (!string.IsNullOrEmpty(reason)) Chat.ToUser(p, Chat.Fit("Banned: " + reason));
                    Moderation.Kick(platformId, ConnectionStatusChangeReason.Banned);
                }
            });
            return JValue.CreateNull();
        }

        async Task<JToken> Unban(Args a)
        {
            string id = Players.StripPlatform(a.RequirePlayerGameId());
            if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong platformId)) throw new ArgsException("gameId is not a SteamID64");
            _bans.RequireWhole();
            await MainThread.Run(() => { Moderation.RemoveBan(platformId); _bans.Remove(platformId); });
            return JValue.CreateNull();
        }

        /// <summary>
        /// The game's ban list holds bare SteamIDs. Names come from the User entity or our ban store; a ban whose name
        /// is unknown is left out, because Takaro rejects the whole list when one entry has no player name.
        /// </summary>
        JToken ListBans()
        {
            // A short or expiry-less list would make Takaro drop or lengthen its own records of those bans.
            _bans.RequireWhole();
            var names = new Dictionary<ulong, string>();
            foreach (Players.Info p in Players.All()) if (!string.IsNullOrEmpty(p.Name)) names[p.PlatformId] = p.Name;
            var arr = new JArray();
            foreach (ulong id in Moderation.BannedIds())
            {
                BanStore.Entry stored = _bans.Get(id);
                string name = names.TryGetValue(id, out string n) ? n : stored?.Name;
                if (string.IsNullOrEmpty(name)) { _log.Debug("listBans: leaving out " + id + " (no known name)"); continue; }
                string gid = id.ToString(CultureInfo.InvariantCulture);
                arr.Add(new JObject
                {
                    ["player"] = new JObject { ["gameId"] = gid, ["name"] = name, ["steamId"] = gid, ["platformId"] = "steam:" + gid },
                    ["reason"] = stored?.Reason ?? "",
                    ["expiresAt"] = stored?.ExpiresAt == null ? null : (JToken)Args.FormatIso8601(stored.ExpiresAt.Value),
                });
            }
            return arr;
        }

        /// <summary>Main thread, from the tick: lifts timed bans whose time is up (game list and our store).</summary>
        public void ExpireBans()
        {
            foreach (ulong id in _bans.Expired(DateTime.UtcNow))
            {
                _log.Info("ban on " + id + " expired, lifting it");
                Moderation.RemoveBan(id);
                _bans.Forget(id);
            }
        }

        // ------------------------------------------------------------ economy

        async Task<JToken> GiveItem(Args a)
        {
            string id = a.RequirePlayerGameId();
            string item = a.Str("item") ?? a.Str("code") ?? a.Str("name");
            if (string.IsNullOrEmpty(item)) throw new ArgsException("giveItem needs item");
            double amount = a.Num("amount") ?? 1;
            if (amount < 1) throw new ArgsException("amount must be at least 1");
            await MainThread.Run(() =>
            {
                Players.Info p = Require(id);
                if (!p.Connected) throw new InvalidOperationException("player is offline");
                Catalog.Entry e = Catalog.ResolveItem(item);
                Inventory.Give(p, e, (int)Math.Min(amount, 100000));
                _log.Info("gave " + (int)amount + " x " + e.Name + " (" + e.Code + ") to " + p.Name);
            });
            return JValue.CreateNull();
        }

        JToken Shutdown()
        {
            if (!_cfg.EnableDestructiveCommands)
                throw new InvalidOperationException("shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in TakaroConfig.txt to allow it");
            // Respond first, then quit on the main thread a moment later.
            Task.Delay(1500).ContinueWith(_ => MainThread.Run(() => { _log.Info("shutdown requested by Takaro"); UnityEngine.Application.Quit(); }));
            return JValue.CreateNull();
        }
    }
}
