using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using SDG.Framework.Modules;
using SDG.Unturned;
using Steamworks;
using TakaroUnturned.Core;
using TakaroUnturned.Game;
using TakaroUnturned.Map;
using TakaroUnturned.Protocol;
using UnityEngine;
using Action = System.Action;

namespace TakaroUnturned
{
    /// <summary>
    /// Entry point found by Unturned's module loader (Modules/Takaro/Takaro.module). Runs only on a dedicated
    /// server, holds the Takaro WebSocket itself (no framework, no sidecar) and touches game state only from the
    /// game thread through FrameQueue.
    /// </summary>
    public sealed class TakaroNexus : IModuleNexus
    {
        public const string Version = "0.1.0"; // x-release-please-version

        FileLog _log;
        Config _cfg;
        TakaroClient _client;
        Actions _actions;
        Events _events;
        PlayerRegistry _players;
        MapService _map;
        FrameQueue _main;
        GameObject _host;
        bool _started, _clientStarted;

        // last zombie/animal each player hit, for entity-killed (the kill stat names no victim)
        readonly Dictionary<ulong, KeyValuePair<string, float>> _lastHit = new Dictionary<ulong, KeyValuePair<string, float>>();

        public void initialize()
        {
            if (!Dedicator.IsDedicatedServer) return;
            string moduleDir = ModuleDir();
            string serverId = Config.ServerIdFromCommandLine(Environment.GetCommandLineArgs());
            string serverDir = serverId == null ? null : Path.Combine(Path.Combine(ReadWrite.PATH, "Servers"), serverId);
            string dataDir = serverDir != null ? Path.Combine(serverDir, "Takaro") : moduleDir;
            try { Directory.CreateDirectory(dataDir); } catch (Exception) { dataDir = moduleDir; }

            _log = new FileLog(Path.Combine(dataDir, "Logs"), s => CommandWindow.LogWarning(s));
            try
            {
                _cfg = Config.Load(new[] { Path.Combine(dataDir, Config.FileName), Path.Combine(moduleDir, Config.FileName) });
            }
            catch (Exception e)
            {
                _log.Error("Takaro connector disabled: " + e.Message + " (copy TakaroConfig.txt.example to " + Path.Combine(dataDir, Config.FileName) + ")");
                return;
            }
            _log.DebugEnabled = _cfg.Debug;
            _log.Info("Takaro connector " + Version + " starting on Unturned " + Provider.APP_VERSION + ", config " + _cfg.LoadedFrom + ", server id " + (serverId ?? "?"));

            _main = new FrameQueue();
            _host = new GameObject("TakaroConnector");
            UnityEngine.Object.DontDestroyOnLoad(_host);
            _host.AddComponent<TakaroBehaviour>().Queue = _main;

            _players = new PlayerRegistry(Path.Combine(dataDir, "players.json"));
            _map = new MapService(_log);
            var profile = new GameProfile(Version, Provider.APP_VERSION, GameProfile.LoadEmbeddedIcon());
            _actions = new Actions(new UnturnedGame(), _main, _players, _cfg, _log, _map, ShutdownAfterReply) { Profile = profile };
            _client = new TakaroClient(() => new ClientWsConnection(), new ClientOptions
            {
                Url = _cfg.WsUrl,
                IdentityToken = _cfg.IdentityToken,
                RegistrationToken = _cfg.RegistrationToken,
                ServerName = _cfg.ServerName,
                Manifest = _cfg.ProtocolVersion >= 1 ? () => Capabilities.Build(Actions.Declared, _map.Capability(), profile) : (Func<JArray>)null,
                Profile = profile,
            }, _log, OnRequest);
            _events = new Events(_players, _cfg, _log, (type, data) => _client.SendGameEvent(type, data), () => _map.Ready ? _map.DimensionId : null);

            Provider.onEnemyConnected += OnConnected;
            Provider.onEnemyDisconnected += OnDisconnected;
            ChatManager.onChatted += OnChatted;
            PlayerLife.onPlayerDied += OnPlayerDied;
            Player.onPlayerStatIncremented += OnStat;
            DamageTool.damageZombieRequested += OnDamageZombie;
            DamageTool.damageAnimalRequested += OnDamageAnimal;
            CommandWindow.onCommandWindowOutputted += OnConsole;
            Level.onPostLevelLoaded += OnLevelLoaded;

            // Identify only once the level is loaded: Takaro syncs the item catalogue right after a new server
            // registers and gives up when the server is not reachable yet (the first boot loads for about a minute).
            _started = true;
            if (Level.isLoaded) OnLevelLoaded(0);
        }

