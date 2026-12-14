using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using TakaroSpaceEngineers.Core;
using TakaroSpaceEngineers.Game;
using TakaroSpaceEngineers.Protocol;
using VRage.FileSystem;
using VRage.Game.ModAPI;
using VRage.GameServices;
using VRage.Plugins;
using VRage.Utils;

namespace TakaroSpaceEngineers
{
    /// <summary>
    /// Entry point found by the dedicated server's own plugin loader (the Plugins section of
    /// SpaceEngineers-Dedicated.cfg, or -plugin on the command line). Holds the Takaro WebSocket itself (no Torch, no
    /// sidecar) and touches game state only from the game thread, inside Update.
    /// </summary>
    public sealed class TakaroPlugin : IPlugin
    {
        public const string Version = "0.1.0"; // x-release-please-version

        readonly SpaceEngineersGame _game = new SpaceEngineersGame();
        FileLog _log;
        TakaroClient _client;
        Actions _actions;
        Events _events;
        PlayerRegistry _players;
        FrameQueue _main;
        LogTail _tail;
        Timer _banTimer;
        int _lifting, _stopped;
        bool _clientStarted;
        DateTime _nextRefresh;

        // the session whose hooks are attached
        MySession _session;
        MyPlayerCollection _collection;
        MyMultiplayerBase _multiplayer;

        public void Init(object gameInstance)
        {
            if (!Sandbox.Engine.Platform.Game.IsDedicated) return;
            string pluginDir = Path.GetDirectoryName(typeof(TakaroPlugin).Assembly.Location);
            string dataDir = Path.Combine(MyFileSystem.UserDataPath, "Takaro");
            Config cfg;
            try
            {
                _log = new FileLog(Path.Combine(dataDir, "Logs"), s => MyLog.Default.WriteLineAndConsole(s));
                cfg = Config.Load(new[] { Path.Combine(dataDir, Config.FileName), Path.Combine(pluginDir, Config.FileName) });
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[Takaro] connector disabled: " + e.Message + " (copy TakaroConfig.txt.example to " + Path.Combine(dataDir, Config.FileName) + ")");
                return;
            }
            _log.DebugEnabled = cfg.Debug;
            string gameVersion = SpaceEngineersGame.Version;
            _log.Info("Takaro connector " + Version + " starting on Space Engineers " + gameVersion + ", config " + cfg.LoadedFrom);
            try { _log.Info(cfg.UseStoredIdentity(Path.Combine(dataDir, Config.IdentityFileName))); }
            catch (Exception e) { _log.Error("cannot keep the derived identity in " + Path.Combine(dataDir, Config.IdentityFileName) + " (" + e.Message + "); renaming SERVER_NAME would register a new server"); }

            _players = new PlayerRegistry(Path.Combine(dataDir, "players.json"));
            var profile = new GameProfile(Version, gameVersion, GameProfile.LoadEmbeddedIcon());
            var main = new FrameQueue();
            _actions = new Actions(_game, main, _players, new BanStore(Path.Combine(dataDir, "bans.json"), _log), cfg, _log, ShutdownAfterReply) { Profile = profile };
            _client = new TakaroClient(() => new TlsWebSocket(), new ClientOptions
            {
                Url = cfg.WsUrl,
                IdentityToken = cfg.IdentityToken,
                RegistrationToken = cfg.RegistrationToken,
                ServerName = cfg.ServerName,
                Manifest = cfg.ProtocolVersion >= 1 ? () => Capabilities.Build(Actions.Supported, profile) : (Func<JArray>)null,
                Profile = profile,
            }, _log, req => Task.Run(() => _actions.Answer(_client, req)));
            _events = new Events(_players, cfg, _log, _client.SendGameEvent);
            if (cfg.ForwardLog) _tail = new LogTail(() => MyLog.Default.GetFilePath(), _events.Log);
            _main = main; // last: Update does nothing before it is set
        }

        /// <summary>Called by the game once per frame on the game thread.</summary>
        public void Update()
        {
            if (_main == null) return;
            try
            {
                MySession now = MySession.Static != null && MySession.Static.Ready && MyMultiplayer.Static != null ? MySession.Static : null;
                if (now != _session) { Detach(); if (now != null) Attach(now); }
                if (_session != null && DateTime.UtcNow >= _nextRefresh)
                {
                    // Keeps a recent position for player-disconnected, which fires after the player object is gone.
                    _nextRefresh = DateTime.UtcNow.AddSeconds(2);
                    _players.Update(_game.Online());
                }
                _main.Drain();
            }
            catch (Exception e) { _log.Error("game-thread work threw: " + e); }
        }

