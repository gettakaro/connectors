using System;
using System.IO;
using System.Threading.Tasks;
using CommandSystem;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using LabApi.Features;
using LabApi.Features.Wrappers;
using LabApi.Loader;
using LabApi.Loader.Features.Plugins;
using Newtonsoft.Json.Linq;
using PlayerStatsSystem;
using TakaroScpsl.Core;
using TakaroScpsl.Game;
using TakaroScpsl.Protocol;
using UnityEngine;
using Action = System.Action;

namespace TakaroScpsl
{
    /// <summary>
    /// LabAPI plugin, loaded by the dedicated server. It holds the Takaro WebSocket itself (no sidecar) and touches
    /// game state only from the game thread through FrameQueue.
    /// </summary>
    public sealed class Plugin : LabApi.Loader.Features.Plugins.Plugin
    {
        public const string ConnectorVersion = "0.1.0"; // x-release-please-version

        public override string Name { get { return "Takaro"; } }
        public override string Description { get { return "Connects this server to Takaro (takaro.io)."; } }
        public override string Author { get { return "Takaro"; } }
        public override Version Version { get { return new Version(ConnectorVersion.Split('-')[0]); } }
        public override Version RequiredApiVersion { get { return new Version(LabApiProperties.CompiledVersion); } }

        /// <summary>The server stays "not modded": the plugin changes no gameplay.</summary>
        public override bool IsTransparent { get { return true; } }

        internal static Plugin Instance;
        internal static int MessageSeconds = 8;

        FileLog _log;
        Config _cfg;
        TakaroClient _client;
        Actions _actions;
        Events _events;
        PlayerRegistry _players;
        FrameQueue _main;
        GameObject _host;
        ConsoleTap _tap;
        bool _running;

        public override void Enable()
        {
            Instance = this;
            // LabAPI/configs/<port>/Takaro (GetConfigPath would append ".yml").
            string dataDir = this.GetConfigDirectory().FullName;
            string configPath = Path.Combine(dataDir, Config.FileName);
            Directory.CreateDirectory(dataDir);
            _log = new FileLog(Path.Combine(dataDir, "Logs"), s => LabApi.Features.Console.Logger.Raw("[Takaro] " + s.Replace("[Takaro] ", ""), ConsoleColor.Yellow));
            try
            {
                _cfg = Config.Load(new[] { configPath, Path.Combine(this.GetConfigDirectory(true).FullName, Config.FileName) });
            }
            catch (Exception e)
            {
                LabApi.Features.Console.Logger.Error("Takaro connector disabled: " + e.Message + " (create " + configPath + " from TakaroConfig.txt.example)");
                return;
            }
            _log.DebugEnabled = _cfg.Debug;
            MessageSeconds = _cfg.MessageSeconds;
            _log.Info("Takaro connector " + ConnectorVersion + " starting on SCP:SL " + GameCore.Version.VersionString + ", config " + _cfg.LoadedFrom);

            _main = new FrameQueue();
            _host = new GameObject("TakaroConnector");
            UnityEngine.Object.DontDestroyOnLoad(_host);
            _host.AddComponent<TakaroBehaviour>().Queue = _main;

            _players = new PlayerRegistry(Path.Combine(dataDir, "players.json"));
            var profile = new GameProfile(ConnectorVersion, GameCore.Version.VersionString, GameProfile.LoadEmbeddedIcon());
            _actions = new Actions(new ScpslGame(), _main, _players, _cfg, _log, ShutdownAfterReply) { Profile = profile };
            _client = new TakaroClient(() => new ClientWsConnection(), new ClientOptions
            {
                Url = _cfg.WsUrl,
                IdentityToken = _cfg.IdentityToken,
                RegistrationToken = _cfg.RegistrationToken,
                ServerName = _cfg.ServerName,
                Manifest = _cfg.ProtocolVersion >= 1 ? () => Capabilities.Build(Actions.Declared, profile) : (Func<JArray>)null,
                Profile = profile,
            }, _log, OnRequest);
            _events = new Events(_players, _cfg, _log, (type, data) => _client.SendGameEvent(type, data));
            _actions.Held = _events.Held;
            _host.GetComponent<TakaroBehaviour>().Events = _events;

            PlayerEvents.Joined += OnJoined;
            PlayerEvents.Left += OnLeft;
            PlayerEvents.Death += OnDeath;
            ServerEvents.RoundRestarted += OnRoundRestarted;
            global::Shutdown.OnQuit += Stop;
            _tap = new ConsoleTap(line => _events.Log(Names.Untagged(line)));
            ServerConsole.ConsoleOutputs[_tap.OutputId] = _tap;
            _running = true;
            // Identify once the server listens: Takaro reads the catalogues right after a new server registers.
            WaitForServer();
        }

