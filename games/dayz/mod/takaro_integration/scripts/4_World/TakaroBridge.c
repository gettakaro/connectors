// TakaroBridge — top-level controller.
// Owned by MissionServer. Created once at server boot, runs forever until shutdown.
//
// Responsibilities:
//   1. Load config and bootstrap auth (registration token -> identity token).
//   2. Hold the HTTP client and event queue.
//   3. Drive two timers: event flush and command poll.
//   4. Route gameplay events into the queue and operations into the dispatcher.

class TakaroBridge
{
    static const string VERSION = "0.2.0";

    ref TakaroHttpClient m_Http;
    ref TakaroEventQueue m_Queue;
    ref TakaroCommandDispatcher m_Dispatcher;

    bool m_Initialized;
    bool m_Registered;          // true once we have a GameServerId and identity token
    float m_AccumFlush;
    float m_AccumPoll;
    float m_AccumRegister;
    // While the sidecar is not up or has not identified with Takaro yet, ask it again this often.
    static const float REGISTER_RETRY_SEC = 5;
    int m_FlushIntervalSec;
    int m_PollIntervalSec;

    // bisHash (no '=' padding) -> Steam64. Captured on connect so that at
    // disconnect — when identity may be shedding state — we can still send
    // the same gameId we sent on connect. Without this Takaro's resolveRef
    // throws BadRequestError("Platform ID collision detected") and silently
    // drops the disconnect event.
    ref map<string, string> m_BisToSteam;
    ref map<string, string> m_BisToName;
    ref map<string, string> m_BisToCharacter = new map<string, string>;

    void TakaroBridge()
    {
        m_Initialized = false;
        m_Registered = false;
        m_AccumFlush = 0;
        m_AccumPoll = 0;
        m_BisToSteam = new map<string, string>();
        m_BisToName = new map<string, string>();
    }

    void Initialize()
    {
        TakaroLog.Info("Bridge v" + VERSION + " starting");
        GetGame().GetVersion(m_GameVersion);
        TakaroConfig.Load();
        TakaroConfigData cfg = TakaroConfig.Get();

        if (!TakaroConfig.IsConfigured())
        {
            TakaroLog.Warn("Bridge is unconfigured. Edit $profile:TakaroIntegration/config.json (TakaroApiUrl + IdentityToken or RegistrationToken) and restart.");
            return;
        }

        m_Http = new TakaroHttpClient(cfg.TakaroApiUrl, cfg.IdentityToken, cfg.RequestTimeoutSeconds);
        m_Queue = new TakaroEventQueue(2000);
        m_Dispatcher = new TakaroCommandDispatcher(m_Http);

        // Convert ms intervals to seconds for OnUpdate accumulators.
        m_FlushIntervalSec = Math.Max(1, cfg.EventBatchIntervalMs / 1000);
        m_PollIntervalSec = Math.Max(1, cfg.CommandPollIntervalMs / 1000);

        m_Initialized = true;

        if (cfg.IdentityToken != "" && cfg.GameServerId != "")
        {
            m_Registered = true;
            TakaroLog.Info("Already registered (gameserver=" + cfg.GameServerId + ")");
        }
        else
        {
            // The sidecar registers with Takaro and answers with this server's identity.
            BootstrapRegistration();
        }
    }

    // ---- Registration -------------------------------------------------

    private ref TakaroRegistrationCallback m_RegCallback;

    void BootstrapRegistration()
    {
        TakaroConfigData cfg = TakaroConfig.Get();
        TakaroLog.Info("Asking the sidecar for this server's Takaro identity");

        TakaroRegistrationRequest req = new TakaroRegistrationRequest();
        req.registrationToken = cfg.RegistrationToken;
        req.serverName = "DayZ Server";
        req.gameType = "dayz";
        req.bridgeVersion = VERSION;

        string body;
        JsonSerializer js = new JsonSerializer;
        js.WriteToString(req, false, body);

        m_RegCallback = new TakaroRegistrationCallback("register");
        m_RegCallback.m_Bridge = this;
        m_Http.Post("/gameserver/register", body, m_RegCallback);
    }

