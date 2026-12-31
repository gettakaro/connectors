// What the lifted regions of mod/TakaroConnector.cs expect around them: the plugin's fields
// and helpers, and stand-ins for the few Rust and Oxide types they touch.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// Rust's own list as the pinned Assembly-CSharp has it: one entry per player, whatever the group.
public static class ServerUsers
{
    public enum UserGroup { None, Owner, Moderator, Banned, SkipQueue }

    public class User
    {
        public ulong steamid;
        public UserGroup group;
        public string username;
        public string notes;
        public long expiry;
    }

    private static readonly Dictionary<ulong, User> Users = new Dictionary<ulong, User>();
    public static readonly Dictionary<ulong, UserGroup> Saved = new Dictionary<ulong, UserGroup>();
    public static bool FailSave;

    public static void Remove(ulong uid) { Users.Remove(uid); }
    public static void Set(ulong uid, UserGroup group, string username, string notes, long expiry = -1L)
    {
        Users[uid] = new User { steamid = uid, group = group, username = username, notes = notes, expiry = expiry };
    }
    public static User Get(ulong uid) { return Users.TryGetValue(uid, out var user) ? user : null; }
    public static bool Is(ulong uid, UserGroup group) { return Get(uid)?.group == group; }
    public static IEnumerable<User> GetAll(UserGroup group) { return Users.Values.Where(u => u.group == group); }
    public static void Save()
    {
        if (FailSave) throw new IOException("disk full");
        Saved.Clear();
        foreach (var user in Users.Values) Saved[user.steamid] = user.group;
    }
    public static void Reset() { Users.Clear(); Saved.Clear(); FailSave = false; }
}

public class BasePlayer
{
    public string displayName = "Online";
    public readonly List<string> Kicks = new List<string>();
    public void Kick(string reason) { Kicks.Add(reason); }
}

public struct Vector3 { }

public class ServerMgr
{
    public class Persistance { public string GetPlayerName(ulong steamId) { return null; } }
    public Persistance persistance = new Persistance();
}

public static class SingletonComponent<T> where T : new()
{
    public static T Instance = new T();
}

public class OxideStub
{
    public string DataDirectory;
}

public static class Interface
{
    public static readonly OxideStub Oxide = new OxideStub();
}

internal sealed partial class Plugin
{
    private const string ConfigFileName = "TakaroConnector.json";
    public ConnectorSettings Settings { get { return _settings; } }
    private volatile ConnectorSettings _settings = new ConnectorSettings();
    private string _configPath;
    private string _configText;
    private string _configProblem;
    private ClientWebSocket _ws = null;
    private CancellationTokenSource _cts = null;
    private volatile bool _shouldReconnect = true;
    private readonly ReconnectPolicy _reconnect = new ReconnectPolicy();
    private volatile bool _connected;
    private int _generation;
    private object _pendingReconnect;
    private volatile int _protocolVersion = -1;
    private readonly EventStream _events = new EventStream(Guid.NewGuid().ToString());
    private readonly Dictionary<string, Vector3> _lastPosition = new Dictionary<string, Vector3>();
    private bool _debug = false;

    public readonly List<string> Warnings = new List<string>();
    public readonly List<string> Sent = new List<string>();
    public readonly Dictionary<ulong, BasePlayer> Online = new Dictionary<ulong, BasePlayer>();
    public int Connects;

    private void LogInfo(string message) { }
    private void LogDebug(string message) { }
    private void LogWarning(string message) { Warnings.Add(message); }
    private void LogMissingToken() { }
    private static string TokenSource(ConnectorSettings settings) { return "set"; }
    private static string EnvValue(string name) { return null; }
    private static string ReadConfigText(string path) { return File.Exists(path) ? File.ReadAllText(path) : null; }
    private string EnsureIdentity(string text, ConfigFileValues file) { return text; }
    private void StartConnection() { Connects++; Interlocked.Increment(ref _generation); }
    private void WsSend(string text) { Sent.Add(text); }

    private static string GameIdFrom(JObject args) { return args.Value<string>("gameId"); }
    private BasePlayer FindPlayerByGameId(string gameId)
    {
        return ulong.TryParse(gameId, out var id) && Online.TryGetValue(id, out var player) ? player : null;
    }
    private static JObject IdentityJson(string steamId, string name) { return new JObject { ["gameId"] = steamId, ["name"] = name }; }

    // --- What the tests drive ---

    public Plugin(string configPath) { _configPath = configPath; }

    public void LoadBans() { LoadTimedBans(); }
    public void SweepBans() { PruneExpiredBans(); }
    public void Ban(JObject args) { HandleBanPlayer(args); }
    public void Unban(string gameId) { HandleUnbanPlayer(new JObject { ["gameId"] = gameId }); }
    // As Takaro reads it off the wire.
    public JArray Bans()
    {
        return JsonConvert.DeserializeObject<JArray>(HandleListBans().ToString(Formatting.None),
            new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
    }
    public bool MayLogin(string id) { return CanUserLogin("name", id, "127.0.0.1") == null; }

    public void SaveConfig(string token, string identity, string url, bool debug = false)
    {
        File.WriteAllText(_configPath, RenderConfigText(new ConfigFileValues
        {
            RegistrationToken = token, IdentityToken = identity, WsUrl = url, Debug = debug,
        }));
        CheckConfig();
    }

    public void Event(string text) { SendGameEvent("log", new JObject { ["msg"] = text }); }
    public string StreamId { get { return _events.StreamId; } }
    public void Ack(string streamId, long upTo) { _events.Ack(streamId, upTo); }
    public void Identified(int protocol) { _connected = true; _protocolVersion = protocol; }
    // What a dropped socket does to this state before the tick starts the next connection.
    public void DropAndReconnect() { _connected = false; _protocolVersion = -1; StartConnection(); }

    public string Buffered()
    {
        return string.Join(",", _events.Pending().Select(f => (string)f["payload"]["data"]["msg"]));
    }
    public string BufferedSeqs()
    {
        return string.Join(",", _events.Pending().Select(f => (string)f["payload"]["seq"]));
    }
    public int CachedPositions { get { return _lastPosition.Count; } }
    public void CachePosition(string id) { _lastPosition[id] = new Vector3(); }
}
