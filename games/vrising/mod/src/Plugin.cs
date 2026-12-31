using System;
using System.IO;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using ProjectM;
using TakaroVRising.Core;
using TakaroVRising.Game;
using TakaroVRising.Protocol;

namespace TakaroVRising
{
    /// <summary>
    /// BepInEx 6 IL2CPP plugin for the V Rising dedicated server. Holds the Takaro WebSocket itself (no sidecar):
    /// the socket runs on its own threads, every game access is queued to the main thread (MainThread).
    /// </summary>
    [BepInPlugin("io.takaro.vrising", "Takaro V Rising connector", Version)]
    public sealed class Plugin : BasePlugin
    {
        public const string Version = "0.2.0"; // x-release-please-version
        internal static Plugin Instance;
        internal Core.FileLog Log2;
        internal Core.Config Cfg;
        internal TakaroClient Client;
        internal Actions Actions;
        internal Events Events;
        Harmony _harmony;
        DateTime _nextBanCheck = DateTime.MinValue;

        public override void Load()
        {
            Instance = this;
            string dir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
            Log2 = new Core.FileLog(Path.Combine(dir, "Logs"), s => Log.LogWarning(s));
            try { Cfg = Core.Config.Load(Path.Combine(dir, "TakaroConfig.txt")); }
            catch (Exception e)
            {
                Log.LogError("Takaro connector disabled: " + e.Message + " (copy TakaroConfig.txt.example to TakaroConfig.txt)");
                return;
            }
            Log2.DebugEnabled = Cfg.Debug;
            var profile = new GameProfile(Version, GameProfile.ReadGameVersion(Environment.CurrentDirectory), GameProfile.LoadEmbeddedIcon());
            Log2.Info("Takaro connector " + Version + " starting, V Rising " + (profile.GameVersion ?? "unknown") + ", " + Cfg.WsUrl);
            Actions = new Actions(Cfg, Log2, new BanStore(Path.Combine(dir, "bans.json"), Log2.Error)) { Profile = profile, Catalog = new Catalog() };
            Client = new TakaroClient(() => new ClientWsConnection(), new ClientOptions
            {
                Url = Cfg.WsUrl,
                IdentityToken = Cfg.IdentityToken,
                RegistrationToken = Cfg.RegistrationToken,
                ServerName = Cfg.ServerName,
                Manifest = Cfg.ProtocolVersion >= 1 ? () => Capabilities.Build(Actions.Declared, null, profile) : (Func<JArray>)null,
                Profile = profile,
            }, Log2, OnRequest);
            Events = new Events((type, data) => Client.SendGameEvent(type, data), Log2) { Catalog = Actions.Catalog };
            MainThread.Tick += OnTick;
            _harmony = new Harmony("io.takaro.vrising");
            _harmony.PatchAll(typeof(Hooks));
            // Takaro is contacted once the world and its prefab data are loaded (see OnTick): it asks for the item
            // catalogue right after identify, and an early answer would be empty.
            Log.LogInfo("Takaro connector " + Version + " loaded");
        }

        public override bool Unload()
        {
            _harmony?.UnpatchSelf();
            Client?.Stop();
            return true;
        }

        bool _started;

        void OnTick()
        {
            if (!_started)
            {
                if (!Catalog.WorldReady()) return;
                _started = true;
                Log2.Info("world loaded (" + Actions.Catalog.ItemCount + " items), connecting to Takaro");
                Client.Start();
            }
            Events.Tick();
            if (DateTime.UtcNow >= _nextBanCheck)
            {
                _nextBanCheck = DateTime.UtcNow.AddSeconds(30);
                try { Actions.ExpireBans(); } catch (Exception e) { Log2.Warn("ban expiry check failed: " + e.Message); }
            }
        }

        void OnRequest(InboundRequest req)
        {
            Task.Run(async () =>
            {
                try
                {
                    Args args = Args.Parse(req.RawArgs);
                    if (Cfg.Debug && args.Raw.Count > 0) Log2.Debug(req.Action + " args " + LogText.Clip(args.Raw.ToString(Newtonsoft.Json.Formatting.None), 400));
                    JToken result = await Actions.Run(req.Action, args);
                    Client.SendResponse(req.RequestId, result);
                }
                catch (Exception e)
                {
                    Actions.Classify(e, out string code, out string msg);
                    Log2.Warn(req.Action + " failed (" + code + "): " + msg);
                    Client.SendError(req.RequestId, msg, code);
                }
            });
        }
    }

    /// <summary>Harmony hooks. Both run on the main thread inside the game's own system update.</summary>
    [HarmonyPatch]
    static class Hooks
    {
        [HarmonyPatch(typeof(ServerBootstrapSystem), nameof(ServerBootstrapSystem.OnUpdate))]
        [HarmonyPostfix]
        static void Pump()
        {
            MainThread.Pump();
        }

        [HarmonyPatch(typeof(ChatMessageSystem), nameof(ChatMessageSystem.OnUpdate))]
        [HarmonyPrefix]
        static void Chat(ChatMessageSystem __instance)
        {
            try { Plugin.Instance?.Events?.OnChatSystem(__instance); }
            catch (Exception e) { Plugin.Instance?.Log2?.Warn("chat hook failed: " + e.GetType().Name + ": " + e.Message); }
        }

        [HarmonyPatch(typeof(DeathEventListenerSystem), nameof(DeathEventListenerSystem.OnUpdate))]
        [HarmonyPrefix]
        static void Death(DeathEventListenerSystem __instance)
        {
            try { Plugin.Instance?.Events?.OnDeathSystem(__instance); }
            catch (Exception e) { Plugin.Instance?.Log2?.Warn("death hook failed: " + e.GetType().Name + ": " + e.Message); }
        }
    }
}