    void OnRegistrationComplete(bool ok, string body)
    {
        if (!ok)
        {
            TakaroLog.Warn("Sidecar not ready yet (" + body + "); asking again in " + REGISTER_RETRY_SEC.ToString() + " s");
            return;
        }
        TakaroRegistrationResponse resp = new TakaroRegistrationResponse();
        string err;
        JsonSerializer js = new JsonSerializer;
        if (!js.ReadFromString(resp, body, err))
        {
            TakaroLog.Error("Could not parse registration response: " + err);
            return;
        }
        TakaroConfigData cfg = TakaroConfig.Get();
        cfg.IdentityToken = resp.identityToken;
        cfg.GameServerId = resp.gameServerId;
        cfg.RegistrationToken = "";
        TakaroConfig.Save();
        AdoptAccount(TakaroJson.StringField(body, "account"));
        m_Http.UpdateAuth(resp.identityToken);
        m_Registered = true;
        TakaroLog.Info("Registration complete (gameserver=" + resp.gameServerId + ")");
    }

    // ---- Takaro account ----------------------------------------------

    // Events are held only for the Takaro account the sidecar is set up for, which it names on
    // register, on every poll and on every events reply. Before any sidecar named one (no
    // registration token yet) nothing is collected; when the account changes (a new token,
    // identity or Takaro URL) everything held for the old one is dropped, so it never reaches the
    // new account. A sidecar restart with the same account keeps them.
    void AdoptAccount(string account)
    {
        if (account == "") return;
        TakaroConfigData cfg = TakaroConfig.Get();
        if (cfg.Account == account) return;
        if (cfg.Account != "")
            TakaroLog.Warn("The sidecar now sends to another Takaro account: dropped " + m_Queue.Count().ToString() + " held event(s) of the old one");
        else
            TakaroLog.Info("The sidecar named this server's Takaro account; collecting events from now on");
        m_Queue.Clear();
        m_InFlightBatch = null;
        cfg.Account = account;
        TakaroConfig.Save();
    }

    void EnqueueEvent(string ev)
    {
        if (TakaroConfig.Get().Account == "") return;
        m_Queue.Enqueue(ev);
    }

    // ---- Gameplay events ---------------------------------------------

    void OnPlayerConnected(PlayerBase player, PlayerIdentity identity)
    {
        if (!m_Initialized) return;
        if (!identity) return;
        // A kick never reaches PlayerDisconnected, so its guard outlives the
        // session; without this the next disconnect would be swallowed.
        m_DisconnectEmitted.Remove(identity.GetId());
        EnqueueEvent(TakaroEventFactory.Connected(identity, player));
        TakaroLog.Debug("event: player-connected " + identity.GetName());

        // Cache identity bits so disconnect can re-emit the same gameId/name
        // even when PlayerIdentity is null at logout time. Resolve the name
        // through TakaroNameCache so a bogus "Survivor" doesn't poison the
        // session cache when the persistent cache has the real name.
        string bisKey = identity.GetId();
        int eqIdx = bisKey.IndexOf("=");
        if (eqIdx >= 0) bisKey = bisKey.Substring(0, eqIdx);
        m_BisToSteam.Set(bisKey, identity.GetPlainId());
        m_BisToName.Set(bisKey, TakaroNameCache.Resolve(identity.GetPlainId(), identity.GetName()));
        m_BisToCharacter.Set(bisKey, TakaroCharacter.JsonMember(player));
    }

    // identity + uid come straight from MissionServer.PlayerDisconnected;
    // player may already be null/deleted by the time we're called.
    // M3: uids whose player-disconnected was already emitted by a kick/ban
    // (GetGame().DisconnectPlayer does NOT run MissionServer.PlayerDisconnected,
    // so the dispatcher emits it itself). Guards against a double event.
    ref map<string, bool> m_DisconnectEmitted = new map<string, bool>;

    void OnPlayerKickedByTakaro(PlayerBase player, PlayerIdentity identity)
    {
        if (!identity) return;
        string uid = identity.GetId();
        OnPlayerDisconnected(player, identity, uid);
        m_DisconnectEmitted.Set(uid, true);
    }

    // A banned player's join was refused before it was reported: swallow the disconnect
    // DayZ runs for it, so Takaro sees nothing of that join.
    void OnJoinRefused(PlayerIdentity identity)
    {
        if (!identity) return;
        m_DisconnectEmitted.Set(identity.GetId(), true);
        TakaroLog.Info("join refused (banned): " + identity.GetPlainId());
    }