        void WaitForServer()
        {
            Task.Run(async () =>
            {
                while (_running)
                {
                    bool ready = await _main.Run(() => Mirror.NetworkServer.active && InventorySystem.InventoryItemLoader.AvailableItems.Count > 0);
                    if (ready) break;
                    await Task.Delay(1000);
                }
                if (!_running) return;
                await _main.Run(() => { _events.AlreadyOnline(new ScpslGame().Online()); return true; });
                _events.LogOpen = true;
                _client.Start();
            });
        }

        public override void Disable() { Stop(); }

        void Stop()
        {
            if (!_running) return;
            _running = false;
            PlayerEvents.Joined -= OnJoined;
            PlayerEvents.Left -= OnLeft;
            PlayerEvents.Death -= OnDeath;
            ServerEvents.RoundRestarted -= OnRoundRestarted;
            global::Shutdown.OnQuit -= Stop;
            if (_tap != null) ServerConsole.ConsoleOutputs.TryRemove(_tap.OutputId, out _);
            _log.Info("Takaro connector stopping");
            // A stopping server raises no Left event: close the sessions of players still online.
            try
            {
                int left = _events.Held().Count;
                _events.EndRestart();
                foreach (OnlinePlayer p in new ScpslGame().Online()) { _events.Disconnected(p); left++; }
                if (left > 0 && !_client.Drain(TimeSpan.FromSeconds(2))) _log.Warn("stopping before Takaro acknowledged the last events");
            }
            catch (Exception e) { _log.Warn("closing player sessions at stop failed: " + e.Message); }
            _players.Save();
            _client.Stop();
            if (_host != null) UnityEngine.Object.Destroy(_host);
        }

        void OnRequest(InboundRequest req) { Task.Run(() => _actions.Answer(_client, req)); }

        void ShutdownAfterReply()
        {
            Task.Delay(1500).ContinueWith(_ => _main.Run(() =>
            {
                _log.Info("shutdown requested by Takaro");
                new ScpslGame().Shutdown("Server shutdown requested by Takaro");
                return true;
            }));
        }

        // ------------------------------------------------------------ game hooks (game thread)

        void Safe(string what, Action a)
        {
            try { a(); }
            catch (Exception e) { _log.Error(what + " threw: " + e); }
        }

        static bool Real(Player p) { return p != null && !p.IsNpc && !p.IsDummy && !p.IsHost && PlayerRegistry.FromUserId(p.UserId) != null; }

        void OnRoundRestarted() { Safe("round restart", () => _events.RoundRestarting()); }

        void OnJoined(PlayerJoinedEventArgs e) { Safe("player-connected", () => { if (Real(e.Player)) _events.Connected(ScpslGame.Snapshot(e.Player)); }); }

        void OnLeft(PlayerLeftEventArgs e) { Safe("player-disconnected", () => { if (Real(e.Player)) _events.Disconnected(ScpslGame.Snapshot(e.Player)); }); }

        /// <summary>A player's console line meant as chat.</summary>
        internal void Chat(Player p, string text) { Safe("chat-message", () => { if (Real(p)) _events.Chat(ScpslGame.Snapshot(p), text); }); }

