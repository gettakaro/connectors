using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TakaroUnturned.Core;
using TakaroUnturned.Map;
using TakaroUnturned.Protocol;

namespace TakaroUnturned.Game
{
    /// <summary>A structured failure answered as an error, never a fake success.</summary>
    public sealed class ActionFailure : Exception
    {
        public readonly string Code;
        public ActionFailure(string message, string code = ErrorCodes.GameError) : base(message) { Code = code; }
    }

    public sealed class UnknownActionException : Exception
    {
        public UnknownActionException(string action) : base("unknown action '" + action + "'") { }
    }

    /// <summary>Implements each Takaro action against IGame. No WebSocket types here; game calls go through IMainThread.</summary>
    public sealed class Actions
    {
        readonly IGame _game;
        readonly IMainThread _main;
        readonly PlayerRegistry _players;
        readonly Config _cfg;
        readonly ILog _log;
        readonly MapService _map;
        readonly Action _afterShutdownReply;

        public GameProfile Profile;

        public Actions(IGame game, IMainThread main, PlayerRegistry players, Config cfg, ILog log, MapService map, Action afterShutdownReply)
        {
            _game = game; _main = main; _players = players; _cfg = cfg; _log = log; _map = map; _afterShutdownReply = afterShutdownReply;
        }

        public static readonly string[] Supported =
        {
            "testReachability", "getPlayers", "getPlayer", "getPlayerLocation", "getPlayerInventory", "getPlayerProgression", "giveItem",
            "listItems", "listEntities", "listLocations", "executeConsoleCommand", "sendMessage", "teleportPlayer", "kickPlayer",
            "banPlayer", "unbanPlayer", "listBans", "shutdown", "getMapTile", "getGameIcon",
        };

        /// <summary>What a v1 identify declares; getMapTile is covered by the `map` capability. getMapInfo (v0 only) is not offered.</summary>
        public static IEnumerable<string> Declared { get { return Supported; } }

        public static void Classify(Exception e, out string code, out string message)
        {
            Exception inner = e is AggregateException ae && ae.InnerException != null ? ae.InnerException : e;
            message = inner.Message;
            if (inner is UnknownActionException) code = ErrorCodes.Unsupported;
            else if (inner is ArgsException) code = ErrorCodes.InvalidArgs;
            else if (inner is MapNotFoundException) code = ErrorCodes.NotFound;
            else if (inner is ActionFailure af) code = af.Code;
            else { code = ErrorCodes.Internal; message = inner.GetType().Name + ": " + inner.Message; }
        }

        public async Task<JToken> Run(string action, Args a)
        {
            switch (action)
            {
                case "testReachability": return await TestReachability();
                case "getPlayers": return await GetPlayers();
                case "getPlayer": return await GetPlayer(a.RequirePlayerGameId());
                case "getPlayerLocation": return await GetPlayerLocation(a.RequirePlayerGameId());
                case "getPlayerInventory": return await GetPlayerInventory(a.RequirePlayerGameId());
                case "getPlayerProgression": return await GetPlayerProgression(a.RequirePlayerGameId());
                case "giveItem": return await GiveItem(a);
                case "listItems": return Catalog(await _main.Run(() => _game.Items()));
                case "listEntities": return Catalog(await _main.Run(() => _game.Entities()));
                case "listLocations": return await ListLocations();
                case "executeConsoleCommand": return await ExecuteConsoleCommand(a.Str("command"));
                case "sendMessage": return await SendMessage(a);
                case "teleportPlayer": return await Teleport(a);
                case "kickPlayer": return await Kick(a);
                case "banPlayer": return await Ban(a);
                case "unbanPlayer": return await Unban(a.RequirePlayerGameId());
                case "listBans": return await ListBans();
                case "shutdown": return await Shutdown(a);
                case "getMapTile": return await GetMapTile(a);
                case "getGameIcon": return Profile?.IconAnswer() ?? throw new UnknownActionException(action);
                default: throw new UnknownActionException(action);
            }
        }