    void OnPlayerDisconnected(PlayerBase player, PlayerIdentity identity, string uid)
    {
        if (!m_Initialized) return;
        if (m_DisconnectEmitted.Contains(uid))
        {
            m_DisconnectEmitted.Remove(uid);
            return;
        }

        // Strip '=' padding from uid so it matches the cache key we wrote on
        // connect.
        string bisKey = uid;
        int eqIdx = bisKey.IndexOf("=");
        if (eqIdx >= 0) bisKey = bisKey.Substring(0, eqIdx);

        string cachedSteam = "";
        string cachedName = "";
        if (m_BisToSteam.Contains(bisKey)) cachedSteam = m_BisToSteam.Get(bisKey);
        if (m_BisToName.Contains(bisKey)) cachedName = m_BisToName.Get(bisKey);
        string cachedCharacter = "";
        if (m_BisToCharacter.Contains(bisKey)) cachedCharacter = m_BisToCharacter.Get(bisKey);

        EnqueueEvent(TakaroEventFactory.Disconnected(identity, player, uid, cachedSteam, cachedName, cachedCharacter));

        if (identity)
            TakaroLog.Info("event: player-disconnected " + identity.GetName());
        else
            TakaroLog.Info("event: player-disconnected uid=" + uid + " (cached steam=" + cachedSteam + ")");

        m_BisToSteam.Remove(bisKey);
        m_BisToName.Remove(bisKey);
        m_BisToCharacter.Remove(bisKey);
    }

    void OnChatMessage(PlayerIdentity sender, string channel, string text)
    {
        if (!m_Initialized) return;
        if (!sender) return;
        EnqueueEvent(TakaroEventFactory.Chat(sender, channel, text));
    }

    void OnPlayerKilled(PlayerBase victim, EntityAI killer, string weapon)
    {
        if (!m_Initialized) return;
        if (!victim) return;

        string cachedPlayer = "";
        if (!victim.GetIdentity())
        {
            cachedPlayer = CachedPlayerJson(victim.GetCachedID());
            if (cachedPlayer == "")
            {
                TakaroLog.Warn("player-death skipped: body has no identity and no cached player");
                return;
            }
        }
        EnqueueEvent(TakaroEventFactory.Death(victim, killer, weapon, cachedPlayer));
    }

    // The connect-time player for a BIS uid, or "" if none is cached.
    protected string CachedPlayerJson(string uid)
    {
        string bisKey = uid;
        int eqIdx = bisKey.IndexOf("=");
        if (eqIdx >= 0) bisKey = bisKey.Substring(0, eqIdx);
        if (!m_BisToSteam.Contains(bisKey)) return "";
        string name = TakaroEventFactory.Safe(m_BisToName.Get(bisKey));
        return TakaroEventFactory.PlayerRef(m_BisToSteam.Get(bisKey), name, bisKey, 0, m_BisToCharacter.Get(bisKey));
    }

    // F4 — a player killed an infected/animal. `entityType` is the victim
    // classname, `weapon` the resolved weapon/ammo classname.
    void OnEntityKilled(PlayerBase player, string entityType, string weapon, vector pos)
    {
        if (!m_Initialized) return;
        if (!player) return;
        EnqueueEvent(TakaroEventFactory.EntityKilled(player, entityType, weapon, pos));
        TakaroLog.Debug("event: entity-killed " + entityType);
    }

    void OnRawLogLine(string line)
    {
        if (!m_Initialized) return;
        EnqueueEvent(TakaroEventFactory.LogLine(line));
    }

    // ---- Tick --------------------------------------------------------

    void OnUpdate(float timeslice)
    {
        if (!m_Initialized) return;
        if (!m_Registered)
        {
            m_AccumRegister += timeslice;
            if (m_AccumRegister >= REGISTER_RETRY_SEC && (!m_RegCallback || m_RegCallback.m_Done))
            {
                m_AccumRegister = 0;
                BootstrapRegistration();
            }
            return;
        }

        m_AccumFlush += timeslice;
        m_AccumPoll += timeslice;

        if (m_AccumFlush >= m_FlushIntervalSec)
        {
            m_AccumFlush = 0;
            FlushEvents();
        }

        if (m_AccumPoll >= m_PollIntervalSec)
        {
            m_AccumPoll = 0;
            PollOperations();
        }
    }

    private ref TakaroFlushCallback m_FlushCallback;
    private ref array<string> m_InFlightBatch;
    private string m_InFlightAccount;
    private bool m_WarnedNoAccount;