        void OnDeath(PlayerDeathEventArgs e)
        {
            Safe("death", () =>
            {
                Player victim = e.Player, attacker = e.Attacker;
                if (victim == null) return;
                if (Real(victim))
                {
                    // The game kills the character of a leaving player (disconnect drop). That is no death
                    // for Takaro: Mirror has already removed the connection when it happens.
                    var conn = victim.ReferenceHub.connectionToClient;
                    if (conn == null || !Mirror.NetworkServer.connections.ContainsKey(conn.connectionId)) return;
                    OnlinePlayer v = ScpslGame.Snapshot(victim);
                    v.X = e.OldPosition.x; v.Y = e.OldPosition.y; v.Z = e.OldPosition.z;
                    _events.Death(v, e.DamageHandler?.GetType().Name, Real(attacker) && attacker != victim ? ScpslGame.Snapshot(attacker) : null);
                }
                else if (Real(attacker) && victim.IsNpc)
                {
                    OnlinePlayer killer = ScpslGame.Snapshot(attacker);
                    // A killer who died in the same blast has no position left: report where the kill happened.
                    if (killer.Dead) { killer.X = e.OldPosition.x; killer.Y = e.OldPosition.y; killer.Z = e.OldPosition.z; }
                    _events.EntityKilled(killer, ScpslGame.RoleName(e.OldRole), Weapon(attacker, e.DamageHandler));
                }
            });
        }

        static string Weapon(Player attacker, DamageHandlerBase handler)
        {
            if (handler is FirearmDamageHandler gun) return ScpslGame.ItemName(gun.WeaponType);
            if (handler is ExplosionDamageHandler) return "HE Grenade";
            if (handler is JailbirdDamageHandler) return "Jailbird";
            if (handler is MicroHidDamageHandler) return "Micro H.I.D.";
            if (handler is DisruptorDamageHandler) return "3-X Particle Disruptor";
            if (attacker.IsSCP) return ScpslGame.RoleName(attacker.Role);
            var item = attacker.CurrentItem;
            return item == null ? "fists" : ScpslGame.ItemName(item.Type);
        }
    }

    /// <summary>The game has no text chat: ".chat hello" (or ".c hello") in the game console sends one.</summary>
    [CommandHandler(typeof(ClientCommandHandler))]
    public sealed class ChatCommand : ICommand
    {
        public string Command { get { return "chat"; } }
        public string[] Aliases { get { return new[] { "c" }; } }
        public string Description { get { return "Send a chat message or a Takaro command, for example .chat hello; type a Takaro command with its prefix after .chat"; } }

        public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
        {
            Player p = Player.Get(sender);
            string text = arguments.Count == 0 ? "" : string.Join(" ", arguments.Array, arguments.Offset, arguments.Count);
            if (p == null || Plugin.Instance == null || text.Trim().Length == 0) { response = "Usage: .chat <message>"; return false; }
            Plugin.Instance.Chat(p, text);
            response = "You: " + text;
            return true;
        }
    }

    /// <summary>Receives the server console lines (for Takaro's log events).</summary>
    sealed class ConsoleTap : IOutput
    {
        readonly Action<string> _line;
        public ConsoleTap(Action<string> line) { _line = line; }
        public string OutputId { get { return "takaro-log"; } }
        public bool Available() { return true; }
        public void Print(string text) { try { _line(text); } catch (Exception) { } }
        public void Print(string text, ConsoleColor c) { Print(text); }
        public void Print(string text, ConsoleColor c, Color rgbColor) { Print(text); }
    }

    /// <summary>Drains the connector's game-thread queue once per frame.</summary>
    public sealed class TakaroBehaviour : MonoBehaviour
    {
        public FrameQueue Queue;
        public Game.Events Events;

        void Update()
        {
            try { Queue?.Drain(); Events?.Tick(DateTime.UtcNow); }
            catch (Exception e) { LabApi.Features.Console.Logger.Error("Takaro connector: game-thread work threw: " + e); }
        }
    }
}