        /// <summary>Runs one Takaro request and answers it on its own requestId: the result, or a structured error.</summary>
        public async Task Answer(TakaroClient client, InboundRequest req)
        {
            try
            {
                Args args = Args.Parse(req.RawArgs);
                if (_cfg.Debug && args.Raw.Count > 0)
                {
                    var shown = (JObject)args.Raw.DeepClone();
                    if (shown["player"] is JObject) shown["player"] = new JObject { ["gameId"] = args.PlayerGameId() };
                    _log.Debug(req.Action + " args " + LogText.Clip(shown.ToString(Newtonsoft.Json.Formatting.None), 400));
                }
                V1Tiles = client.ProtocolVersion >= 1;
                JToken result = await Run(req.Action, args);
                client.SendResponse(req.RequestId, result);
            }
            catch (Exception e)
            {
                Classify(e, out string code, out string msg);
                if (code == ErrorCodes.NotFound && req.Action == "getMapTile") _log.Debug(req.Action + ": " + msg);
                else _log.Warn(req.Action + " failed (" + code + "): " + msg);
                client.SendError(req.RequestId, msg, code);
            }
        }

        // ---------------------------------------------------------------- server

        async Task<JToken> TestReachability()
        {
            string why = await _main.Run(() => _game.NotReadyReason());
            return new JObject { ["connectable"] = why == null, ["reason"] = why };
        }

        async Task<JToken> Shutdown(Args a)
        {
            if (!_cfg.EnableDestructiveCommands)
                throw new ActionFailure("shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in TakaroConfig.txt to allow it");
            await Task.Yield();
            _afterShutdownReply();
            return JValue.CreateNull();
        }

        // ---------------------------------------------------------------- players

        public async Task<List<PlayerRecord>> OnlinePlayers()
        {
            List<OnlinePlayer> online = await _main.Run(() => _game.Online());
            return _players.Update(online);
        }

        async Task<PlayerRecord> OnlineByGameId(string gameId)
        {
            foreach (PlayerRecord r in await OnlinePlayers())
                if (r.SteamId == gameId) return r;
            return null;
        }

        async Task<PlayerRecord> RequireOnline(string gameId)
        {
            return await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online", ErrorCodes.NotFound);
        }

        async Task<JToken> GetPlayers()
        {
            var arr = new JArray();
            foreach (PlayerRecord r in await OnlinePlayers()) arr.Add(PlayerRegistry.ToTakaro(r));
            return arr;
        }

        /// <summary>Always a valid IGamePlayer: Takaro calls it for offline players too (commandTrigger).</summary>
        async Task<JToken> GetPlayer(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId) ?? _players.Get(gameId);
            if (r != null) return PlayerRegistry.ToTakaro(r);
            if (!PlayerRegistry.IsSteamId(gameId)) return JValue.CreateNull();
            return PlayerRegistry.Identity(gameId, null);
        }