    void FlushEvents()
    {
        if (m_Queue.Count() == 0) return;
        if (m_FlushCallback && !m_FlushCallback.m_Done) return; // back-pressure

        TakaroConfigData cfg = TakaroConfig.Get();
        m_InFlightBatch = m_Queue.Drain(cfg.MaxEventsPerBatch);
        if (m_InFlightBatch.Count() == 0) return;

        // Each entry is already a complete JSON object for one event. Stitch
        // them into the batch envelope by hand so we don't lose per-type
        // field shape (JsonSerializer would re-emit empty fields).
        string body = "{\"events\":[";
        for (int i = 0; i < m_InFlightBatch.Count(); i++)
        {
            if (i > 0) body += ",";
            body += m_InFlightBatch[i];
        }
        body += "]}";

        if (cfg.DryRun)
        {
            TakaroLog.Info("[dry-run] Would POST " + m_InFlightBatch.Count().ToString() + " events");
            m_InFlightBatch = null;
            return;
        }

        m_FlushCallback = new TakaroFlushCallback("flush");
        m_FlushCallback.m_Bridge = this;

        // Tagged with the account the events were collected for: the sidecar refuses them if it
        // now sends to another one.
        m_InFlightAccount = cfg.Account;
        string path = "/gameserver/" + cfg.GameServerId + "/events?account=" + cfg.Account;
        m_Http.Post(path, body, m_FlushCallback);
    }

    void OnFlushComplete(bool ok, string body)
    {
        // A batch the sidecar refused (collected for another account) is answered ok too: it is
        // gone, and the account in the answer drops the rest held for the old account.
        if (ok) AdoptAccount(TakaroJson.StringField(body, "account"));
        if (!ok && m_InFlightBatch && m_InFlightBatch.Count() > 0 && m_InFlightAccount == TakaroConfig.Get().Account)
        {
            TakaroLog.Warn("Flush failed — requeueing " + m_InFlightBatch.Count().ToString() + " events");
            m_Queue.Requeue(m_InFlightBatch);
        }
        m_InFlightBatch = null;
    }

    private ref TakaroPollCallback m_PollCallback;
    // The server build ("1.30.164289"), sent on every poll so the sidecar can name it in
    // Takaro's game profile.
    private string m_GameVersion;

    void PollOperations()
    {
        if (m_PollCallback && !m_PollCallback.m_Done) return;

        TakaroConfigData cfg = TakaroConfig.Get();
        if (cfg.GameServerId == "") return;

        m_PollCallback = new TakaroPollCallback("poll");
        m_PollCallback.m_Bridge = this;

        string path = "/gameserver/" + cfg.GameServerId + "/poll";
        if (m_GameVersion != "") path += "?gameVersion=" + m_GameVersion;
        m_Http.Get(path, m_PollCallback);
    }

    void OnPollComplete(bool ok, string body)
    {
        if (!ok || body == "") return;
        string account = TakaroJson.StringField(body, "account");
        if (account == "" && TakaroConfig.Get().Account == "" && !m_WarnedNoAccount)
        {
            m_WarnedNoAccount = true;
            TakaroLog.Warn("The sidecar names no Takaro account (older than this mod?): no events are sent until it is updated");
        }
        AdoptAccount(account);

        TakaroOperationsResponse resp = new TakaroOperationsResponse();
        string err;
        JsonSerializer js = new JsonSerializer;
        if (!js.ReadFromString(resp, body, err))
        {
            TakaroLog.Warn("Could not parse poll response: " + err);
            return;
        }
        if (resp.operations.Count() == 0) return;

        TakaroLog.Debug("Received " + resp.operations.Count().ToString() + " operations");
        for (int i = 0; i < resp.operations.Count(); i++)
            m_Dispatcher.Dispatch(resp.operations[i]);
    }
}

// ---- Registration request/response shapes -----------------------------

class TakaroRegistrationRequest
{
    string registrationToken;
    string serverName;
    string gameType;
    string bridgeVersion;
}

class TakaroRegistrationResponse
{
    string identityToken;
    string gameServerId;
}

class TakaroRegistrationCallback : TakaroHttpCallback
{
    TakaroBridge m_Bridge;

    void TakaroRegistrationCallback(string tag = "register")
    {
        m_Tag = tag;
    }

    override void OnComplete()
    {
        if (m_Bridge)
            m_Bridge.OnRegistrationComplete(m_Ok, m_ResponseBody);
    }
}

class TakaroFlushCallback : TakaroHttpCallback
{
    TakaroBridge m_Bridge;

    void TakaroFlushCallback(string tag = "flush")
    {
        m_Tag = tag;
    }

    override void OnComplete()
    {
        if (m_Bridge)
            m_Bridge.OnFlushComplete(m_Ok, m_ResponseBody);
    }
}

class TakaroPollCallback : TakaroHttpCallback
{
    TakaroBridge m_Bridge;

    void TakaroPollCallback(string tag = "poll")
    {
        m_Tag = tag;
    }

    override void OnComplete()
    {
        if (m_Bridge)
            m_Bridge.OnPollComplete(m_Ok, m_ResponseBody);
    }
}
