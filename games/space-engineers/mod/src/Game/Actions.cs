using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TakaroSpaceEngineers.Core;
using TakaroSpaceEngineers.Protocol;

namespace TakaroSpaceEngineers.Game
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
        readonly BanStore _bans;
        readonly Config _cfg;
        readonly ILog _log;
        readonly Action _afterShutdownReply;
        readonly ConsoleCommands _console;

        public GameProfile Profile;
        /// <summary>A kicked or banned client drops to the menu at once, so the reason is shown in chat this long first.</summary>
        public TimeSpan ReasonDelay = TimeSpan.FromSeconds(3);
        /// <summary>How long a shutdown waits for its response to be written before the exit is scheduled anyway.</summary>
        public TimeSpan ShutdownReplyWait = TimeSpan.FromSeconds(5);

        public Actions(IGame game, IMainThread main, PlayerRegistry players, BanStore bans, Config cfg, ILog log, Action afterShutdownReply)
        {
            _game = game; _main = main; _players = players; _bans = bans; _cfg = cfg; _log = log; _afterShutdownReply = afterShutdownReply;
            _console = new ConsoleCommands(this, game, main);
        }

        public static readonly string[] Supported =
        {
            "testReachability", "getPlayers", "getPlayer", "getPlayerLocation", "getPlayerInventory", "getPlayerProgression", "giveItem",
            "listItems", "listEntities", "listLocations", "executeConsoleCommand", "sendMessage", "teleportPlayer", "kickPlayer",
            "banPlayer", "unbanPlayer", "listBans", "shutdown", "getGameIcon",
        };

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
                case "getPlayerProgression": return await GetPlayerProgression(a.RequirePlayerGameId());
                case "giveItem": return await GiveItem(a);
                case "listItems": await RequireReady(); return Catalog(await _main.Run(() => _game.Items()));
                case "listEntities": await RequireReady(); return Catalog(await _main.Run(() => _game.Entities()));
                case "listLocations": await RequireReady(); return await ListLocations();
                case "executeConsoleCommand": return await ExecuteConsoleCommand(a.Str("command"));
                case "sendMessage": return await SendMessage(a);
                case "teleportPlayer": return await Teleport(a);
                case "kickPlayer": await Kick(a.RequirePlayerGameId(), a.Str("reason")); return JValue.CreateNull();
                case "banPlayer": await Ban(a.RequirePlayerGameId(), a.Str("reason"), Expiry(a)); return JValue.CreateNull();
                case "unbanPlayer": await Unban(a.RequirePlayerGameId()); return JValue.CreateNull();
                case "listBans": return await ListBans();
                case "shutdown": return await Shutdown();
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
                Task<bool> written = client.SendResponse(req.RequestId, result);
                if (req.Action == "shutdown")
                {
                    // The server goes down right after, so the answer must have left first (bounded: a dead link must not block the stop).
                    if (await Task.WhenAny(written, Task.Delay(ShutdownReplyWait)) != written || !written.Result)
                        _log.Warn("shutting down without confirming that the shutdown response reached Takaro");
                    _afterShutdownReply();
                }
            }
            catch (Exception e)
            {
                Classify(e, out string code, out string msg);
                _log.Warn(req.Action + " failed (" + code + "): " + msg);
                _ = client.SendError(req.RequestId, msg, code);
            }
        }

        // ---------------------------------------------------------------- server

        async Task<JToken> TestReachability()
        {
            string why = await _main.Run(() => _game.NotReadyReason());
            return new JObject { ["connectable"] = why == null, ["reason"] = why };
        }

        async Task RequireReady()
        {
            string why = await _main.Run(() => _game.NotReadyReason());
            if (why != null) throw new ActionFailure(why);
        }

        /// <summary>Only checks that a shutdown is allowed; Answer schedules it once the response is written.</summary>
        async Task<JToken> Shutdown()
        {
            if (!_cfg.EnableDestructiveCommands)
                throw new ActionFailure("shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in TakaroConfig.txt to allow it");
            await Task.Yield();
            return JValue.CreateNull();
        }

        // ---------------------------------------------------------------- players

        public async Task<List<PlayerRecord>> OnlinePlayers()
        {
            long takenAt = 0;
            List<OnlinePlayer> online = await _main.Run(() => { takenAt = _players.Clock; return _game.Online(); });
            return _players.Update(online, takenAt);
        }

        async Task<PlayerRecord> OnlineByGameId(string gameId)
        {
            return (await OnlinePlayers()).FirstOrDefault(r => r.GameId == gameId);
        }

        async Task<PlayerRecord> RequireOnline(string gameId)
        {
            return await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online", ErrorCodes.NotFound);
        }

        async Task<JToken> GetPlayers()
        {
            return new JArray((await OnlinePlayers()).Select(PlayerRegistry.ToTakaro));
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
            return InventoryJson(items ?? new List<InventoryItem>()); // dead: the body and its items are gone
        }

        /// <summary>
        /// Stacks of the same item become one row. Ores and ingots come in fractions of a kilogram while Takaro counts
        /// whole items, so the sum is rounded down, and up to 1 for a smaller rest.
        /// </summary>
        public static JArray InventoryJson(IEnumerable<InventoryItem> items)
        {
            var arr = new JArray();
            foreach (IGrouping<string, InventoryItem> g in items.GroupBy(i => i.Code))
            {
                double sum = g.Sum(i => i.Amount);
                if (sum <= 0) continue;
                arr.Add(new JObject { ["code"] = g.Key, ["name"] = g.First().Name, ["amount"] = (long)Math.Max(1, Math.Floor(sum + 1e-6)) });
            }
            return arr;
        }

        /// <summary>One track per survival buff. The game has no single character level, so there is no `character` track.</summary>
        async Task<JToken> GetPlayerProgression(string gameId)
        {
            if (await OnlineByGameId(gameId) == null) return JValue.CreateNull();
            List<BuffLevel> buffs = await _main.Run(() => _game.Buffs(gameId));
            if (buffs == null) return JValue.CreateNull();
            return new JArray(buffs.Where(b => IsValidTrackKey(b.Key)).Take(200)
                .Select(b => new JObject { ["key"] = b.Key, ["name"] = b.Name, ["level"] = b.Level }));
        }

        /// <summary>Takaro drops a whole progression reading when one track key breaks its pattern.</summary>
        static readonly System.Text.RegularExpressions.Regex TrackKey =
            new System.Text.RegularExpressions.Regex(@"^[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9-]*)*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        internal static bool IsValidTrackKey(string key) =>
            !string.IsNullOrEmpty(key) && key.Length <= 128 && key != "character" && TrackKey.IsMatch(key);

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
            var arr = new JArray();
            foreach (LocationEntry l in await _main.Run(() => _game.Locations()))
            {
                var o = new JObject { ["name"] = l.Name, ["code"] = l.Code, ["position"] = PlayerRegistry.Position(l.X, l.Y, l.Z) };
                if (l.Radius > 0) o["radius"] = Math.Round(l.Radius);
                arr.Add(o);
            }
            return arr;
        }

        public const int MaxGiveAmount = 100000;

        async Task<JToken> GiveItem(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            string item = a.Str("item") ?? a.Str("code") ?? a.Str("name");
            if (string.IsNullOrEmpty(item)) throw new ArgsException("missing item");
            await Give(gameId, item, a.Num("amount") ?? 1);
            return JValue.CreateNull();
        }

        public async Task<GiveResult> Give(string gameId, string item, double amount)
        {
            if (!(amount >= 1)) throw new ActionFailure("amount must be at least 1", ErrorCodes.InvalidArgs);
            if (amount > MaxGiveAmount) throw new ActionFailure("amount " + amount.ToString(CultureInfo.InvariantCulture) + " is above " + MaxGiveAmount, ErrorCodes.InvalidArgs);
            await RequireOnline(gameId);
            GiveResult r = await _main.Run(() => _game.Give(gameId, item, (int)Math.Round(amount)));
            if (!r.Ok) throw new ActionFailure(r.Error ?? "giveItem failed");
            _log.Info("gave " + r.Given + "x " + r.Name + " (" + r.Code + ") to " + gameId + (r.Dropped > 0 ? ", " + r.Dropped + " of them dropped at the player (inventory full)" : ""));
            return r;
        }

        // ---------------------------------------------------------------- chat and console

        string Sender { get { return string.IsNullOrEmpty(_cfg.ChatSenderName) ? _cfg.ServerName : _cfg.ChatSenderName; } }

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
                // A recipient that names nobody must fail, never turn a whisper into a broadcast.
                JToken given = opts["recipient"];
                if (recipient == null && given != null && given.Type != JTokenType.Null && given.Type != JTokenType.Undefined)
                    throw new ArgsException("opts.recipient has no player gameId");
                sender = o.Str("senderNameOverride");
            }
            await Say(text, sender, recipient);
            return JValue.CreateNull();
        }

        public async Task Say(string text, string sender, string recipient)
        {
            await RequireReady();
            string from = string.IsNullOrEmpty(sender) ? Sender : sender;
            bool sent = await _main.Run(() => _game.SendChat(text, from, recipient, _cfg.ChatColor));
            if (!sent) throw new ActionFailure("recipient " + recipient + " is not online", ErrorCodes.NotFound);
        }

        async Task<JToken> ExecuteConsoleCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return ConsoleAnswer(false, "missing command");
            command = command.Trim();
            string verb = command.Split(' ')[0];
            if (!_cfg.ConsoleAllowlist.Contains(verb)) return ConsoleAnswer(false, "command_not_allowed: '" + verb + "' is not in CONSOLE_ALLOWLIST");
            try { return ConsoleAnswer(true, await _console.Run(command, _cfg.ConsoleAllowlist)); }
            catch (Exception e)
            {
                Classify(e, out string _, out string msg);
                return ConsoleAnswer(false, msg);
            }
        }

        static JObject ConsoleAnswer(bool ok, string text)
        {
            return new JObject { ["success"] = ok, ["rawResult"] = ok ? text : "", ["errorMessage"] = ok ? null : text };
        }

        // ---------------------------------------------------------------- world

        async Task<JToken> Teleport(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            double? x = a.Num("x"), y = a.Num("y"), z = a.Num("z");
            if (x == null || y == null || z == null) throw new ArgsException("teleportPlayer needs numeric x, y and z");
            await Teleport(gameId, x.Value, y.Value, z.Value);
            return JValue.CreateNull();
        }

        public async Task Teleport(string gameId, double x, double y, double z)
        {
            if (new[] { x, y, z }.Any(v => double.IsNaN(v) || double.IsInfinity(v))) throw new ActionFailure("coordinates must be finite numbers", ErrorCodes.InvalidArgs);
            await RequireOnline(gameId);
            bool ok = await _main.Run(() => _game.Teleport(gameId, x, y, z));
            if (!ok) throw new ActionFailure("teleport failed: player " + gameId + " has no body in the world (dead or choosing a spawn), or the place is outside the world");
        }

        // ---------------------------------------------------------------- moderation

        async Task TellReason(string gameId, string what, string reason)
        {
            if (string.IsNullOrEmpty(reason)) return;
            if (await _main.Run(() => _game.SendChat(what + reason, Sender, gameId, _cfg.ChatColor))) await Task.Delay(ReasonDelay);
        }

        public async Task Kick(string gameId, string reason)
        {
            await RequireOnline(gameId);
            await TellReason(gameId, "You are being kicked: ", reason);
            bool ok = await _main.Run(() => _game.Kick(gameId));
            if (!ok) throw new ActionFailure("player " + gameId + " left before the kick", ErrorCodes.NotFound);
            _log.Info("kicked " + gameId + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")"));
        }

        public async Task Ban(string gameId, string reason, DateTime? expiresUtc)
        {
            if (!PlayerRegistry.IsGameId(gameId)) throw new ActionFailure("cannot ban '" + gameId + "': not a platform account id", ErrorCodes.InvalidArgs);
            if (expiresUtc != null && expiresUtc <= DateTime.UtcNow) throw new ActionFailure("expiresAt lies in the past", ErrorCodes.InvalidArgs);
            await RequireReady();
            if (await OnlineByGameId(gameId) != null) await TellReason(gameId, "You are banned: ", reason);
            // The note goes first, and a note that cannot be saved stops the ban: a timed ban without its end would last forever.
            BanNote before = _bans.Get(gameId);
            _bans.Set(gameId, string.IsNullOrEmpty(reason) ? null : reason, expiresUtc);
            try { await _main.Run(() => { _game.Ban(gameId); return true; }); }
            catch (Exception)
            {
                try { if (before == null) _bans.Remove(gameId); else _bans.Set(gameId, before.Reason, before.ExpiresAt); }
                catch (Exception e) { _log.Error("could not restore the ban note of " + gameId + ": " + e.Message); }
                throw;
            }
            _log.Info("banned " + gameId + (expiresUtc == null ? " permanently" : " until " + Iso(expiresUtc.Value)) + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")"));
        }

        public async Task<bool> Unban(string gameId)
        {
            if (!PlayerRegistry.IsGameId(gameId)) throw new ActionFailure("cannot unban '" + gameId + "': not a platform account id", ErrorCodes.InvalidArgs);
            await RequireReady();
            bool removed = (await _main.Run(() => _bans.Lift(gameId, null, () => _game.Unban(gameId)))).Value;
            _log.Info("unban " + gameId + (removed ? "" : ": was not banned"));
            return removed;
        }

        /// <summary>Lifts timed bans that have run out. Called every few seconds while the world is running.</summary>
        public async Task LiftExpiredBans()
        {
            List<string> due = _bans.Expired(DateTime.UtcNow);
            if (due.Count == 0 || await _main.Run(() => _game.NotReadyReason()) != null) return;
            foreach (string id in due)
            {
                // Checked again on the game thread: a new or longer ban set since Expired() must stay.
                bool? lifted = await _main.Run(() => _bans.Lift(id, n => n?.ExpiresAt != null && n.ExpiresAt <= DateTime.UtcNow, () => _game.Unban(id)));
                if (lifted != null) _log.Info("ban of " + id + " ran out");
            }
        }

        public async Task<JArray> ListBans()
        {
            await RequireReady();
            var arr = new JArray();
            foreach (string id in await _main.Run(() => _game.Bans()))
            {
                if (!PlayerRegistry.IsGameId(id)) continue;
                BanNote note = _bans.Get(id);
                if (note?.ExpiresAt != null && note.ExpiresAt <= DateTime.UtcNow) continue; // about to be lifted
                PlayerRecord r = _players.Get(id);
                arr.Add(new JObject
                {
                    ["player"] = PlayerRegistry.Identity(id, r?.Name, r?.Platform),
                    ["reason"] = note?.Reason,
                    ["expiresAt"] = note?.ExpiresAt == null ? null : Iso(note.ExpiresAt.Value),
                });
            }
            return arr;
        }

        static string Iso(DateTime utc) { return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture); }

        /// <summary>Null means permanent, so an expiresAt that is not a date (text, object, array) fails instead of turning into a permanent ban.</summary>
        static DateTime? Expiry(Args a)
        {
            JToken t = a.Raw["expiresAt"];
            if (t != null && t.Type != JTokenType.Null && t.Type != JTokenType.Undefined && t.Type != JTokenType.String && t.Type != JTokenType.Date)
                throw new ArgsException("expiresAt must be an ISO 8601 date string or null, not " + t.Type.ToString().ToLowerInvariant());
            return Expiry(a.Str("expiresAt"));
        }

        static DateTime? Expiry(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime d)) return d;
            throw new ArgsException("expiresAt '" + s + "' is not a date");
        }
    }
}
