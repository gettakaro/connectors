using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Eleon;
using Eleon.Modding;
using MsgChannel = Eleon.MsgChannel;
using SenderType = Eleon.SenderType;
using Newtonsoft.Json.Linq;
using TakaroEmpyrion.Core;
using TakaroEmpyrion.Map;
using TakaroEmpyrion.Protocol;

namespace TakaroEmpyrion.Game
{
    /// <summary>The v2 (IModApi) surface the connector needs, wrapped so tests can fake it.</summary>
    public interface IGameV2
    {
        void SendChatMessage(MessageData msg);
        Dictionary<string, int> GetBlockAndItemMapping();
        IEnumerable<string> ContentDirs();
        string SaveGameDir();
        /// <summary>IApplication.GetPlayerDataFor: Steam id and name without a v1 round trip. Game thread only.</summary>
        PlayerData? GetPlayerDataFor(int entityId);
    }

    /// <summary>A structured failure answered as {success:false} / error frame, never a fake success.</summary>
    public sealed class ActionFailure : Exception
    {
        public readonly string Code;
        public ActionFailure(string message, string code = ErrorCodes.GameError) : base(message) { Code = code; }
    }

    /// <summary>Implements each Takaro action against the Empyrion server. No WebSocket types here.</summary>
    public sealed class Actions
    {
        readonly GameBridge _game;
        readonly IGameV2 _v2;
        readonly PlayerRegistry _players;
        readonly Catalog _catalog;
        readonly TelnetConsole _telnet;
        readonly Config _cfg;
        readonly ILog _log;
        readonly BanReasons _banReasons;
        readonly Action<string> _onShutdown;
        readonly MapService _map;
        readonly object _catalogLock = new object();
        Task _catalogTask;

        public Actions(GameBridge game, IGameV2 v2, PlayerRegistry players, Catalog catalog, TelnetConsole telnet, Config cfg,
            ILog log, BanReasons banReasons, Action<string> onShutdown, MapService map = null)
        {
            _game = game; _v2 = v2; _players = players; _catalog = catalog; _telnet = telnet; _cfg = cfg; _log = log;
            _banReasons = banReasons; _onShutdown = onShutdown; _map = map;
        }

        /// <summary>Set once at start-up; serves getGameIcon.</summary>
        public GameProfile Profile;

        public static readonly string[] Supported =
        {
            "testReachability", "getPlayers", "getPlayer", "getPlayerLocation", "getPlayerInventory", "getPlayerProgression", "giveItem", "listItems",
            "listEntities", "listLocations", "executeConsoleCommand", "sendMessage", "teleportPlayer", "kickPlayer", "banPlayer",
            "unbanPlayer", "listBans", "shutdown", "getMapTile", "getGameIcon",
        };

        /// <summary>
        /// What a v1 identify declares: everything handled except listLocations, which has no honest answer
        /// (always empty), so Takaro reports it unsupported instead of an empty list.
        /// </summary>
        public static IEnumerable<string> Declared { get { return Supported.Where(a => a != "listLocations"); } }

        /// <summary>The v1 error code and the message for a failed request.</summary>
        public static void Classify(Exception e, out string code, out string message)
        {
            Exception inner = e is AggregateException ae && ae.InnerException != null ? ae.InnerException : e;
            message = inner.Message;
            if (inner is UnknownActionException) code = ErrorCodes.Unsupported;
            else if (inner is ArgsException) code = ErrorCodes.InvalidArgs;
            else if (inner is MapNotFoundException) code = ErrorCodes.NotFound;
            else if (inner is ActionFailure af) code = af.Code;
            else if (inner is GameRequestException) code = ErrorCodes.GameError;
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
                case "getPlayerProgression": return GetPlayerProgression(a.RequirePlayerGameId());
                case "giveItem": return await GiveItem(a);
                case "listItems": await EnsureCatalogFresh(); return _catalog.ItemsJson();
                case "listEntities": await EnsureCatalogFresh(); return _catalog.EntitiesJson();
                case "listLocations": return new JArray();
                case "executeConsoleCommand": return await ExecuteConsoleCommand(a.Str("command"));
                case "sendMessage": return await SendMessage(a);
                case "teleportPlayer": return await Teleport(a);
                case "kickPlayer": return await Kick(a);
                case "banPlayer": return await Ban(a);
                case "unbanPlayer": return await Unban(a.RequirePlayerGameId());
                case "listBans": return await ListBans();
                case "shutdown": return await Shutdown();
                case "getMapTile": return await Task.Run(() => GetMapTile(a));
                case "getGameIcon": return Profile?.IconAnswer() ?? throw new UnknownActionException(action);
                default: throw new UnknownActionException(action);
            }
        }

        // ---------------------------------------------------------------- map