        async Task<JToken> GetPlayerLocation(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId) ?? _players.Get(gameId);
            JObject pos = PlayerRegistry.PositionOf(r);
            if (pos == null) return JValue.CreateNull();
            string dim = _map?.DimensionId;
            if (dim != null) pos["dimension"] = dim;
            return pos;
        }

        async Task<JToken> GetPlayerInventory(string gameId)
        {
            await RequireOnline(gameId);
            List<InventoryItem> items = await _main.Run(() => _game.Inventory(gameId));
            return InventoryJson(items);
        }

        /// <summary>Unturned keeps every item in its own slot; equal code and quality become one row with the count.</summary>
        public static JArray InventoryJson(IEnumerable<InventoryItem> items)
        {
            var rows = new List<InventoryItem>();
            foreach (InventoryItem i in items)
            {
                InventoryItem row = rows.Find(r => r.Code == i.Code && r.Quality == i.Quality);
                if (row != null) row.Amount += i.Amount;
                else rows.Add(new InventoryItem { Code = i.Code, Name = i.Name, Amount = i.Amount, Quality = i.Quality });
            }
            var arr = new JArray();
            foreach (InventoryItem i in rows)
            {
                var o = new JObject { ["code"] = i.Code, ["name"] = i.Name, ["amount"] = i.Amount };
                if (i.Quality >= 0) o["quality"] = i.Quality.ToString(CultureInfo.InvariantCulture);
                arr.Add(o);
            }
            return arr;
        }

        /// <summary>One track per skill (key speciality.skill). Unturned has no single character level, so no `character` track.</summary>
        async Task<JToken> GetPlayerProgression(string gameId)
        {
            if (await OnlineByGameId(gameId) == null) return JValue.CreateNull();
            PlayerProgress p = await _main.Run(() => _game.Progress(gameId));
            if (p == null) return JValue.CreateNull();
            var arr = new JArray();
            foreach (SkillLevel s in p.Skills)
                arr.Add(new JObject { ["key"] = s.Speciality + "." + s.Key, ["name"] = s.Name, ["level"] = s.Level });
            return arr;
        }

        // ---------------------------------------------------------------- catalogue

        static JArray Catalog(List<CatalogEntry> entries)
        {
            var arr = new JArray();
            foreach (CatalogEntry e in entries)
            {
                var o = new JObject { ["code"] = e.Code, ["name"] = e.Name };
                if (!string.IsNullOrEmpty(e.Description)) o["description"] = e.Description;
                arr.Add(o);
            }
            return arr;
        }

        async Task<JToken> ListLocations()
        {
            List<LocationEntry> locs = await _main.Run(() => _game.Locations());
            var arr = new JArray();
            string dim = _map?.DimensionId;
            foreach (LocationEntry l in locs)
            {
                var pos = new JObject { ["x"] = Math.Round(l.X, 2), ["y"] = Math.Round(l.Y, 2), ["z"] = Math.Round(l.Z, 2) };
                if (dim != null) pos["dimension"] = dim;
                arr.Add(new JObject { ["name"] = l.Name, ["code"] = l.Name, ["position"] = pos });
            }
            return arr;
        }

        public const int MaxGiveAmount = 10000;

        async Task<JToken> GiveItem(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            string item = a.Str("item") ?? a.Str("code") ?? a.Str("name");
            if (string.IsNullOrEmpty(item)) throw new ArgsException("missing item");
            int amount = (int)Math.Round(a.Num("amount") ?? 1);
            if (amount < 1) throw new ActionFailure("amount must be at least 1", ErrorCodes.InvalidArgs);
            if (amount > MaxGiveAmount) throw new ActionFailure("amount " + amount + " is above " + MaxGiveAmount, ErrorCodes.InvalidArgs);
            await RequireOnline(gameId);
            GiveResult r = await _main.Run(() => _game.Give(gameId, item, amount));
            if (!r.Ok) throw new ActionFailure(r.Error ?? "giveItem failed");
            _log.Info("gave " + amount + "x " + r.Name + " (" + r.Code + ") to " + gameId + (r.Dropped > 0 ? ", " + r.Dropped + " dropped at the player (inventory full)" : ""));
            return JValue.CreateNull();
        }

        // ---------------------------------------------------------------- chat and console

        async Task<JToken> SendMessage(Args a)
        {
            string text = a.Str("message");
            if (string.IsNullOrEmpty(text)) throw new ArgsException("missing message");
            JObject opts = a.Obj("opts");
            string recipient = null, sender = null;
            if (opts != null)
            {
                Args o = Args.Parse(opts);
                recipient = o.PlayerGameId() ?? (opts["recipient"] is JObject rc ? Args.Parse(rc).PlayerGameId() : null);
                sender = o.Str("senderNameOverride");
            }
            if (string.IsNullOrEmpty(sender)) sender = string.IsNullOrEmpty(_cfg.ChatSenderName) ? _cfg.ServerName : _cfg.ChatSenderName;
            string line = string.IsNullOrEmpty(sender) ? text : sender + ": " + text;
            bool sent = await _main.Run(() => _game.SendChat(line, recipient, _cfg.ChatColor, _cfg.ChatIconUrl));
            if (!sent) throw new ActionFailure("recipient " + recipient + " is not online", ErrorCodes.NotFound);
            return JValue.CreateNull();
        }

        async Task<JToken> ExecuteConsoleCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return new JObject { ["success"] = false, ["rawResult"] = "", ["errorMessage"] = "missing command" };
            command = command.Trim();
            string verb = command.Split(' ')[0];
            if (!_cfg.ConsoleAllowlist.Contains(verb))
                return new JObject
                {
                    ["success"] = false, ["rawResult"] = "",
                    ["errorMessage"] = "command_not_allowed: '" + verb + "' is not in CONSOLE_ALLOWLIST",
                };
            ConsoleOutput output = await _main.Run(() => _game.RunCommand(command));
            if (output == null)
                return new JObject { ["success"] = false, ["rawResult"] = "", ["errorMessage"] = "unknown command '" + verb + "'" };
            return new JObject
            {
                ["success"] = !output.Failed,
                ["rawResult"] = output.Text,
                ["errorMessage"] = output.Failed ? output.Text : null,
            };
        }

        // ---------------------------------------------------------------- world

        async Task<JToken> Teleport(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            double? x = a.Num("x"), y = a.Num("y"), z = a.Num("z");
            if (x == null || y == null || z == null) throw new ArgsException("teleportPlayer needs numeric x, y and z");
            await RequireOnline(gameId);
            bool ok = await _main.Run(() => _game.Teleport(gameId, (float)x.Value, (float)y.Value, (float)z.Value));
            if (!ok) throw new ActionFailure("teleport failed: player " + gameId + " has no body in the world (dead or loading)");
            return JValue.CreateNull();
        }

        async Task<JToken> GetMapTile(Args a)
        {
            if (_map == null || !V1Tiles) throw new UnknownActionException("getMapTile");
            double? zoom = a.Num("zoom") ?? a.Num("z"), x = a.Num("x"), y = a.Num("y");
            if (zoom == null || x == null || y == null) throw new ArgsException("getMapTile takes { dimension, zoom, x, y }");
            string dim = a.Str("dimension");
            if (dim != null && dim != _map.DimensionId) throw new MapNotFoundException("no map for dimension '" + dim + "'");
            byte[] png;
            try { png = await Task.Run(() => _map.Tile((int)zoom.Value, (int)x.Value, (int)y.Value)); }
            catch (ArgumentOutOfRangeException e) { throw new ArgsException(e.Message.Split('\n')[0]); }
            if (png == null) throw new MapNotFoundException("tile " + zoom + "/" + x + "/" + y + " lies outside the map");
            return new JObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) };
        }

        /// <summary>Set by the nexus from the negotiated protocol version: tiles exist only on protocol v1.</summary>
        public bool V1Tiles = true;

        // ---------------------------------------------------------------- moderation

        async Task<JToken> Kick(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            string reason = a.Str("reason") ?? "Kicked";
            await RequireOnline(gameId);
            bool ok = await _main.Run(() => _game.Kick(gameId, reason));
            if (!ok) throw new ActionFailure("kick failed: player " + gameId + " is not connected", ErrorCodes.NotFound);
            return JValue.CreateNull();
        }

        async Task<JToken> Ban(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            if (!PlayerRegistry.IsSteamId(gameId)) throw new ActionFailure("cannot ban '" + gameId + "': not a SteamID64", ErrorCodes.InvalidArgs);
            string reason = a.Str("reason");
            if (string.IsNullOrEmpty(reason)) reason = "Banned";
            DateTime? expires = BanExpiry(a.Raw["expiresAt"]);
            if (expires != null && expires.Value <= DateTime.UtcNow)
            {
                // To Takaro a ban past its expiry is valid but not in force, so this is a success.
                _log.Info("ban for " + gameId + " already ended at " + expires.Value.ToString("o", CultureInfo.InvariantCulture) + "; nothing to apply");
                return JValue.CreateNull();
            }
            uint now = await _main.Run(() => _game.Now());
            uint duration = BanDuration(expires, DateTime.UtcNow, now);
            await _main.Run(() => { _game.Ban(gameId, reason, duration); return true; });
            _log.Info("banned " + gameId + " for " + duration + "s (" + reason + ")");
            return JValue.CreateNull();
        }

        /// <summary>
        /// Seconds until expiresAt (at least 60). The game checks `now > banned + duration` in uint arithmetic, so the
        /// sum must not overflow: a permanent ban (no expiresAt) is the longest duration that still fits (ends in 2106),
        /// not uint.MaxValue, which would wrap and count as already expired.
        /// </summary>
        public static uint BanDuration(DateTime? expiresUtc, DateTime nowUtc, uint gameNow)
        {
            uint max = uint.MaxValue - gameNow - 1;
            if (expiresUtc == null) return max;
            double s = Math.Ceiling((expiresUtc.Value - nowUtc).TotalSeconds);
            if (s < 60) s = 60;
            return s >= max ? max : (uint)s;
        }

        /// <summary>Bans ending more than this far ahead are reported as permanent (expiresAt null).</summary>
        public const uint PermanentAfterSeconds = 50u * 365 * 24 * 3600;

        async Task<JToken> Unban(string gameId)
        {
            bool removed = await _main.Run(() => _game.Unban(gameId));
            if (!removed) _log.Info("unban " + gameId + ": no active ban");
            return JValue.CreateNull();
        }

        async Task<JToken> ListBans()
        {
            List<BanRow> rows = await _main.Run(() => _game.Bans());
            uint now = await _main.Run(() => _game.Now());
            var arr = new JArray();
            foreach (BanRow b in rows)
            {
                if (!PlayerRegistry.IsSteamId(b.SteamId)) continue;
                ulong end = (ulong)b.BannedAt + b.DurationSeconds;
                if (end > uint.MaxValue) end = 0; // wrapped: the game itself treats this row as expired
                if (end < now) continue; // expired, the game ignores it too
                bool permanent = end - now > PermanentAfterSeconds;
                PlayerRecord r = _players.Get(b.SteamId);
                var row = new JObject
                {
                    ["player"] = PlayerRegistry.Identity(b.SteamId, r?.Name),
                    ["reason"] = string.IsNullOrEmpty(b.Reason) ? null : b.Reason,
                    ["expiresAt"] = permanent ? null : DateTimeOffset.FromUnixTimeSeconds((long)end).UtcDateTime
                        .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                };
                arr.Add(row);
            }
            return arr;
        }

        static readonly System.Text.RegularExpressions.Regex IsoShape = new System.Text.RegularExpressions.Regex(
            @"^\d{4}-\d{2}-\d{2}([T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?)?$");

        /// <summary>
        /// banPlayer's expiresAt in UTC: null when absent or null (permanent). Anything else that is not an
        /// ISO 8601 date is invalid_args, never a permanent ban. A date without an offset is UTC.
        /// </summary>
        public static DateTime? BanExpiry(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null || t.Type == JTokenType.Undefined) return null;
            if (t.Type == JTokenType.Date)
            {
                object v = ((JValue)t).Value;
                if (v is DateTimeOffset o) return o.UtcDateTime;
                var d = (DateTime)v;
                return d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime();
            }
            // Only the ISO shape: DateTimeOffset.TryParse alone also takes "10:00" or "Jan 5".
            if (t.Type == JTokenType.String && IsoShape.IsMatch((string)t)
                && DateTimeOffset.TryParse((string)t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
                return parsed.UtcDateTime;
            throw new ActionFailure("expiresAt is not an ISO 8601 date: " + LogText.Clip(t.ToString(Newtonsoft.Json.Formatting.None), 60), ErrorCodes.InvalidArgs);
        }
    }
}