        public void shutdown()
        {
            if (!_started) return;
            _started = false;
            Provider.onEnemyConnected -= OnConnected;
            Provider.onEnemyDisconnected -= OnDisconnected;
            ChatManager.onChatted -= OnChatted;
            PlayerLife.onPlayerDied -= OnPlayerDied;
            Player.onPlayerStatIncremented -= OnStat;
            DamageTool.damageZombieRequested -= OnDamageZombie;
            DamageTool.damageAnimalRequested -= OnDamageAnimal;
            CommandWindow.onCommandWindowOutputted -= OnConsole;
            Level.onPostLevelLoaded -= OnLevelLoaded;
            _log.Info("Takaro connector stopping");
            try { _players.Save(); } catch (Exception) { }
            _client.Stop();
            if (_host != null) UnityEngine.Object.Destroy(_host);
        }

        static string ModuleDir()
        {
            string loc = null;
            try { loc = typeof(TakaroNexus).Assembly.Location; } catch (Exception) { }
            if (!string.IsNullOrEmpty(loc))
            {
                string dir = Path.GetDirectoryName(loc);
                // Bin/Takaro.Unturned.dll or Takaro.Unturned.dll directly in the module folder
                if (string.Equals(Path.GetFileName(dir), "Bin", StringComparison.OrdinalIgnoreCase)) dir = Path.GetDirectoryName(dir);
                return dir;
            }
            return Path.Combine(Path.Combine(ReadWrite.PATH, "Modules"), "Takaro");
        }

        // ------------------------------------------------------------ requests