        /// <summary>Protocol v1 getMapTile {dimension, zoom, x, y} -> {mimeType, data}; rendered off the game thread.</summary>
        JToken GetMapTile(Args a)
        {
            if (_map == null) throw new UnknownActionException("getMapTile");
            string dim = a.Str("dimension");
            double? zoom = a.Num("zoom"), x = a.Num("x"), y = a.Num("y");
            if (string.IsNullOrEmpty(dim) || zoom == null || x == null || y == null)
                throw new ArgsException("getMapTile takes { dimension, zoom, x, y }");
            byte[] png;
            try { png = _map.Tile(dim, (int)zoom.Value, (int)x.Value, (int)y.Value); }
            catch (ArgumentOutOfRangeException e) { throw new ArgsException(e.Message.Split('\n')[0]); }
            if (png == null) throw new MapNotFoundException("tile " + zoom + "/" + x + "/" + y + " lies outside planet " + dim);
            return new JObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) };
        }

        /// <summary>The playfield behind a Dimension id (ids replace spaces and other characters Takaro refuses).</summary>
        string PlayfieldOf(string dimension, PlayerRecord current)
        {
            if (current != null && Planet.DimensionId(current.Playfield) == dimension) return current.Playfield;
            Planet p = _map?.Find(dimension);
            if (p != null) return p.Name;
            PlayerRecord other = _players.All().FirstOrDefault(r => r.Playfield != null && Planet.DimensionId(r.Playfield) == dimension);
            return other?.Playfield ?? dimension;
        }

        // ---------------------------------------------------------------- server

        async Task<JToken> TestReachability()
        {
            if (!_game.Attached)
                return new JObject { ["connectable"] = false, ["reason"] = "the Empyrion mod API has not started yet" };
            try
            {
                await _game.Request(CmdId.Request_Dedi_Stats, null);
                return new JObject { ["connectable"] = true, ["reason"] = null };
            }
            catch (Exception e)
            {
                return new JObject { ["connectable"] = false, ["reason"] = "dedicated server did not answer: " + e.Message };
            }
        }

        async Task<JToken> Shutdown()
        {
            if (!_cfg.EnableDestructiveCommands)
                throw new ActionFailure("shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in TakaroConfig.txt to allow it");
            _onShutdown("saveandexit 0");
            return JValue.CreateNull();
        }

        /// <summary>
        /// saveandexit is refused while the dedi is starting a playfield server ("Cannot exit now ... retry in 30
        /// seconds"), which happens right after a player joins. The reply to Takaro has already gone out, so the
        /// connector keeps retrying until the game accepts or the attempts run out, and logs every refusal.
        /// </summary>
        public static async Task<string> RunUntilAccepted(Func<Task<string>> run, Func<TimeSpan, Task> delay, ILog log,
            int maxAttempts = 12, int retrySeconds = 15)
        {
            string reply = null;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                reply = await run() ?? "";
                if (!IsRetryRefusal(reply)) return reply;
                log.Warn("shutdown refused by the game (attempt " + attempt + "/" + maxAttempts + "): " + LogText.Clip(reply, 200));
                if (attempt < maxAttempts) await delay(TimeSpan.FromSeconds(retrySeconds));
            }
            log.Error("shutdown gave up after " + maxAttempts + " refusals");
            return reply;
        }

        public static bool IsRetryRefusal(string reply)
        {
            return reply != null && (reply.IndexOf("Cannot exit now", StringComparison.OrdinalIgnoreCase) >= 0
                                     || reply.IndexOf("retry in", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // ---------------------------------------------------------------- players

        public async Task<PlayerRecord> RefreshPlayer(int entityId)
        {
            var info = (PlayerInfo)await _game.Request(CmdId.Request_Player_Info, new Id(entityId));
            PlayerRecord r = _players.Upsert(info.steamId, info.entityId, info.playerName);
            if (r == null) throw new ActionFailure("player " + entityId + " has no SteamID");
            r.Ping = info.ping;
            r.Experience = info.exp;
            r.HasExperience = true;
            _players.SetPosition(r, info.playfield, info.pos.x, info.pos.y, info.pos.z);
            return r;
        }

        public async Task<List<PlayerRecord>> OnlinePlayers()
        {
            var ids = (IdList)await _game.Request(CmdId.Request_Player_List, null);
            var list = new List<PlayerRecord>();
            var seen = new HashSet<string>();
            foreach (int id in ids?.list ?? new List<int>())
            {
                try
                {
                    PlayerRecord r = await RefreshPlayer(id);
                    if (!r.Online) _players.SetOnline(r, true);
                    seen.Add(r.SteamId);
                    list.Add(r);
                }
                catch (Exception e) { _log.Warn("player " + id + " skipped: " + e.Message); }
            }
            if (list.Count > 0) await FillIps(list);
            foreach (PlayerRecord stale in _players.Online().Where(p => !seen.Contains(p.SteamId)))
                _players.SetOnline(stale, false);
            _players.SaveSoon();
            return list;
        }

        /// <summary>Reads positions from the game for one v1 snapshot.</summary>
        public async Task<JArray> CurrentPositions()
        {
            var ids = (IdList)await _game.Request(CmdId.Request_Player_List, null);
            var online = ids?.list ?? new List<int>();
            var positions = new JArray();
            var seen = new HashSet<string>();
            foreach (int id in online)
            {
                PlayerRecord r = await RefreshPlayer(id);
                if (!seen.Add(r.SteamId)) continue;
                JObject position = PlayerRegistry.PositionOf(r);
                if (position == null) throw new ActionFailure("player " + id + " has no current position");
                positions.Add(new JObject { ["gameId"] = r.SteamId, ["position"] = position });
            }
            return positions;
        }

        /// <summary>Test seam: replaces the telnet "plys" read when set.</summary>
        public Func<string> PlysReader;

        bool CanReadPlys { get { return PlysReader != null || (_telnet != null && _telnet.Configured); } }

        string ReadPlys()
        {
            return PlysReader != null ? PlysReader() : _telnet.Run("plys", TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(3));
        }

        /// <summary>The mod API has no client IP; the console's plys lists "C-Id: E-Id, Name, Playfield, ip|port".</summary>
        async Task FillIps(List<PlayerRecord> players)
        {
            if (!CanReadPlys) return;
            try
            {
                string plys = await Task.Run(() => ReadPlys());
                Dictionary<int, string> ips = ParsePlysIps(plys);
                foreach (PlayerRecord r in players) if (ips.TryGetValue(r.EntityId, out string ip)) r.Ip = ip;
            }
            catch (Exception e) { _log.Debug("plys for ip failed: " + e.Message); }
        }

        /// <summary>
        /// Fresh identity for a player-connected event: drops the IP remembered from an earlier session, reads the
        /// current one from plys (the console can list a joining player a moment late, so it retries), and re-reads
        /// the ping when the game still reported 0 at login.
        /// </summary>
        public async Task<PlayerRecord> RefreshConnectingPlayer(int entityId, int attempts = 3, int gapMs = 1000)
        {
            PlayerRecord r = await RefreshPlayerPatiently(entityId);
            r.Ip = null;
            for (int i = 0; i < attempts && r.Ip == null && CanReadPlys; i++)
            {
                if (i > 0) await Task.Delay(gapMs);
                await FillIps(new List<PlayerRecord> { r });
            }
            if (r.Ping <= 0)
            {
                try { r = await RefreshPlayer(entityId); } catch (Exception) { }
            }
            return r;
        }

        /// <summary>Total time RefreshPlayerPatiently keeps asking, and the first wait between attempts (doubles, max 8x).</summary>
        public TimeSpan PlayerInfoBudget = TimeSpan.FromSeconds(60);
        public TimeSpan PlayerInfoRetryBase = TimeSpan.FromSeconds(1);
        /// <summary>Test seam for the waits between attempts.</summary>
        public Func<TimeSpan, Task> Delay = Task.Delay;

        /// <summary>
        /// RefreshPlayer for a player who is still joining. While the dedi starts a playfield server for the join,
        /// Request_Player_Info can go unanswered for tens of seconds (live 2026-11-13: 10 s timeout, answered 20 s
        /// later). Retries with backoff 1, 2, 4, 8, 8 ... s and starts no attempt that would begin after PlayerInfoBudget;
        /// with the 10 s request timeout the last failure comes at most about 70 s after the join. Then it rethrows.
        /// Runs on a connector thread; each attempt is one queued v1 request.
        /// </summary>
        public async Task<PlayerRecord> RefreshPlayerPatiently(int entityId)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan wait = PlayerInfoRetryBase;
            TimeSpan maxWait = TimeSpan.FromTicks(PlayerInfoRetryBase.Ticks * 8);
            for (int attempt = 1; ; attempt++)
            {
                try { return await RefreshPlayer(entityId); }
                catch (Exception e) when (e is GameRequestException || e is ActionFailure)
                {
                    if (sw.Elapsed + wait >= PlayerInfoBudget)
                    {
                        _log.Warn("player info for entity " + entityId + " failed " + attempt + " times in " + sw.Elapsed.TotalSeconds.ToString("0") + "s: " + e.Message);
                        throw;
                    }
                    _log.Info("player info for entity " + entityId + " not ready (attempt " + attempt + "): " + e.Message + "; retrying in " + wait.TotalSeconds.ToString("0.#") + "s");
                    await Delay(wait);
                    wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, maxWait.Ticks));
                }
            }
        }

        /// <summary>
        /// What the connector knows about an entity without Request_Player_Info: IApplication.GetPlayerDataFor (one
        /// lookup on the game thread), else the registry (players.json). Null when neither has a player id.
        /// </summary>
        public async Task<PlayerRecord> KnownPlayer(int entityId)
        {
            try
            {
                Task<PlayerData?> lookup = _game.OnGameThread(() => _v2.GetPlayerDataFor(entityId));
                if (await Task.WhenAny(lookup, Task.Delay(TimeSpan.FromSeconds(5))) == lookup)
                {
                    PlayerData? pd = lookup.Result;
                    if (pd.HasValue && !string.IsNullOrEmpty(pd.Value.SteamId))
                    {
                        PlayerRecord r = _players.Upsert(pd.Value.SteamId, entityId, pd.Value.PlayerName);
                        if (!string.IsNullOrEmpty(pd.Value.PlayfieldName)) r.Playfield = pd.Value.PlayfieldName;
                        _log.Info("player " + entityId + " identified by IApplication.GetPlayerDataFor");
                        return r;
                    }
                }
            }
            catch (Exception e) { _log.Debug("GetPlayerDataFor " + entityId + " failed: " + e.Message); }
            PlayerRecord known = _players.ByEntity(entityId);
            if (known != null) _log.Info("player " + entityId + " identified from players.json");
            return known;
        }

        public static Dictionary<int, string> ParsePlysIps(string plys)
        {
            var map = new Dictionary<int, string>();
            foreach (Match m in Regex.Matches(plys ?? "", @"^\s*\d+:\s*(\d+),.*,\s*([0-9a-fA-F:.]+)\|\d+\s*$", RegexOptions.Multiline))
                map[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = m.Groups[2].Value;
            return map;
        }

        /// <summary>
        /// Answers from the last reading and never touches the game thread: Takaro asks on every player sync, right
        /// after getPlayers and getPlayerLocation have refreshed the player. null for a player the server never saw.
        /// </summary>
        JToken GetPlayerProgression(string gameId)
        {
            PlayerRecord r = _players.Resolve(gameId);
            return r == null ? JValue.CreateNull() : (JToken)Progression.Tracks(r);
        }

        async Task<JToken> GetPlayers()
        {
            var arr = new JArray();
            foreach (PlayerRecord r in await OnlinePlayers()) arr.Add(PlayerRegistry.ToTakaro(r));
            return arr;
        }

        async Task<PlayerRecord> OnlineByGameId(string gameId)
        {
            PlayerRecord r = _players.Resolve(gameId);
            if (r != null && r.Online && r.EntityId > 0)
            {
                try { return await RefreshPlayer(r.EntityId); }
                catch (GameRequestException) { /* went offline; fall through to a fresh list */ }
            }
            foreach (PlayerRecord p in await OnlinePlayers())
                if (p.SteamId == gameId || (r != null && p.SteamId == r.SteamId)) return p;
            return null;
        }

        async Task<JToken> GetPlayer(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId) ?? _players.Resolve(gameId);
            if (r == null) return JValue.CreateNull();
            return PlayerRegistry.ToTakaro(r);
        }

        async Task<JToken> GetPlayerLocation(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId);
            if (r == null) return JValue.CreateNull();
            return PlayerRegistry.PositionOf(r);
        }

        async Task<JToken> GetPlayerInventory(string gameId)
        {
            PlayerRecord r = await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online");
            await EnsureCatalogFresh();
            var inv = (Inventory)await _game.Request(CmdId.Request_Player_GetInventory, new Id(r.EntityId));
            var arr = new JArray();
            foreach (ItemStack s in (inv.toolbelt ?? new ItemStack[0]).Concat(inv.bag ?? new ItemStack[0]))
            {
                if (s.id <= 0 || s.count <= 0) continue;
                string code = _catalog.CodeOf(s.id);
                arr.Add(new JObject { ["code"] = code, ["name"] = _catalog.DisplayName(code), ["amount"] = s.count });
            }
            return arr;
        }

        // ---------------------------------------------------------------- items

        public Task EnsureCatalog()
        {
            lock (_catalogLock)
            {
                if (_catalogTask == null || _catalogTask.IsFaulted)
                    _catalogTask = LoadCatalog();
                return _catalogTask;
            }
        }

        bool _catalogFromEcf;

        public Task EnsureCatalogFresh()
        {
            Task t = EnsureCatalog();
            if (!_catalogFromEcf || !t.IsCompleted) return t;
            return t.ContinueWith(async _ => await TryRuntimeMapping()).Unwrap();
        }

        async Task LoadCatalog()
        {
            List<string> dirs = _v2.ContentDirs().ToList();
            Dictionary<string, int> mapping = await _game.OnGameThread(() => _v2.GetBlockAndItemMapping());
            if (mapping != null && mapping.Count > 0)
            {
                _catalog.LoadMapping(mapping);
                _catalogFromEcf = false;
            }
            else
            {
                int n = _catalog.LoadMappingFromEcf(dirs);
                if (n == 0) throw new ActionFailure("no item mapping: the game returned none and no ItemsConfig/BlocksConfig was found");
                _catalogFromEcf = true;
                _log.Info("game item mapping not ready yet; using " + n + " ids from ItemsConfig/BlocksConfig");
            }
            _catalog.LoadFiles(dirs);
            _log.Info("catalogue loaded: " + _catalog.Count + " items/blocks, " + _catalog.EntityCount + " creatures" +
                      (_catalogFromEcf ? " (config-derived ids)" : ""));
        }

        /// <summary>Swaps in the game's own mapping once it exists and reports any id the fallback got wrong.</summary>
        async Task TryRuntimeMapping()
        {
            Dictionary<string, int> mapping = await _game.OnGameThread(() => _v2.GetBlockAndItemMapping());
            if (mapping == null || mapping.Count == 0) return;
            List<string> bad = _catalog.Mismatches(mapping);
            if (bad.Count > 0) _log.Warn("config-derived item ids differed for " + bad.Count + " entries, e.g. " + string.Join(", ", bad.Take(5)));
            else _log.Info("game item mapping available (" + mapping.Count + "); config-derived ids all matched");
            _catalog.LoadMapping(mapping);
            _catalogFromEcf = false;
        }

        /// <summary>The client stores each stack count twice, once as ((count + 1471) * 53) ^ key in an int, and bans the player
        /// for a year (ClientCheat 'Item-Count') when the copies disagree, which happens once that product overflows at 40517089.
        /// A grant merges into an existing stack, so the cap leaves a wide margin.</summary>
        public const int MaxGiveAmount = 1000000;

        async Task<JToken> GiveItem(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            string item = a.Str("item") ?? a.Str("code") ?? a.Str("name");
            if (string.IsNullOrEmpty(item)) throw new ArgsException("missing item");
            int amount = (int)Math.Round(a.Num("amount") ?? 1);
            if (amount < 1) throw new ActionFailure("amount must be at least 1");
            if (amount > MaxGiveAmount) throw new ActionFailure("amount " + amount + " is above " + MaxGiveAmount + ": the Empyrion client bans a player whose stack goes past 40517088");
            await EnsureCatalogFresh();
            if (!_catalog.TryId(item, out int id, out string code)) throw new ActionFailure("unknown item '" + item + "'");
            PlayerRecord r = await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online");
            await _game.Request(CmdId.Request_Player_AddItem, new IdItemStack(r.EntityId, new ItemStack(id, amount)));
            _log.Info("gave " + amount + "x " + code + " to " + r.SteamId);
            return JValue.CreateNull();
        }

        // ---------------------------------------------------------------- chat + console

        async Task<JToken> SendMessage(Args a)
        {
            string text = a.Str("message");
            if (string.IsNullOrEmpty(text)) throw new ArgsException("missing message");
            JObject opts = a.Obj("opts");
            string recipient = null, sender = null;
            if (opts != null)
            {
                var o = Args.Parse(opts);
                recipient = o.PlayerGameId() ?? (opts["recipient"] is JObject rc ? Args.Parse(rc).Str("gameId") : null);
                sender = o.Str("senderNameOverride");
            }
            if (string.IsNullOrEmpty(sender)) sender = string.IsNullOrEmpty(_cfg.ChatSenderName) ? _cfg.ServerName : _cfg.ChatSenderName;
            var msg = new MessageData
            {
                SenderType = SenderType.ServerPrio,
                Channel = MsgChannel.Global,
                SenderNameOverride = sender,
                Text = text,
            };
            if (!string.IsNullOrEmpty(recipient))
            {
                PlayerRecord r = await OnlineByGameId(recipient) ?? throw new ActionFailure("recipient " + recipient + " is not online");
                msg.Channel = MsgChannel.SinglePlayer;
                msg.RecipientEntityId = r.EntityId;
            }
            ServerEcho.Remember(text);
            await _game.OnGameThread(() => { _v2.SendChatMessage(msg); return true; });
            return JValue.CreateNull();
        }

        async Task<JToken> ExecuteConsoleCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return new JObject { ["success"] = false, ["rawResult"] = "", ["errorMessage"] = "missing command" };
            string verb = command.Trim().Split(' ')[0];
            if (!_cfg.ConsoleAllowlist.Contains(verb))
                return new JObject
                {
                    ["success"] = false, ["rawResult"] = "",
                    ["errorMessage"] = "command_not_allowed: '" + verb + "' is not in CONSOLE_ALLOWLIST",
                };
            try
            {
                string output = await RunConsole(command);
                bool unknown = output.IndexOf("Unknown command", StringComparison.OrdinalIgnoreCase) >= 0;
                return new JObject { ["success"] = !unknown, ["rawResult"] = output, ["errorMessage"] = unknown ? output : null };
            }
            catch (Exception e)
            {
                return new JObject { ["success"] = false, ["rawResult"] = "", ["errorMessage"] = e.Message };
            }
        }

        /// <summary>Telnet when the dedi has it enabled (real output), else the mod API (no output).</summary>
        public async Task<string> RunConsole(string command)
        {
            if (_telnet != null && _telnet.Configured)
            {
                try { return await Task.Run(() => _telnet.Run(command, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(5))); }
                catch (Exception e) { _log.Warn("telnet console failed, using the mod API: " + e.Message); }
            }
            await _game.Request(CmdId.Request_ConsoleCommand, new PString(command));
            return "";
        }

        // ---------------------------------------------------------------- movement

        async Task<JToken> Teleport(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            double? x = a.Num("x"), y = a.Num("y"), z = a.Num("z");
            if (x == null || y == null || z == null) throw new ArgsException("teleportPlayer needs numeric x, y and z");
            string dim = a.Str("dimension");
            PlayerRecord r = await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online");
            var pos = new PVector3((float)x.Value, (float)y.Value, (float)z.Value);
            if (!string.IsNullOrEmpty(dim)) dim = PlayfieldOf(dim, r);
            if (!string.IsNullOrEmpty(dim) && !string.Equals(dim, r.Playfield, StringComparison.OrdinalIgnoreCase))
                await _game.Request(CmdId.Request_Player_ChangePlayerfield, new IdPlayfieldPositionRotation(r.EntityId, dim, pos, new PVector3(0, 0, 0)));
            else
                await _game.Request(CmdId.Request_Entity_Teleport, new IdPositionRotation(r.EntityId, pos, new PVector3(0, 0, 0)));
            return JValue.CreateNull();
        }

        // ---------------------------------------------------------------- moderation

        async Task<JToken> Kick(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            PlayerRecord r = await OnlineByGameId(gameId) ?? throw new ActionFailure("player " + gameId + " is not online");
            string reason = Sanitize(a.Str("reason") ?? "Kicked");
            string outp = await RunConsole("kick " + r.SteamId + " '" + reason + "'");
            CheckConsoleFailure(outp, "kick");
            return JValue.CreateNull();
        }

        async Task<JToken> Ban(Args a)
        {
            string gameId = a.RequirePlayerGameId();
            DateTime? expires = ReadBanExpiry(a.Raw["expiresAt"]);
            PlayerRecord r = _players.Resolve(gameId);
            string steam = r != null ? r.SteamId : gameId;
            if (!PlayerRegistry.IsPlayerId(steam)) throw new ActionFailure("cannot ban '" + gameId + "': no player id known");
            DateTime now = DateTime.UtcNow;
            if (expires != null && expires.Value <= now)
            {
                // To Takaro a ban whose expiry has passed is valid but no longer in force: nothing to apply.
                _log.Info("ban: " + steam + " already ended at " + expires.Value.ToString("o", CultureInfo.InvariantCulture) + "; nothing applied");
                return JValue.CreateNull();
            }
            string reason = a.Str("reason");
            string duration = BanDuration(expires, now);
            // The game's own ban drops the player's role (Elevated list); it is put back right after the ban.
            string adminConfig = AdminConfigPath();
            int role = ReadRole(adminConfig, steam);
            // Reason and the permanent marker are saved before the game ban, so a failed save bans nobody.
            BanReasons.Entry before = _banReasons.Set(steam, reason, expires);
            try
            {
                string outp = await RunConsole("ban " + steam + " " + duration);
                CheckConsoleFailure(outp, "ban");
            }
            catch (Exception)
            {
                try { _banReasons.Restore(steam, before); } catch (Exception e) { _log.Warn("ban: could not undo the saved ban entry: " + e.Message); }
                throw;
            }
            if (role > 0) await RestoreRole(adminConfig, steam, role);
            if (r != null && r.Online)
            {
                try { await RunConsole("kick " + steam + " '" + Sanitize(reason ?? "Banned") + "'"); } catch (Exception) { }
            }
            return JValue.CreateNull();
        }

        /// <summary>Saves/adminconfig.yaml, next to the save game's Games folder; null when the save game is unknown.</summary>
        string AdminConfigPath()
        {
            string save = _v2.SaveGameDir();
            if (string.IsNullOrEmpty(save)) return null;
            DirectoryInfo games = Directory.GetParent(save.TrimEnd('/', '\\'));
            return games?.Parent == null ? null : Path.Combine(games.Parent.FullName, "adminconfig.yaml");
        }

        /// <summary>The player's Permission in the Elevated list (3 GameMaster, 6 Moderator, 9 Admin), 0 for none.</summary>
        int ReadRole(string adminConfig, string steam)
        {
            if (adminConfig == null || !File.Exists(adminConfig)) return 0;
            try { return ParseRole(File.ReadAllText(adminConfig), steam); }
            catch (IOException e) { throw new ActionFailure("cannot read " + adminConfig + " to keep the player's role: " + e.Message); }
        }

        public static int ParseRole(string yaml, string steam)
        {
            bool elevated = false;
            string id = null, perm = null;
            int found = 0;
            Action close = () =>
            {
                if (id == steam && int.TryParse(perm, out int p)) found = p;
                id = null; perm = null;
            };
            foreach (string raw in yaml.Replace("\r", "").Split('\n'))
            {
                string line = Regex.Replace(raw, @"\s+#.*$", "");
                if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#")) continue;
                if (!char.IsWhiteSpace(line[0]) && !line.StartsWith("-"))
                {
                    if (elevated) close();
                    elevated = line.StartsWith("Elevated:");
                    continue;
                }
                if (!elevated) continue;
                Match m = Regex.Match(line, @"^\s*(-\s*)?(\w+)\s*:\s*['""]?([^'""]*?)['""]?\s*$");
                if (!m.Success) continue;
                if (m.Groups[1].Length > 0) close();
                if (m.Groups[2].Value == "Id") id = m.Groups[3].Value;
                else if (m.Groups[2].Value == "Permission") perm = m.Groups[3].Value;
            }
            if (elevated) close();
            return found;
        }

        static string RoleName(int permission) { return permission >= 9 ? "admin" : permission >= 6 ? "moderator" : "gm"; }

        async Task RestoreRole(string adminConfig, string steam, int role)
        {
            string outp = await RunConsole("setrole " + steam + " " + RoleName(role));
            for (int i = 0; i < 20; i++)
            {
                if (ReadRole(adminConfig, steam) == role) { _log.Info("ban: kept " + steam + "'s role " + RoleName(role)); return; }
                await Task.Delay(250);
            }
            throw new ActionFailure("banned " + steam + ", but the game removed the player's " + RoleName(role) +
                                    " role and 'setrole' did not put it back" + (string.IsNullOrEmpty(outp) ? "" : ": " + outp.Trim()));
        }

        static readonly Regex Iso8601Shape = new Regex(
            @"^\d{4}-\d{2}-\d{2}([Tt ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?([Zz]|[+-]\d{2}(:?\d{2})?)?)?$");

        /// <summary>
        /// banPlayer's expiresAt: null when absent or null (permanent), else the moment the ban ends in UTC.
        /// Anything else (not ISO 8601, a number, empty) is invalid args, never a permanent ban.
        /// </summary>
        public static DateTime? ReadBanExpiry(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return null;
            if (token.Type == JTokenType.Date)
            {
                object v = ((JValue)token).Value;
                if (v is DateTimeOffset dto) return dto.UtcDateTime;
                var t = (DateTime)v;
                return t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime();
            }
            if (token.Type == JTokenType.String)
            {
                string s = ((string)token).Trim();
                if (Iso8601Shape.IsMatch(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out DateTimeOffset d))
                    return d.UtcDateTime;
            }
            throw new ArgsException("expiresAt is not an ISO 8601 date");
        }

        /// <summary>The console takes hours/days ('2h', '14d'); no expiry is the longest the game accepts.</summary>
        public static string BanDuration(DateTime? expiresUtc, DateTime nowUtc)
        {
            if (expiresUtc == null) return "3650d";
            // The console only takes whole hours/days: round to the nearest hour (error <= 30 min); listBans reports
            // the game's real end time, so the stored expiry stays truthful.
            double hours = Math.Round((expiresUtc.Value - nowUtc).TotalHours, MidpointRounding.AwayFromZero);
            if (hours < 1) hours = 1;
            if (hours % 24 == 0) return ((int)(hours / 24)).ToString(CultureInfo.InvariantCulture) + "d";
            return ((int)hours).ToString(CultureInfo.InvariantCulture) + "h";
        }

        async Task<JToken> Unban(string gameId)
        {
            PlayerRecord r = _players.Resolve(gameId);
            string steam = r != null ? r.SteamId : gameId;
            _banReasons.RequireLoaded();
            string outp = await RunConsole("unban " + steam);
            CheckConsoleFailure(outp, "unban");
            _banReasons.Remove(steam);
            return JValue.CreateNull();
        }

        async Task<JToken> ListBans()
        {
            _banReasons.RequireLoaded();
            var data = (BannedPlayerData)await _game.Request(CmdId.Request_GetBannedPlayers, null);
            var arr = new JArray();
            foreach (BannedPlayerData.BanEntry e in data?.BannedPlayers ?? new List<BannedPlayerData.BanEntry>())
            {
                string steam = e.steam64Id.ToString(CultureInfo.InvariantCulture);
                PlayerRecord r = _players.BySteam(steam);
                DateTime until = DateTime.FromBinary(e.dateTime).ToUniversalTime();
                BanReasons.Entry known = _banReasons.Get(steam);
                bool permanent = known != null && known.ExpiresUtc == null;
                arr.Add(new JObject
                {
                    ["player"] = PlayerRegistry.Identity(steam, r?.Name),
                    ["reason"] = known?.Reason,
                    ["expiresAt"] = permanent ? null : until.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                });
            }
            return arr;
        }

        static void CheckConsoleFailure(string output, string what)
        {
            if (string.IsNullOrEmpty(output)) return;
            if (Regex.IsMatch(output, "not found|unknown|invalid|error|usage", RegexOptions.IgnoreCase))
                throw new ActionFailure(what + " failed: " + output.Trim());
        }

        static string Sanitize(string s) { return Regex.Replace(s ?? "", "['\"\\r\\n]", " ").Trim(); }
    }

    public sealed class UnknownActionException : Exception
    {
        public UnknownActionException(string action) : base("unknown action '" + action + "'") { }
    }

    /// <summary>Texts the connector itself sent to chat, so the chat listener never re-ingests them.</summary>
    public static class ServerEcho
    {
        static readonly object Lock = new object();
        static readonly LinkedList<KeyValuePair<string, DateTime>> Recent = new LinkedList<KeyValuePair<string, DateTime>>();

        public static void Remember(string text)
        {
            lock (Lock)
            {
                Recent.AddLast(new KeyValuePair<string, DateTime>(text, DateTime.UtcNow));
                while (Recent.Count > 50) Recent.RemoveFirst();
            }
        }

        public static bool IsOurs(string text)
        {
            lock (Lock)
            {
                DateTime cutoff = DateTime.UtcNow.AddSeconds(-30);
                return Recent.Any(kv => kv.Value > cutoff && kv.Key == text);
            }
        }
    }

    /// <summary>
    /// The game's ban store keeps only SteamID + end time; reasons and "permanent" are kept here, in bans.json.
    /// An unreadable file is copied aside and never overwritten: ban, unban and listBans answer an error until it
    /// reads again (fixed or removed). A failed save is an error, never a silent success.
    /// </summary>
    public sealed class BanReasons
    {
        public sealed class Entry { public string Reason; public DateTime? ExpiresUtc; }

        readonly string _path;
        Dictionary<string, Entry> _map = new Dictionary<string, Entry>();
        string _loadError;
        readonly object _lock = new object();

        public BanReasons(string path)
        {
            _path = path;
            lock (_lock) Load();
        }

        /// <summary>Why bans.json could not be read, or null when it is in use.</summary>
        public string LoadError { get { lock (_lock) return _loadError; } }

        void Load()
        {
            _loadError = null;
            if (_path == null || !File.Exists(_path)) { _map = new Dictionary<string, Entry>(); return; }
            byte[] raw;
            try { raw = File.ReadAllBytes(_path); }
            catch (Exception e) { _loadError = "cannot read " + _path + ": " + e.Message; return; }
            try
            {
                var map = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, Entry>>(System.Text.Encoding.UTF8.GetString(raw));
                if (map == null) throw new InvalidDataException("no ban entries object");
                _map = map;
            }
            catch (Exception e)
            {
                string aside = CopyAside(raw);
                _loadError = _path + " is unreadable (" + e.Message + "); kept a copy at " + aside +
                             ". Fix or remove the file; bans are refused until then";
            }
        }

        string CopyAside(byte[] raw)
        {
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(raw)).Replace("-", "").Substring(0, 12).ToLowerInvariant();
            string aside = Path.Combine(Path.GetDirectoryName(_path) ?? ".", "bans.unreadable-" + hash + ".json");
            try { if (!File.Exists(aside)) File.WriteAllBytes(aside, raw); }
            catch (Exception e) { return "(copy failed: " + e.Message + ")"; }
            return aside;
        }

        /// <summary>Throws while bans.json is unreadable; retries the read first, so a fixed file works without a restart.</summary>
        public void RequireLoaded()
        {
            lock (_lock)
            {
                if (_loadError == null) return;
                Load();
                if (_loadError != null) throw new ActionFailure(_loadError);
            }
        }

        /// <summary>Saves the entry; returns the one it replaced. Throws (and keeps the old entry) when it cannot be saved.</summary>
        public Entry Set(string steam, string reason, DateTime? expires)
        {
            lock (_lock)
            {
                RequireLoaded();
                _map.TryGetValue(steam, out Entry before);
                _map[steam] = new Entry { Reason = reason, ExpiresUtc = expires };
                try { Save(); }
                catch (Exception) { Put(steam, before); throw; }
                return before;
            }
        }

        /// <summary>Puts back an earlier entry (null = none) after the game refused the ban.</summary>
        public void Restore(string steam, Entry before)
        {
            lock (_lock) { Put(steam, before); Save(); }
        }

        public void Remove(string steam)
        {
            lock (_lock)
            {
                RequireLoaded();
                if (!_map.TryGetValue(steam, out Entry before)) return;
                _map.Remove(steam);
                try { Save(); }
                catch (Exception) { _map[steam] = before; throw; }
            }
        }

        public Entry Get(string steam) { lock (_lock) return _map.TryGetValue(steam, out Entry e) ? e : null; }

        void Put(string steam, Entry e) { if (e == null) _map.Remove(steam); else _map[steam] = e; }

        /// <summary>Writes a temp file and swaps it in, so a crash mid-write never leaves a truncated bans.json.</summary>
        void Save()
        {
            if (_path == null) return;
            string tmp = _path + ".tmp";
            try
            {
                File.WriteAllText(tmp, Newtonsoft.Json.JsonConvert.SerializeObject(_map, Newtonsoft.Json.Formatting.Indented));
                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else File.Move(tmp, _path);
            }
            catch (Exception e)
            {
                try { File.Delete(tmp); } catch (Exception) { }
                throw new ActionFailure("could not save " + _path + ": " + e.Message);
            }
        }
    }
}