        void Attach(MySession session)
        {
            _session = session;
            _collection = session.Players;
            _multiplayer = MyMultiplayer.Static;
            foreach (OnlinePlayer p in _game.Online()) _events.Connected(p);
            _collection.PlayersChanged += OnPlayersChanged;
            _multiplayer.ChatMessageReceived += OnChat;
            MyDamageSystem.Static.RegisterDestroyHandler(int.MaxValue, OnDestroyed);
            _log.Info("world '" + session.Name + "' is running");
            if (_clientStarted) return;
            // Identify only once the world runs: Takaro syncs the item catalogue right after a new server registers.
            _clientStarted = true;
            _client.Start();
            _tail?.Start(TimeSpan.FromSeconds(1));
            _banTimer = new Timer(_ => LiftBans(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        void Detach()
        {
            if (_session == null) return;
            _collection.PlayersChanged -= OnPlayersChanged;
            _multiplayer.ChatMessageReceived -= OnChat;
            // MyDamageSystem forgets its handlers when the session unloads.
            _events.DisconnectAll();
            _session = null;
        }

        async void LiftBans()
        {
            if (Interlocked.Exchange(ref _lifting, 1) == 1) return;
            try { await _actions.LiftExpiredBans(); }
            catch (Exception e) { _log.Error("lifting expired bans failed: " + e.Message); }
            finally { Interlocked.Exchange(ref _lifting, 0); }
        }

        /// <summary>Runs once the response to shutdown is written (or its bounded wait ran out): the world is saved, then the server exits.</summary>
        void ShutdownAfterReply()
        {
            Task.Delay(1500).ContinueWith(_ => _main.Run(() =>
            {
                _log.Info("shutdown requested by Takaro: saving, then stopping");
                try { if (MySession.Static != null && !MySession.Static.Save()) _log.Error("the world could not be saved before the shutdown"); }
                catch (Exception e) { _log.Error("saving before the shutdown threw: " + e); }
                MySandboxGame.ExitThreadSafe();
                return true;
            }));
        }

        /// <summary>The game unloads its plugins when it exits.</summary>
        public void Dispose()
        {
            if (_main == null || Interlocked.Exchange(ref _stopped, 1) == 1) return;
            _log.Info("Takaro connector stopping");
            _banTimer?.Dispose();
            _tail?.Stop();
            try
            {
                _events.DisconnectAll();
                if (_clientStarted && !_client.Drain(TimeSpan.FromSeconds(2))) _log.Warn("stopping before Takaro acknowledged the last events");
            }
            catch (Exception e) { _log.Warn("closing player sessions at stop failed: " + e.Message); }
            _players.Save();
            _client.Stop();
        }

        // ------------------------------------------------------------ game hooks (game thread)

        void Safe(string what, Action a)
        {
            try { a(); }
            catch (Exception e) { _log.Error(what + " threw: " + e); }
        }

        void OnPlayersChanged(bool added, MyPlayer.PlayerId id)
        {
            if (id.SerialId != 0) return; // creatures and combat bots
            Safe(added ? "player-connected" : "player-disconnected", () =>
            {
                if (!added) { _events.Disconnected(id.SteamId.ToString()); return; }
                MyPlayer p = _session.Players.GetPlayerById(id);
                if (SpaceEngineersGame.IsHuman(p)) _events.Connected(SpaceEngineersGame.Snapshot(p));
            });
        }

        void OnChat(ulong from, string text, ChatChannel channel, long target, ChatMessageCustomData? custom)
        {
            Safe("chat-message", () =>
            {
                MyPlayer p = _session.Players.GetPlayerById(new MyPlayer.PlayerId(from));
                if (!SpaceEngineersGame.IsHuman(p)) return;
                MyPlayer to = null;
                if (channel == ChatChannel.Private) to = _session.Players.GetPlayerById(new MyPlayer.PlayerId(_session.Players.TryGetSteamId(target)));
                _events.Chat(SpaceEngineersGame.Snapshot(p), channel.ToString(), text, SpaceEngineersGame.IsHuman(to) ? SpaceEngineersGame.Snapshot(to) : null);
            });
        }

        void OnDestroyed(object target, MyDamageInformation info)
        {
            if (!(target is MyCharacter body)) return;
            Safe("death", () =>
            {
                MyPlayer victim = MyPlayer.GetPlayerFromCharacter(body);
                MyPlayer killer = SpaceEngineersGame.Attacker(info, out string weapon);
                if (SpaceEngineersGame.IsHuman(victim))
                {
                    _events.Death(SpaceEngineersGame.Snapshot(victim), info.Type.String, killer == null ? null : SpaceEngineersGame.Snapshot(killer));
                    return;
                }
                string name = _game.CreatureName(body);
                _log.Debug(name + " died: " + info.Type.String + ", attacker " + (killer == null ? "none" : killer.Id.SteamId.ToString()));
                if (killer != null) _events.EntityKilled(SpaceEngineersGame.Snapshot(killer), name, weapon);
            });
        }
    }
}
