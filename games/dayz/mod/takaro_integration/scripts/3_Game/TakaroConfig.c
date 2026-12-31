// Persistent configuration for the Takaro bridge.
// Stored at: $profile:TakaroIntegration/config.json
// Loaded on server start, regenerated with defaults if missing.

class TakaroConfigData
{
    string TakaroApiUrl;            // the sidecar's local URL: the mod posts events and polls here, the sidecar holds the Takaro WebSocket
    string IdentityToken;           // filled in from the sidecar; the Takaro tokens live in the sidecar's config
    string RegistrationToken;       // not needed: the sidecar registers with Takaro; kept for older configs
    string GameServerId;            // server identity used in /gameserver/<id>/... paths to the sidecar
    string Account;                 // the Takaro account the sidecar last named; events are held only for it
    int CommandPollIntervalMs;      // How often to poll for outbound commands
    int EventBatchIntervalMs;       // How often to flush queued events
    int MaxEventsPerBatch;          // Max events sent per flush
    int RequestTimeoutSeconds;      // HTTP request timeout
    bool LogVerbose;                // Verbose logging to RPT
    bool DryRun;                    // If true, log outbound calls instead of sending
    int MapSurvey;                  // 1 = survey the world once for Takaro map tiles, 0 = never

    void TakaroConfigData()
    {
        TakaroApiUrl = "http://127.0.0.1:8088";
        IdentityToken = "";
        RegistrationToken = "";
        GameServerId = "local";
        Account = "";
        CommandPollIntervalMs = 2000;
        EventBatchIntervalMs = 1000;
        MaxEventsPerBatch = 50;
        RequestTimeoutSeconds = 10;
        LogVerbose = false;
        DryRun = false;
        MapSurvey = 1;
    }
}

class TakaroConfig
{
    static const string CONFIG_DIR = "$profile:TakaroIntegration";
    static const string CONFIG_FILE = "$profile:TakaroIntegration/config.json";

    static ref TakaroConfigData m_Data;

    static TakaroConfigData Get()
    {
        if (!m_Data)
            Load();
        return m_Data;
    }

    static void Load()
    {
        if (!FileExist(CONFIG_DIR))
            MakeDirectory(CONFIG_DIR);

        if (FileExist(CONFIG_FILE))
        {
            m_Data = new TakaroConfigData();
            JsonFileLoader<TakaroConfigData>.JsonLoadFile(CONFIG_FILE, m_Data);
            TakaroLog.Info("Loaded config from " + CONFIG_FILE);
        }
        else
        {
            m_Data = new TakaroConfigData();
            Save();
            TakaroLog.Warn("No config found; wrote defaults to " + CONFIG_FILE + " (the sidecar at 127.0.0.1:8088).");
        }
    }

    static void Save()
    {
        if (!m_Data)
            return;
        JsonFileLoader<TakaroConfigData>.JsonSaveFile(CONFIG_FILE, m_Data);
    }

    static bool IsConfigured()
    {
        TakaroConfigData d = Get();
        if (!d) return false;
        // The sidecar holds the Takaro tokens and hands the mod its identity on register, so
        // the sidecar's URL is all the mod needs.
        if (d.TakaroApiUrl == "") return false;
        return true;
    }
}

class TakaroLog
{
    static void Info(string msg)
    {
        Print("[Takaro] " + msg);
    }

    static void Warn(string msg)
    {
        Print("[Takaro][WARN] " + msg);
    }

    static void Error(string msg)
    {
        Print("[Takaro][ERROR] " + msg);
    }

    static void Debug(string msg)
    {
        TakaroConfigData d = TakaroConfig.Get();
        if (d && d.LogVerbose)
            Print("[Takaro][DBG] " + msg);
    }
}

// The sidecar's small JSON replies: one top-level "field":"value", without a full parse (an
// unknown key must never make an older reply unreadable).
class TakaroJson
{
    static string StringField(string json, string field)
    {
        string needle = "\"" + field + "\":\"";
        int p = json.IndexOf(needle);
        if (p < 0) return "";
        p += needle.Length();
        string rest = json.Substring(p, json.Length() - p);
        int e = rest.IndexOf("\"");
        if (e < 0) return "";
        return rest.Substring(0, e);
    }
}

// Global accessor that lives in 3_Game so any layer can read/write the bridge
// reference without creating a circular include between 4_World and 5_Mission.
class TakaroBridgeAccessor
{
    private static ref Class s_BridgeRef;

    static void Set(Class bridge)
    {
        s_BridgeRef = bridge;
    }

    static Class Get()
    {
        return s_BridgeRef;
    }
}

// Persistent steam64 -> real-name cache. DayZ's identity.GetName() returns
// "Survivor" (or "Survivor (N)" when several collide) whenever the Steam/BE
// handshake fails to resolve the player's display name at connect — happens
// intermittently across sessions of the same player. Without this cache,
// "Survivor" leaks into Takaro events and overwrites the player record;
// modules then see data.player.name === "Survivor".
class TakaroNameEntry
{
    string steamId;
    string name;
}

class TakaroNameCacheData
{
    ref array<ref TakaroNameEntry> entries;

    void TakaroNameCacheData()
    {
        entries = new array<ref TakaroNameEntry>;
    }
}

class TakaroNameCache
{
    static const string CACHE_FILE = "$profile:TakaroIntegration/names.json";

    static ref map<string, string> s_Names;
    static bool s_Loaded;

    static void EnsureLoaded()
    {
        if (s_Loaded) return;
        s_Names = new map<string, string>;
        if (FileExist(CACHE_FILE))
        {
            TakaroNameCacheData data = new TakaroNameCacheData;
            JsonFileLoader<TakaroNameCacheData>.JsonLoadFile(CACHE_FILE, data);
            int count = 0;
            if (data.entries) count = data.entries.Count();
            for (int i = 0; i < count; i++)
            {
                TakaroNameEntry e = data.entries[i];
                if (e && e.steamId != "" && e.name != "")
                    s_Names.Set(e.steamId, e.name);
            }
        }
        s_Loaded = true;
    }

    static void Save()
    {
        if (!s_Names) return;
        TakaroNameCacheData data = new TakaroNameCacheData;
        for (int i = 0; i < s_Names.Count(); i++)
        {
            TakaroNameEntry e = new TakaroNameEntry;
            e.steamId = s_Names.GetKey(i);
            e.name = s_Names.GetElement(i);
            data.entries.Insert(e);
        }
        JsonFileLoader<TakaroNameCacheData>.JsonSaveFile(CACHE_FILE, data);
    }

    // DayZ default-name patterns we never want to ship to Takaro.
    static bool IsBogus(string name)
    {
        if (name == "" || name == "Survivor") return true;
        // "Survivor (2)", "Survivor (3)", ... when multiple unauthenticated
        // sessions collide.
        if (name.IndexOf("Survivor (") == 0) return true;
        return false;
    }

    // Given a steam64 and the raw name DayZ reports, return the name we
    // should send to Takaro. Real names update the on-disk cache; bogus
    // names get swapped for the cached real name when one is known.
    static string Resolve(string steam64, string raw)
    {
        EnsureLoaded();
        if (steam64 == "") return raw;

        if (!IsBogus(raw))
        {
            string current = "";
            if (s_Names.Contains(steam64)) current = s_Names.Get(steam64);
            if (current != raw)
            {
                s_Names.Set(steam64, raw);
                Save();
            }
            return raw;
        }

        if (s_Names.Contains(steam64))
            return s_Names.Get(steam64);
        return raw;
    }
}