        void OnRequest(InboundRequest req)
        {
            Task.Run(async () =>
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
                    _actions.V1Tiles = _client.ProtocolVersion >= 1;
                    JToken result = await _actions.Run(req.Action, args);
                    _client.SendResponse(req.RequestId, result);
                }
                catch (Exception e)
                {
                    Actions.Classify(e, out string code, out string msg);
                    if (code == ErrorCodes.NotFound && req.Action == "getMapTile") _log.Debug(req.Action + ": " + msg);
                    else _log.Warn(req.Action + " failed (" + code + "): " + msg);
                    _client.SendError(req.RequestId, msg, code);
                }
            });
        }

        /// <summary>Runs once the response to shutdown has gone out: the game saves and exits after a short countdown.</summary>
        void ShutdownAfterReply()
        {
            Task.Delay(1500).ContinueWith(_ => _main.Run(() =>
            {
                _log.Info("shutdown requested by Takaro");
                Provider.shutdown(5, "Server shutdown requested by Takaro");
                return true;
            }));
        }

        // ------------------------------------------------------------ game hooks (game thread)

        void Safe(string what, Action a)
        {
            try { a(); }
            catch (Exception e) { _log.Error(what + " threw: " + e); }
        }

        void OnConnected(SteamPlayer sp) { Safe("player-connected", () => _events.Connected(UnturnedGame.Snapshot(sp))); }

        void OnDisconnected(SteamPlayer sp)
        {
            Safe("player-disconnected", () =>
            {
                _lastHit.Remove(sp.playerID.steamID.m_SteamID);
                _events.Disconnected(UnturnedGame.Snapshot(sp));
            });
        }

        void OnChatted(SteamPlayer sp, EChatMode mode, ref Color color, ref bool isRich, string text, ref bool isVisible)
        {
            if (sp == null) return;
            Safe("chat-message", () => _events.Chat(UnturnedGame.Snapshot(sp), mode.ToString(), text));
        }

        void OnPlayerDied(PlayerLife life, EDeathCause cause, ELimb limb, CSteamID instigator)
        {
            Safe("player-death", () =>
            {
                SteamPlayer victim = life?.channel?.owner;
                if (victim == null) return;
                SteamPlayer killer = instigator != CSteamID.Nil ? PlayerTool.getSteamPlayer(instigator) : null;
                _events.Death(UnturnedGame.Snapshot(victim), cause.ToString(), limb.ToString(), killer == null ? null : UnturnedGame.Snapshot(killer));
            });
        }

        static Player InstigatorPlayer(object instigator)
        {
            if (instigator is Player p) return p;
            if (instigator is PlayerCaller c) return c.player;
            return null;
        }

        void Remember(object instigator, string victim)
        {
            Player p = InstigatorPlayer(instigator);
            _log.Debug("hit " + (victim ?? "?") + " by " + (instigator == null ? "nothing" : instigator.GetType().Name) + (p == null ? " (not a player)" : ""));
            if (p == null || p.channel?.owner == null || string.IsNullOrEmpty(victim)) return;
            _lastHit[p.channel.owner.playerID.steamID.m_SteamID] = new KeyValuePair<string, float>(victim, Time.realtimeSinceStartup);
        }

        void OnDamageZombie(ref DamageZombieParameters parameters, ref bool shouldAllow)
        {
            if (!shouldAllow || parameters.zombie == null) return;
            object inst = parameters.instigator;
            string name = UnturnedGame.ZombieName(parameters.zombie.speciality);
            Safe("zombie damage", () => Remember(inst, name));
        }

        void OnDamageAnimal(ref DamageAnimalParameters parameters, ref bool shouldAllow)
        {
            if (!shouldAllow || parameters.animal == null) return;
            object inst = parameters.instigator;
            string name = parameters.animal.asset?.animalName;
            Safe("animal damage", () => Remember(inst, name));
        }

        void OnStat(Player player, EPlayerStat stat)
        {
            if (stat != EPlayerStat.KILLS_ZOMBIES_NORMAL && stat != EPlayerStat.KILLS_ZOMBIES_MEGA && stat != EPlayerStat.KILLS_ANIMALS) return;
            _log.Debug("kill stat " + stat);
            Safe("entity-killed", () =>
            {
                SteamPlayer sp = player?.channel?.owner;
                if (sp == null) return;
                string entity = null;
                if (_lastHit.TryGetValue(sp.playerID.steamID.m_SteamID, out var hit) && Time.realtimeSinceStartup - hit.Value < 10f) entity = hit.Key;
                if (entity == null) entity = stat == EPlayerStat.KILLS_ANIMALS ? "Animal" : stat == EPlayerStat.KILLS_ZOMBIES_MEGA ? "Mega Zombie" : "Zombie";
                string weapon = player.equipment != null && player.equipment.asset != null ? player.equipment.asset.itemName : null;
                _events.EntityKilled(UnturnedGame.Snapshot(sp), entity, weapon);
            });
        }

        void OnConsole(object text, ConsoleColor color)
        {
            if (text == null || _events == null) return;
            try { _events.Log(text.ToString()); } catch (Exception) { }
        }

        void OnLevelLoaded(int level)
        {
            Safe("level loaded", () =>
            {
                _events.AlreadyOnline(new UnturnedGame().Online());
                _events.LogOpen = true;
                MapFrame frame = _cfg.ProtocolVersion >= 1 ? new UnturnedGame().Map() : null;
                bool first = !_clientStarted;
                _clientStarted = true;
                Task.Run(() =>
                {
                    // The map goes into the first identify when it loads in time, otherwise in a capabilities update.
                    try
                    {
                        if (frame != null && _map.Load(frame) && !first && _client.SendCapabilities()) _log.Info("map: sent the updated capability manifest");
                    }
                    catch (Exception e) { _log.Warn("map: " + e.GetType().Name + ": " + e.Message); }
                    if (first) _client.Start();
                });
            });
        }
    }

    /// <summary>Drains the connector's game-thread queue once per frame.</summary>
    public sealed class TakaroBehaviour : MonoBehaviour
    {
        public FrameQueue Queue;

        void Update()
        {
            try { Queue?.Drain(); }
            catch (Exception e) { UnturnedLog.exception(e, "Takaro connector: game-thread work threw"); }
        }
    }
}
