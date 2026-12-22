using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TakaroScpsl.Core;
using TakaroScpsl.Protocol;

namespace TakaroScpsl.Game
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
        readonly Action _afterShutdownReply;

        public GameProfile Profile;

        public Actions(IGame game, IMainThread main, PlayerRegistry players, Config cfg, ILog log, Action afterShutdownReply)
        {
            _game = game; _main = main; _players = players; _cfg = cfg; _log = log; _afterShutdownReply = afterShutdownReply;
        }

        public static readonly string[] Supported =
        {
            "testReachability", "getPlayers", "getPlayer", "getPlayerLocation", "getPlayerInventory", "giveItem",
            "listItems", "listEntities", "listLocations", "executeConsoleCommand", "sendMessage", "teleportPlayer", "kickPlayer",
            "banPlayer", "unbanPlayer", "listBans", "shutdown", "getGameIcon",
        };

        /// <summary>What a v1 identify declares.</summary>
        public static IEnumerable<string> Declared { get { return Supported; } }

        public static void Classify(Exception e, out string code, out string message)
        {
            Exception inner = e is AggregateException ae && ae.InnerException != null ? ae.InnerException : e;
            message = inner.Message;
            if (inner is UnknownActionException) code = ErrorCodes.Unsupported;
            else if (inner is ArgsException) code = ErrorCodes.InvalidArgs;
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
                JToken result = await Run(req.Action, args);
                client.SendResponse(req.RequestId, result);
            }
            catch (Exception e)
            {
                Classify(e, out string code, out string msg);
                _log.Warn(req.Action + " failed (" + code + "): " + msg);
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
                if (r.Id == gameId) return r;
            return null;
        }

        async Task<PlayerRecord> RequireOnline(string gameId)
        {
            return await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online", ErrorCodes.NotFound);
        }

        /// <summary>Players reconnecting after a round restart; listed so that Takaro does not see them leave.</summary>
        public Func<List<OnlinePlayer>> Held = () => new List<OnlinePlayer>();

        async Task<JToken> GetPlayers()
        {
            var arr = new JArray();
            List<PlayerRecord> online = await OnlinePlayers();
            foreach (PlayerRecord r in online) arr.Add(PlayerRegistry.ToTakaro(r));
            foreach (OnlinePlayer p in Held())
                if (!online.Exists(r => r.Id == p.Id)) arr.Add(PlayerRegistry.ToTakaro(_players.Touch(p)));
            return arr;
        }

        /// <summary>Always a valid IGamePlayer: Takaro calls it for offline players too (commandTrigger).</summary>
        async Task<JToken> GetPlayer(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId) ?? _players.Get(gameId);
            if (r != null) return PlayerRegistry.ToTakaro(r);
            if (!PlayerRegistry.IsGameId(gameId)) return JValue.CreateNull();
            return PlayerRegistry.Identity(gameId, null);
        }

        async Task<JToken> GetPlayerLocation(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId) ?? _players.Get(gameId);
            return (JToken)PlayerRegistry.PositionOf(r) ?? JValue.CreateNull();
        }

        async Task<JToken> GetPlayerInventory(string gameId)
        {
            await RequireOnline(gameId);
            List<InventoryItem> items = await _main.Run(() => _game.Inventory(gameId));
            return InventoryJson(items);
        }

        /// <summary>Every item sits in its own slot and ammo is a reserve count; equal codes become one row.</summary>
        public static JArray InventoryJson(IEnumerable<InventoryItem> items)
        {
            var rows = new List<InventoryItem>();
            foreach (InventoryItem i in items)
            {
                InventoryItem row = rows.Find(r => r.Code == i.Code);
                if (row != null) row.Amount += i.Amount;
                else rows.Add(new InventoryItem { Code = i.Code, Name = i.Name, Amount = i.Amount });
            }
            var arr = new JArray();
            foreach (InventoryItem i in rows)
                arr.Add(new JObject { ["code"] = i.Code, ["name"] = i.Name, ["amount"] = i.Amount });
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
            foreach (LocationEntry l in locs)
            {
                var pos = new JObject { ["x"] = Math.Round(l.X, 2), ["y"] = Math.Round(l.Y, 2), ["z"] = Math.Round(l.Z, 2) };
                arr.Add(new JObject { ["name"] = l.Name, ["code"] = l.Code, ["position"] = pos });
            }
            return arr;
        }

        public const int MaxGiveAmount = 1000;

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
            bool sent = await _main.Run(() => _game.SendChat(text, sender, recipient, _cfg.ChatColor));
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
            string error = await _main.Run(() => _game.Teleport(gameId, (float)x.Value, (float)y.Value, (float)z.Value));
            if (error != null) throw new ActionFailure("teleport failed: " + error);
            return JValue.CreateNull();
        }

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

        /// <summary>A ban without expiresAt lasts this long; the game has no "forever".</summary>
        public const long PermanentSeconds = 100L * 365 * 24 * 3600;
        /// <summary>Bans ending more than this far ahead are reported as permanent (expiresAt null).</summary>
        public const long PermanentAfterSeconds = 50L * 365 * 24 * 3600;

        async Task<JToken> Ban(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            if (!PlayerRegistry.IsGameId(gameId)) throw new ActionFailure("cannot ban '" + gameId + "': not a player id", ErrorCodes.InvalidArgs);
            string reason = a.Str("reason");
            if (string.IsNullOrEmpty(reason)) reason = "Banned";
            DateTime? expires = ParseIso(a.Str("expiresAt"));
            // An end time we cannot read must not turn into a permanent ban.
            if (expires == null && a.Raw["expiresAt"] != null && a.Raw["expiresAt"].Type != JTokenType.Null && a.Str("expiresAt") != "")
                throw new ActionFailure("expiresAt is not a date: " + a.Raw["expiresAt"].ToString(Newtonsoft.Json.Formatting.None), ErrorCodes.InvalidArgs);
            long duration = BanDuration(expires, DateTime.UtcNow);
            string name = _players.Get(gameId)?.Name;
            await _main.Run(() => { _game.Ban(gameId, name, reason, duration); return true; });
            _log.Info("banned " + gameId + " for " + duration + "s (" + reason + ")");
            return JValue.CreateNull();
        }

        /// <summary>Seconds until expiresAt (at least 60, at most PermanentSeconds); no expiresAt is permanent.</summary>
        public static long BanDuration(DateTime? expiresUtc, DateTime nowUtc)
        {
            if (expiresUtc == null) return PermanentSeconds;
            double s = Math.Ceiling((expiresUtc.Value - nowUtc).TotalSeconds);
            if (s < 60) s = 60;
            return s >= PermanentSeconds ? PermanentSeconds : (long)s;
        }

        async Task<JToken> Unban(string gameId)
        {
            bool removed = await _main.Run(() => _game.Unban(gameId));
            if (!removed) _log.Info("unban " + gameId + ": no active ban");
            return JValue.CreateNull();
        }

        async Task<JToken> ListBans()
        {
            List<BanRow> rows = await _main.Run(() => _game.Bans());
            DateTime now = DateTime.UtcNow;
            var arr = new JArray();
            foreach (BanRow b in rows)
            {
                if (!PlayerRegistry.IsGameId(b.Id) || b.Expires <= now) continue;
                bool permanent = (b.Expires - now).TotalSeconds > PermanentAfterSeconds;
                string name = _players.Get(b.Id)?.Name ?? b.Name;
                arr.Add(new JObject
                {
                    ["player"] = PlayerRegistry.Identity(b.Id, name),
                    ["reason"] = string.IsNullOrEmpty(b.Reason) ? null : b.Reason,
                    ["expiresAt"] = permanent ? null : b.Expires.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                });
            }
            return arr;
        }

        static DateTime? ParseIso(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime d)
                ? d : (DateTime?)null;
        }
    }
}
