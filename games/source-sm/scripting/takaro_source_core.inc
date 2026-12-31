// Takaro connector core for Source engine games on SourceMod (Left 4 Dead 2, Counter-Strike: Source).
// One plugin per game: the game's .sp defines TAKARO_GAME_ID (cvar, file and command prefix),
// TAKARO_GAME_NAME, PLUGIN_VERSION and myinfo, includes this file and implements the adapter
// functions listed in takaro_source_adapter.inc. Everything here is game-neutral: the Takaro
// WebSocket (identify, requests, v1 event stream and acks, reconnects), Steam identity, chat,
// messages, console commands, kicks and the ban ledger.
//
// Built from the Team Fortress 2 connector (games/tf2); only SourceMod core, SDKTools and the
// ProjectSky websocket and json extensions are used, no gamedata signatures.

#if defined _takaro_source_core_included
  #endinput
#endif
#define _takaro_source_core_included

#include <sourcemod>
#include <sdktools>
#include <json>
#include <websocket>

#include "takaro_source_chat.inc"
#include "takaro_source_reconnect.inc"
#include "takaro_source_positions.inc"
#include "takaro_source_adapter.inc"
#include "takaro_source_bantime.inc"

#define MAX_TOKEN_LENGTH 512
#define MAX_WS_URL_LENGTH 256
#define MAX_SERVER_NAME_LENGTH 128
#define MAX_COMMAND_POLICY_LENGTH 1024
#define MAX_TAKARO_MESSAGE_LENGTH 8192
// The game icon shipped in data/takaro_<game>_icon.png, base64-encoded for getGameIcon.
#define TAKARO_ICON_FILE "data/" ... TAKARO_PLUGIN_NAME ... "_icon.png"
#define TAKARO_ICON_MAX_BYTES 131072
char g_IconBase64[TAKARO_ICON_MAX_BYTES / 3 * 4 + 8];
char g_IconRevision[16];
int g_IconBytes = 0;
#define MAX_PLAYER_CACHE_VALUE 128
#define OUTBOX_MAX_EVENTS 512
#define OUTBOX_DATA_BYTES 4096
#define ACK_TIMEOUT_SECONDS 30.0

// takaro_<game>: the plugin, cvar, command, config and ban-ledger prefix.
#define TAKARO_PLUGIN_NAME "takaro_" ... TAKARO_GAME_ID
#define TAKARO_CVAR(%1) TAKARO_PLUGIN_NAME ... "_" ... %1
#define TAKARO_BANS_FILE "data/" ... TAKARO_PLUGIN_NAME ... "_bans.txt"
// Players online right now, so the next start can close sessions a crash or hard kill left open.
#define TAKARO_SESSIONS_FILE "data/" ... TAKARO_PLUGIN_NAME ... "_sessions.txt"

ConVar g_CvarWsUrl;
ConVar g_CvarServerName;
ConVar g_CvarIdentityToken;
ConVar g_CvarRegistrationToken;
ConVar g_CvarIncludeBots;
ConVar g_CvarReconnectMinMs;
ConVar g_CvarReconnectMaxMs;
ConVar g_CvarCommandAllowlistExact;
ConVar g_CvarCommandAllowlistPrefixes;
ConVar g_CvarShutdownEnabled;
ConVar g_CvarProtocol;
ConVar g_CvarServerChatName;
ConVar g_CvarKeepAwake;
ConVar g_CvarDebug;

// A say waiting for the game to deliver it (see ConfirmsPlayerChat); saidAt < 0 means none.
char g_PendingChatText[MAXPLAYERS + 1][512];
bool g_PendingChatTeam[MAXPLAYERS + 1];
float g_PendingChatAt[MAXPLAYERS + 1] = {-1.0, ...};

WebSocket g_WebSocket = null;
StringMap g_PlayerSteamIds = null;
StringMap g_PlayerNames = null;
StringMap g_PlayerPlatformIds = null;
StringMap g_TakaroBans = null;
StringMap g_TakaroBanAuthIds = null;
StringMap g_TakaroBanReasons = null;
StringMap g_TakaroBanExpiresAt = null;
// gameId -> name of every human whose player-connected Takaro has and whose player-disconnected it has not.
StringMap g_OpenSessions = null;
StringMap g_TakaroBanNames = null;
// The ban ledger existed at start but could not be read: it is never written, and ban, unban and
// listBans answer an error (see MarkBansUnreadable).
bool g_BansUnreadable = false;
char g_BansUnreadableCopy[PLATFORM_MAX_PATH];
StringMap g_LastSeenNames = null; // SteamID64 -> last in-game name, for bans of offline players
bool g_Connected = false;
bool g_Identified = false;

// Takaro Generic Protocol version chosen in identifyResponse (0 unless Takaro picks 1).
int g_ProtocolVersion = 0;
bool g_OfferedV1 = false;
// Version 1 event stream: every event gets the next seq of this process's stream and stays queued
// until Takaro confirms it with a cumulative eventAck, so a reconnect resends it with the same seq.
// Version 0 sends the queue once and clears it.
char g_StreamId[48];
int g_NextSeq = 1;
// The Takaro account (sha256 of ws_url, identity and registration token) the queued events and the
// open-session file belong to; empty until the first event is collected. A change drops them.
char g_EventAccount[72];
// Position samples are transient. They use a separate stream and are never replayed after reconnect.
char g_PositionStreamId[48];
int g_PositionSeq = 1;
PositionReceiptState g_PositionReceipt;
ArrayList g_OutboxSeq = null;
ArrayList g_OutboxType = null;
ArrayList g_OutboxData = null;
float g_LastAckTime = 0.0;

// Connection lifecycle (see takaro_source_reconnect.inc). Times are GetEngineTime() seconds.
int g_FailureStreak = 0;
bool g_SessionStable = false;   // identified for CONNECTION_STABLE_SECONDS
bool g_ReplacingSocket = false; // callbacks of a socket being deleted are ignored
float g_ReconnectAt = 0.0;      // > 0: a connect attempt is scheduled for this time
float g_AttemptStartedAt = 0.0;
float g_IdentifiedAt = 0.0;
float g_LastInboundAt = 0.0;
float g_LastHeartbeatAt = 0.0;
float g_LostAt = 0.0;           // when the last connection ended, 0 when none is pending
int g_LastPongCount = 0;

public void OnPluginStart()
{
  g_OutboxSeq = new ArrayList();
  g_OutboxType = new ArrayList(ByteCountToCells(32));
  g_OutboxData = new ArrayList(ByteCountToCells(OUTBOX_DATA_BYTES));
  Format(g_StreamId, sizeof(g_StreamId), "%s-%d-%d", TAKARO_GAME_ID, GetTime(), GetRandomInt(100000, 999999));

  g_CvarWsUrl = CreateConVar(TAKARO_CVAR("ws_url"), "wss://connect.takaro.io", "Takaro Generic Connector WebSocket URL.");
  g_CvarServerName = CreateConVar(TAKARO_CVAR("server_name"), TAKARO_GAME_NAME ... " Dedicated Server", "Name reported to Takaro.");
  g_CvarIdentityToken = CreateConVar(TAKARO_CVAR("identity_token"), "", "Takaro connector identity token.", FCVAR_PROTECTED);
  g_CvarRegistrationToken = CreateConVar(TAKARO_CVAR("registration_token"), "", "Takaro connector registration token.", FCVAR_PROTECTED);
  g_CvarIncludeBots = CreateConVar(TAKARO_CVAR("include_bots"), "0", "Include bots in players and events.");
  g_CvarReconnectMinMs = CreateConVar(TAKARO_CVAR("reconnect_min_ms"), "1000", "First wait in milliseconds of the backoff after consecutive failed connects (doubles per failure, plus jitter). A drop after a stable connection is always retried in 0.25-1.0 s.");
  g_CvarReconnectMaxMs = CreateConVar(TAKARO_CVAR("reconnect_max_ms"), "60000", "Cap in milliseconds of the reconnect backoff after consecutive failed connects.");
  g_CvarCommandAllowlistExact = CreateConVar(TAKARO_CVAR("command_allowlist_exact"), "status", "Semicolon-separated exact commands allowed for executeConsoleCommand.");
  g_CvarCommandAllowlistPrefixes = CreateConVar(TAKARO_CVAR("command_allowlist_prefixes"), "", "Semicolon-separated command prefixes allowed for executeConsoleCommand.");
  g_CvarShutdownEnabled = CreateConVar(TAKARO_CVAR("shutdown_enabled"), "0", "Allow Takaro shutdown to execute the quit command.");
  g_CvarProtocol = CreateConVar(TAKARO_CVAR("protocol"), "1", "Highest Takaro Generic Protocol version to offer (0 or 1).", _, true, 0.0, true, 1.0);
  g_CvarServerChatName = CreateConVar(TAKARO_CVAR("server_chat_name"), "", "Sender name for Takaro messages when Takaro sends none. Empty keeps [Takaro].");

  g_CvarKeepAwake = CreateConVar(TAKARO_CVAR("keep_awake"), "1", "Keep the server from hibernating while empty (sv_hibernate_when_empty 0). A hibernating server runs no plugin timers, so the Takaro connection would stall until a player joins.", _, true, 0.0, true, 1.0);
  g_CvarDebug = CreateConVar(TAKARO_CVAR("debug"), "0", "Log every Takaro request action and the response it got, for troubleshooting.", _, true, 0.0, true, 1.0);

  AutoExecConfig(true, TAKARO_PLUGIN_NAME);
  g_CvarWsUrl.AddChangeHook(OnWsUrlChanged);
  g_CvarIdentityToken.AddChangeHook(OnTokenChanged);
  g_CvarRegistrationToken.AddChangeHook(OnTokenChanged);
  g_CvarKeepAwake.AddChangeHook(OnKeepAwakeChanged);
  ConVar hibernate = FindConVar("sv_hibernate_when_empty");
  if (hibernate != null) {
    hibernate.AddChangeHook(OnKeepAwakeChanged);
  }
  // Left 4 Dead 2 starts hibernating before the configs run, so keep it awake from the start.
  KeepServerAwake();

  g_PlayerSteamIds = new StringMap();
  g_PlayerNames = new StringMap();
  g_PlayerPlatformIds = new StringMap();
  g_TakaroBans = new StringMap();
  g_TakaroBanAuthIds = new StringMap();
  g_TakaroBanReasons = new StringMap();
  g_TakaroBanExpiresAt = new StringMap();
  g_TakaroBanNames = new StringMap();
  g_LastSeenNames = new StringMap();
  g_OpenSessions = new StringMap();

  AddCommandListener(Command_Say, "say");
  AddCommandListener(Command_TeamSay, "say_team");
  HookUserMessage(GetUserMessageId("SayText2"), UserMsg_SayText2);
  HookEvent("player_death", Event_PlayerDeath, EventHookMode_Post);
  // A map change runs OnClientDisconnect for every client although nobody left; the game's own
  // player_disconnect event only fires when a player really leaves (quit, kick, ban, timeout).
  HookEvent("player_disconnect", Event_PlayerDisconnect, EventHookMode_Pre);
  Adapter_OnPluginStart();

  RegServerCmd(TAKARO_PLUGIN_NAME ... "_reconnect", Command_Reconnect);
  RegServerCmd(TAKARO_PLUGIN_NAME ... "_state", Command_State);

  CreateTimer(1.0, Timer_CheckEventAck, _, TIMER_REPEAT);
  CreateTimer(0.25, Timer_PlayerPositions, _, TIMER_REPEAT);
  CreateTimer(0.1, Timer_Connection, _, TIMER_REPEAT);
  CreateTimer(1.0, Timer_ExpireBans, _, TIMER_REPEAT);

  EmitLogEvent("info", TAKARO_GAME_NAME ... " Takaro connector loaded");
  LoadGameIcon();
}

public void OnConfigsExecuted()
{
  static bool bansLoaded = false;
  if (!bansLoaded) {
    bansLoaded = true;
    LoadAndApplyBans();
    // After the configs: the stale sessions belong to the account they name, if it is this one.
    CloseStaleSessions();
  }
  KeepServerAwake();
  ConnectTakaro();
}

// Left 4 Dead 2 hides sv_hibernate_when_empty (development-only) but FindConVar still reaches it.
void OnKeepAwakeChanged(ConVar convar, const char[] oldValue, const char[] newValue)
{
  KeepServerAwake();
}

void KeepServerAwake()
{
  if (!g_CvarKeepAwake.BoolValue) {
    return;
  }
  ConVar hibernate = FindConVar("sv_hibernate_when_empty");
  if (hibernate != null && hibernate.IntValue != 0) {
    hibernate.SetInt(0);
    LogMessage("[Takaro] sv_hibernate_when_empty set to 0 so the Takaro connection keeps running on an empty server");
  }
}

public void OnPluginEnd()
{
  EmitLogEvent("info", TAKARO_GAME_NAME ... " Takaro connector unloading");

  CloseTakaroSocket();

  delete g_PlayerSteamIds;
  delete g_PlayerNames;
  delete g_PlayerPlatformIds;
  delete g_TakaroBans;
  delete g_TakaroBanAuthIds;
  delete g_TakaroBanReasons;
  delete g_TakaroBanExpiresAt;
  delete g_TakaroBanNames;
  delete g_LastSeenNames;
  delete g_OpenSessions;
}

public void OnMapStart()
{
  KeepServerAwake();
  Adapter_OnMapStart();
  EmitLogEvent("info", "Map started");
}

// Runs once a real client is both in game and Steam-authorized. OnClientAuthorized alone usually fires
// while the client is still loading (not in game yet), so the connect event was never sent.
public void OnClientPostAdminCheck(int client)
{
  if (IsFakeClient(client) || !IsTakaroClient(client)) {
    return;
  }

  EmitPlayerConnected(client);
}

public void OnClientPutInServer(int client)
{
  if (!g_CvarIncludeBots.BoolValue || !IsFakeClient(client)) {
    return;
  }

  CreateTimer(0.1, Timer_EmitBotConnected, GetClientUserId(client), TIMER_FLAG_NO_MAPCHANGE);
}

public Action Timer_EmitBotConnected(Handle timer, any userid)
{
  int client = GetClientOfUserId(userid);
  if (IsTakaroClient(client)) {
    EmitPlayerConnected(client);
  }

  return Plugin_Stop;
}

void EmitPlayerConnected(int client)
{
  CacheClientIdentity(client);
  if (!CollectsPlayerData()) {
    return;
  }
  SyncEventAccount();
  if (!IsFakeClient(client)) {
    char gameId[64];
    char name[MAX_NAME_LENGTH];
    if (GetClientSteamId64(client, gameId, sizeof(gameId))) {
      GetClientName(client, name, sizeof(name));
      bool reconnect = g_OpenSessions.ContainsKey(gameId);
      g_OpenSessions.SetString(gameId, name);
      RecordSession(client);
      if (reconnect) {
        return; // back after a map change: the session never ended
      }
    }
  }
  JSONObject data = new JSONObject();
  JSONObject player = BuildPlayerObject(client);
  data.Set("player", player);
  EmitGameEvent("player-connected", data);
  delete data;
  delete player;
}

public void OnClientDisconnect(int client)
{
  g_PendingChatAt[client] = -1.0;

  char key[16];
  ClientKey(client, key, sizeof(key));

  char steamId[64];
  char platformId[80];
  char name[MAX_NAME_LENGTH];
  bool hadSteam = g_PlayerSteamIds.GetString(key, steamId, sizeof(steamId));
  bool hadPlatform = g_PlayerPlatformIds.GetString(key, platformId, sizeof(platformId));
  bool hadName = g_PlayerNames.GetString(key, name, sizeof(name));

  // Steam players: Event_PlayerDisconnect, which a map change does not fire. Bots leave and come
  // back as new bots on a map change, so theirs (and any player without a SteamID64) is sent here.
  if (hadSteam && hadPlatform && hadName && (IsFakeClient(client) || !IsSteamId64(steamId))) {
    EmitPlayerDisconnected(steamId, platformId, name);
  }

  g_PlayerSteamIds.Remove(key);
  g_PlayerNames.Remove(key);
  g_PlayerPlatformIds.Remove(key);
}

Action Command_Say(int client, const char[] command, int argc)
{
  return HandleChatCommand(client, false);
}

Action Command_TeamSay(int client, const char[] command, int argc)
{
  return HandleChatCommand(client, true);
}

Action HandleChatCommand(int client, bool teamOnly)
{
  if (!IsTakaroClient(client)) {
    return Plugin_Continue;
  }

  char text[512];
  GetCmdArgString(text, sizeof(text));
  StripQuotes(text);
  TrimString(text);

  if (text[0] == '\0') {
    return Plugin_Continue;
  }

  // Bots get no SayText2 when no human can read them; report their chat as before.
  if (IsFakeClient(client)) {
    EmitChatMessage(client, teamOnly, text);
    return Plugin_Continue;
  }

  // Report the chat only once the game delivers it: a rate-limited or plugin-blocked say never does.
  strcopy(g_PendingChatText[client], sizeof(g_PendingChatText[]), text);
  g_PendingChatTeam[client] = teamOnly;
  g_PendingChatAt[client] = GetEngineTime();
  return Plugin_Continue;
}

public Action UserMsg_SayText2(UserMsg msgId, BfRead msg, const int[] players, int playersNum, bool reliable, bool init)
{
  int author = msg.ReadByte();
  if (author <= 0 || author > MaxClients || g_PendingChatAt[author] < 0.0) {
    return Plugin_Continue;
  }

  msg.ReadByte();
  char format[64];
  msg.ReadString(format, sizeof(format));
  if (!ConfirmsPlayerChat(format, g_PendingChatAt[author], GetEngineTime())) {
    return Plugin_Continue;
  }

  // One SayText2 goes to each recipient; the first one confirms, the rest find nothing pending.
  // No events from inside a user message hook: emit on the next frame.
  DataPack pack = new DataPack();
  pack.WriteCell(GetClientUserId(author));
  pack.WriteCell(g_PendingChatTeam[author]);
  pack.WriteString(g_PendingChatText[author]);
  g_PendingChatAt[author] = -1.0;
  RequestFrame(Frame_EmitDeliveredChat, pack);
  return Plugin_Continue;
}

void Frame_EmitDeliveredChat(DataPack pack)
{
  pack.Reset();
  int client = GetClientOfUserId(pack.ReadCell());
  bool teamOnly = pack.ReadCell();
  char text[512];
  pack.ReadString(text, sizeof(text));
  delete pack;

  if (IsTakaroClient(client)) {
    EmitChatMessage(client, teamOnly, text);
  }
}

void EmitChatMessage(int client, bool teamOnly, const char[] text)
{
  JSONObject player = BuildPlayerObject(client);
  JSONObject data = new JSONObject();
  data.Set("player", player);
  if (teamOnly) {
    data.SetString("channel", "team");
  } else {
    data.SetString("channel", "global");
  }
  data.SetString("msg", text);
  if (g_ProtocolVersion == 1 && IsValidEntity(client)) {
    JSONObject position = CurrentPlayerPosition(client);
    data.Set("position", position);
    delete position;
  }
  EmitGameEvent("chat-message", data);
  delete data;
  delete player;
}

void Event_PlayerDeath(Event event, const char[] name, bool dontBroadcast)
{
  int victim = GetClientOfUserId(event.GetInt("userid"));
  int attacker = GetClientOfUserId(event.GetInt("attacker"));

  // Non-player deaths (Left 4 Dead 2 common infected, the Witch) arrive with userid 0; the
  // adapter reports those from the game's own events.
  if (victim <= 0 || !IsClientInGame(victim)) {
    return;
  }

  if (!IsTakaroClient(victim)) {
    // A bot the connector does not report as a player (takaro_<game>_include_bots 0) is an
    // AI-controlled character: a player killing it killed an entity.
    if (IsFakeClient(victim) && attacker != victim && IsTakaroClient(attacker) && !IsFakeClient(attacker)) {
      char entity[128];
      Adapter_BotEntityName(victim, entity, sizeof(entity));
      if (entity[0] == '\0') {
        return;
      }
      char weaponCode[128];
      event.GetString("weapon", weaponCode, sizeof(weaponCode));
      char weapon[128];
      Adapter_KillWeaponName(attacker, weaponCode, weapon, sizeof(weapon));
      char victimName[MAX_NAME_LENGTH];
      GetClientName(victim, victimName, sizeof(victimName));
      char detail[160];
      Format(detail, sizeof(detail), "bot %s", victimName);
      EmitEntityKilled(attacker, entity, weapon, weaponCode, detail);
    }
    return;
  }

  JSONObject data = new JSONObject();
  JSONObject victimPlayer = BuildPlayerObject(victim);
  data.Set("player", victimPlayer);
  delete victimPlayer;

  // A suicide (kill command, team change, fall) is not a kill: no attacker.
  if (attacker != victim && IsTakaroClient(attacker)) {
    JSONObject attackerPlayer = BuildPlayerObject(attacker);
    data.Set("attacker", attackerPlayer);
    delete attackerPlayer;
  } else {
    data.SetNull("attacker");
  }

  float origin[3];
  GetClientAbsOrigin(victim, origin);
  JSONObject position = new JSONObject();
  position.SetFloat("x", origin[0]);
  position.SetFloat("y", origin[1]);
  position.SetFloat("z", origin[2]);
  data.Set("position", position);
  delete position;

  EmitGameEvent("player-death", data);
  delete data;
}

// entity-killed with the display names of the entity and the weapon. Takaro refuses unknown event
// fields, so the game's own codes travel only in msg.
void EmitEntityKilled(int attacker, const char[] entity, const char[] weapon, const char[] weaponCode, const char[] detail)
{
  JSONObject data = new JSONObject();
  JSONObject player = BuildPlayerObject(attacker);
  data.Set("player", player);
  delete player;

  data.SetString("entity", entity);
  data.SetString("weapon", weapon);

  char msg[512];
  if (weaponCode[0] != '\0' && !StrEqual(weaponCode, weapon)) {
    Format(msg, sizeof(msg), "Killed %s (%s) with %s (%s)", entity, detail, weapon, weaponCode);
  } else {
    Format(msg, sizeof(msg), "Killed %s (%s) with %s", entity, detail, weapon);
  }
  data.SetString("msg", msg);

  EmitGameEvent("entity-killed", data);
  delete data;
}

Action Command_Reconnect(int args)
{
  g_FailureStreak = 0;
  ConnectTakaro();
  return Plugin_Handled;
}

Action Command_State(int args)
{
  float now = GetEngineTime();
  PrintToServer("[Takaro] connected=%d identified=%d stable=%d streak=%d reconnectIn=%.2f inboundAge=%.1f ws=%x",
    g_Connected, g_Identified, g_SessionStable, g_FailureStreak,
    g_ReconnectAt > 0.0 ? g_ReconnectAt - now : -1.0, now - g_LastInboundAt, g_WebSocket);
  return Plugin_Handled;
}

// Deletes the current socket. Its callbacks still run during the delete and are ignored.
void CloseTakaroSocket()
{
  if (g_WebSocket == null) {
    return;
  }
  g_ReplacingSocket = true;
  if (g_WebSocket.Connected) {
    g_WebSocket.Disconnect();
  }
  delete g_WebSocket;
  g_WebSocket = null;
  g_ReplacingSocket = false;
}

// The current connection ended (closed, failed, timed out or found dead): schedule the next attempt.
void HandleConnectionLost(const char[] reason)
{
  if (g_ReconnectAt > 0.0) {
    return;
  }
  bool wasIdentified = g_Identified;
  bool wasStable = g_SessionStable;
  g_Connected = false;
  g_Identified = false;
  g_SessionStable = false;

  g_FailureStreak = NextFailureStreak(g_FailureStreak, wasStable);
  int delayMs = ReconnectDelayMs(g_FailureStreak, g_CvarReconnectMinMs.IntValue, g_CvarReconnectMaxMs.IntValue,
    GetRandomInt(0, 1000));
  float now = GetEngineTime();
  if (g_LostAt <= 0.0) {
    g_LostAt = now;
  }
  g_ReconnectAt = now + float(delayMs) / 1000.0;
  LogMessage("[Takaro] Takaro connection lost (%s; identified=%d stable=%d failureStreak=%d); reconnecting in %d ms",
    reason, wasIdentified, wasStable, g_FailureStreak, delayMs);
}

// Closes a socket that is open but useless (dead link, no identify) and schedules the reconnect.
void DropConnection(const char[] reason)
{
  LogMessage("[Takaro] Dropping the Takaro connection: %s", reason);
  HandleConnectionLost(reason);
  CloseTakaroSocket();
}

Action Timer_Connection(Handle timer)
{
  float now = GetEngineTime();
  if (g_ReconnectAt > 0.0) {
    if (now >= g_ReconnectAt) {
      ConnectTakaro();
    }
    return Plugin_Continue;
  }
  if (g_WebSocket == null) {
    return Plugin_Continue;
  }

  if (!g_WebSocket.Connected) {
    // Normally the close or error callback reports this first; this is the backstop.
    if (g_WebSocket.ReadyState == CLOSED && now - g_AttemptStartedAt > 2.0) {
      HandleConnectionLost(g_Connected ? "socket closed" : "connect failed");
    } else if (now - g_AttemptStartedAt > CONNECT_DEADLINE_SECONDS) {
      DropConnection("connect timed out");
    }
    return Plugin_Continue;
  }

  int pongs = g_WebSocket.PongsReceived;
  if (pongs != g_LastPongCount) {
    g_LastPongCount = pongs;
    g_LastInboundAt = now;
  }

  if (!g_Identified) {
    if (now - g_AttemptStartedAt > IDENTIFY_DEADLINE_SECONDS) {
      DropConnection("no accepted identifyResponse in time");
    }
    return Plugin_Continue;
  }

  if (!g_SessionStable && now - g_IdentifiedAt >= CONNECTION_STABLE_SECONDS) {
    g_SessionStable = true;
    if (g_FailureStreak != 0) {
      LogMessage("[Takaro] Takaro connection stable; reconnect backoff reset (was failureStreak=%d)", g_FailureStreak);
    }
    g_FailureStreak = 0;
  }

  if (now - g_LastInboundAt > INBOUND_TIMEOUT_SECONDS) {
    char reason[96];
    Format(reason, sizeof(reason), "no inbound traffic for %.1f s", now - g_LastInboundAt);
    DropConnection(reason);
    return Plugin_Continue;
  }

  if (now - g_LastHeartbeatAt >= HEARTBEAT_INTERVAL_SECONDS) {
    g_LastHeartbeatAt = now;
    g_WebSocket.WriteString("{\"type\":\"ping\"}");
  }
  return Plugin_Continue;
}

// A new URL applies at once, and an empty URL that is set later starts the connector.
void OnWsUrlChanged(ConVar convar, const char[] oldValue, const char[] newValue)
{
  if (!StrEqual(oldValue, newValue)) {
    g_FailureStreak = 0;
    ConnectTakaro();
  }
}

// New tokens apply at once and drop what was queued for the old account.
void OnTokenChanged(ConVar convar, const char[] oldValue, const char[] newValue)
{
  if (StrEqual(oldValue, newValue)) {
    return;
  }
  SyncEventAccount();
  if (g_WebSocket != null || g_ReconnectAt > 0.0) {
    g_FailureStreak = 0;
    ConnectTakaro();
  }
}

// Player data is only collected once the server has a registration token: before that it belongs to no
// Takaro account.
bool CollectsPlayerData()
{
  char token[MAX_TOKEN_LENGTH];
  g_CvarRegistrationToken.GetString(token, sizeof(token));
  TrimString(token);
  return token[0] != '\0';
}

void CurrentEventAccount(char[] account, int maxlen)
{
  char url[MAX_WS_URL_LENGTH];
  char identityToken[MAX_TOKEN_LENGTH];
  char registrationToken[MAX_TOKEN_LENGTH];
  g_CvarWsUrl.GetString(url, sizeof(url));
  TrimString(url);
  g_CvarIdentityToken.GetString(identityToken, sizeof(identityToken));
  g_CvarRegistrationToken.GetString(registrationToken, sizeof(registrationToken));
  char text[MAX_WS_URL_LENGTH + MAX_TOKEN_LENGTH * 2 + 4];
  int length = FormatEx(text, sizeof(text), "%s\n%s\n%s", url, identityToken, registrationToken);
  int[] bytes = new int[length + 1];
  for (int i = 0; i < length; i++) {
    bytes[i] = text[i] & 0xFF;
  }
  int digest[8];
  Sha256(bytes, length, digest);
  FormatEx(account, maxlen, "%08x%08x%08x%08x%08x%08x%08x%08x",
    digest[0], digest[1], digest[2], digest[3], digest[4], digest[5], digest[6], digest[7]);
}

// When the ws_url, identity or registration token changed since events were queued, those events and the
// open sessions belong to the old account: they are dropped and a new event stream starts. A reconnect to
// the same account keeps them.
void SyncEventAccount()
{
  char account[72];
  CurrentEventAccount(account, sizeof(account));
  if (StrEqual(account, g_EventAccount)) {
    return;
  }
  if (g_EventAccount[0] != '\0') {
    int dropped = g_OutboxSeq.Length;
    g_OutboxSeq.Clear();
    g_OutboxType.Clear();
    g_OutboxData.Clear();
    Format(g_StreamId, sizeof(g_StreamId), "%s-%d-%d", TAKARO_GAME_ID, GetTime(), GetRandomInt(100000, 999999));
    g_NextSeq = 1;
    g_OpenSessions.Clear();
    char path[PLATFORM_MAX_PATH];
    BuildPath(Path_SM, path, sizeof(path), TAKARO_SESSIONS_FILE);
    KeyValues kv = new KeyValues("sessions");
    kv.SetString("account", account);
    kv.ExportToFile(path);
    delete kv;
    LogMessage("[Takaro] Takaro connection settings changed: %d queued event(s) and the open sessions of the previous account dropped", dropped);
  }
  strcopy(g_EventAccount, sizeof(g_EventAccount), account);
}

void ConnectTakaro()
{
  SyncEventAccount();
  g_ReconnectAt = 0.0;
  CloseTakaroSocket();
  g_Connected = false;
  g_Identified = false;
  g_SessionStable = false;

  char url[MAX_WS_URL_LENGTH];
  g_CvarWsUrl.GetString(url, sizeof(url));
  TrimString(url);
  if (url[0] == '\0') {
    EmitLogEvent("error", "takaro_" ... TAKARO_GAME_ID ... "_ws_url is empty; connector will not start");
    return;
  }

  float now = GetEngineTime();
  g_AttemptStartedAt = now;
  g_LastInboundAt = now;
  g_LastHeartbeatAt = now;
  g_LastPongCount = 0;

  g_WebSocket = new WebSocket(url, WebSocket_JSON);
  g_WebSocket.SetOpenCallback(OnTakaroOpen);
  g_WebSocket.SetMessageCallback(OnTakaroMessage);
  g_WebSocket.SetCloseCallback(OnTakaroClose);
  g_WebSocket.SetErrorCallback(OnTakaroError);
  // Reconnects are scheduled by the plugin (HandleConnectionLost), never by the extension.
  g_WebSocket.AutoReconnect = false;
  g_WebSocket.PingInterval = 10;
  // Closing a dead link waits for the close handshake on the game thread: keep that short.
  g_WebSocket.CloseTimeout = 1;
  g_WebSocket.Connect();

  EmitLogEvent("info", "Connecting to Takaro WebSocket");
}

void OnTakaroOpen(WebSocket ws)
{
  if (ws != g_WebSocket || g_ReplacingSocket) {
    return;
  }
  g_Connected = true;
  g_LastInboundAt = GetEngineTime();
  g_ProtocolVersion = 0;
  PrintToServer("[Takaro] [info] Takaro WebSocket connected");
  SendIdentify();
}

void OnTakaroClose(WebSocket ws, int code, const char[] reason)
{
  if (ws != g_WebSocket || g_ReplacingSocket) {
    return;
  }
  LogMessage("[Takaro] Takaro WebSocket closed: code=%d reason=%s", code, reason);
  EmitLogEvent("warn", "Takaro WebSocket closed");
  char lost[160];
  Format(lost, sizeof(lost), "closed with code %d", code);
  HandleConnectionLost(lost);
}

void OnTakaroError(WebSocket ws, const char[] errMsg)
{
  if (ws != g_WebSocket || g_ReplacingSocket) {
    return;
  }
  EmitLogEvent("error", errMsg);
  if (!ws.Connected) {
    HandleConnectionLost(errMsg);
  }
}

void OnTakaroMessage(WebSocket ws, const JSON message, int wireSize)
{
  if (ws != g_WebSocket || g_ReplacingSocket) {
    return;
  }
  g_LastInboundAt = GetEngineTime();

  char type[64];
  if (!message.PtrTryGetString("/type", type, sizeof(type))) {
    SendErrorResponse("", "malformed-message", "Incoming message is missing type");
    return;
  }

  if (StrEqual(type, "ping", false)) {
    SendPong(message);
    return;
  }

  // Answer to the plugin's heartbeat; arriving at all is what counts.
  if (StrEqual(type, "pong", false)) {
    return;
  }

  if (StrEqual(type, "connected", false)) {
    PrintToServer("[Takaro] [info] Takaro WebSocket acknowledged");
    return;
  }

  if (StrEqual(type, "identifyResponse", false)) {
    char gameServerId[128];
    if (message.PtrTryGetString("/payload/gameServerId", gameServerId, sizeof(gameServerId))) {
      if (!g_Identified) {
        g_Identified = true;
        // An older Takaro sends no protocolVersion: that is version 0.
        int version = 0;
        if (message.PtrTryGetInt("/payload/protocolVersion", version) && version == 1 && g_OfferedV1) {
          g_ProtocolVersion = 1;
        } else {
          g_ProtocolVersion = 0;
        }
        float now = GetEngineTime();
        g_LastAckTime = now;
        Format(g_PositionStreamId, sizeof(g_PositionStreamId), "%s-pos-%d-%d", TAKARO_GAME_ID, GetTime(), GetRandomInt(100000, 999999));
        g_PositionSeq = 1;
        g_PositionReceipt.Reset(now);
        g_IdentifiedAt = now;
        if (g_LostAt > 0.0) {
          LogMessage("[Takaro] Takaro identity accepted: gameServerId=%s protocol=%d, %.2f s after the connection was lost (%d event(s) queued)",
            gameServerId, g_ProtocolVersion, now - g_LostAt, g_OutboxSeq.Length);
          g_LostAt = 0.0;
        } else {
          LogMessage("[Takaro] Takaro identity accepted: gameServerId=%s protocol=%d", gameServerId, g_ProtocolVersion);
        }
        FlushOutbox();
      }
      return;
    }

    char identifyError[256];
    if (message.PtrTryGetString("/payload/error/message", identifyError, sizeof(identifyError))
      || message.PtrTryGetString("/payload/error", identifyError, sizeof(identifyError))
      || message.PtrTryGetString("/payload/message", identifyError, sizeof(identifyError))) {
      PrintToServer("[Takaro] [error] Takaro identify failed: %s", identifyError);
      return;
    }

    EmitLogEvent("error", "Takaro identifyResponse did not include gameServerId");
    return;
  }

  if (StrEqual(type, "request", false)) {
    HandleTakaroRequest(message);
    return;
  }

  if (StrEqual(type, "eventAck", false)) {
    HandleEventAck(message);
    return;
  }

  if (StrEqual(type, "error", false)) {
    char takaroError[256];
    if (message.PtrTryGetString("/payload/message", takaroError, sizeof(takaroError))
      || message.PtrTryGetString("/message", takaroError, sizeof(takaroError))
      || message.PtrTryGetString("/payload/error/message", takaroError, sizeof(takaroError))) {
      PrintToServer("[Takaro] [error] Takaro returned an error message: %s", takaroError);
    } else {
      PrintToServer("[Takaro] [error] Takaro returned an error message");
    }
    return;
  }
}

void SendIdentify()
{
  JSONObject message = new JSONObject();
  message.SetString("type", "identify");

  JSONObject data = new JSONObject();

  char serverName[MAX_SERVER_NAME_LENGTH];
  g_CvarServerName.GetString(serverName, sizeof(serverName));
  data.SetString("name", serverName);

  char identityToken[MAX_TOKEN_LENGTH];
  char registrationToken[MAX_TOKEN_LENGTH];
  g_CvarIdentityToken.GetString(identityToken, sizeof(identityToken));
  g_CvarRegistrationToken.GetString(registrationToken, sizeof(registrationToken));

  data.SetString("identityToken", identityToken);
  data.SetString("registrationToken", registrationToken);

  // Game Profile: Takaro shows the game instead of "Generic".
  data.SetString("game", TAKARO_GAME_ID);
  JSONObject connector = new JSONObject();
  connector.SetString("name", "takaro-" ... TAKARO_GAME_ID);
  connector.SetString("version", PLUGIN_VERSION);
  data.Set("connector", connector);
  delete connector;

  g_OfferedV1 = g_CvarProtocol.IntValue >= 1;
  if (g_OfferedV1) {
    JSONArray versions = new JSONArray();
    versions.PushInt(0);
    versions.PushInt(1);
    data.Set("protocolVersions", versions);
    delete versions;

    JSONArray capabilities = BuildCapabilityManifest();
    data.Set("capabilities", capabilities);
    delete capabilities;
  }

  message.Set("payload", data);
  SendJson(message);
  delete message;
  delete data;
}

// Capability Manifest: only live-supported actions and events. Fallback answers (map tiles) are not
// declared, so Takaro does not rely on them. Shutdown is declared only when its cvar allows it.
JSONArray BuildCapabilityManifest()
{
  static const char names[][] = {
    "players.list", "players.get", "players.location", "players.inventory", "players.teleport",
    "items.list", "items.give", "entities.list", "locations.list", "chat.send", "console.execute",
    "moderation.kick", "moderation.ban", "moderation.unban", "moderation.listBans",
    "events.player-connected", "events.player-disconnected", "events.chat-message",
    "events.player-death", "events.entity-killed", "events.log"
  };

  JSONArray capabilities = new JSONArray();
  for (int i = 0; i < sizeof(names); i++) {
    JSONObject capability = new JSONObject();
    capability.SetString("name", names[i]);
    capabilities.Push(capability);
    delete capability;
  }
  JSONObject positions = new JSONObject();
  positions.SetString("name", "events.player-positions");
  JSONObject parameters = new JSONObject();
  parameters.SetInt("intervalSeconds", 3);
  positions.Set("parameters", parameters);
  capabilities.Push(positions);
  delete parameters;
  delete positions;
  JSONObject profile = new JSONObject();
  profile.SetString("name", "game.profile");
  JSONObject profileParameters = new JSONObject();
  profileParameters.SetString("name", TAKARO_GAME_NAME);
  char gameVersion[33];
  if (ReadGameVersion(gameVersion, sizeof(gameVersion))) {
    profileParameters.SetString("version", gameVersion);
  }
  if (g_IconBytes > 0) {
    JSONObject icon = new JSONObject();
    icon.SetString("revision", g_IconRevision);
    icon.SetInt("size", g_IconBytes);
    profileParameters.Set("icon", icon);
    delete icon;
  }
  profile.Set("parameters", profileParameters);
  capabilities.Push(profile);
  delete profileParameters;
  delete profile;
  if (g_CvarShutdownEnabled.BoolValue) {
    JSONObject capability = new JSONObject();
    capability.SetString("name", "server.shutdown");
    capabilities.Push(capability);
    delete capability;
  }
  return capabilities;
}

// PatchVersion from the game's steam.inf (for example 2.2.4.3), the version players see in the console.
bool ReadGameVersion(char[] version, int maxlen)
{
  version[0] = '\0';
  File file = OpenFile("steam.inf", "r", true, "MOD");
  if (file == null) {
    return false;
  }
  char line[128];
  while (file.ReadLine(line, sizeof(line))) {
    TrimString(line);
    if (StrContains(line, "PatchVersion=", false) == 0) {
      strcopy(version, maxlen, line[13]);
      TrimString(version);
      break;
    }
  }
  delete file;
  return version[0] != '\0';
}

void SendPong(const JSON ping)
{
  JSONObject pong = new JSONObject();
  pong.SetString("type", "pong");

  char requestId[128];
  if (ping.PtrTryGetString("/requestId", requestId, sizeof(requestId))) {
    pong.SetString("requestId", requestId);
  }

  SendJson(pong);
  delete pong;
}

void HandleTakaroRequest(const JSON request)
{
  char requestId[128];
  if (!request.PtrTryGetString("/requestId", requestId, sizeof(requestId))) {
    requestId[0] = '\0';
  }

  char action[96];
  if (!request.PtrTryGetString("/action", action, sizeof(action))) {
    request.PtrTryGetString("/payload/action", action, sizeof(action));
  }

  if (g_CvarDebug != null && g_CvarDebug.BoolValue) {
    LogJsonDebug("request", requestId, action, request);
  }

  if (action[0] == '\0') {
    SendErrorResponse(requestId, "missing-action", "Request has no action");
    return;
  }

  if (StrEqual(action, "testReachability")) {
    RespondSuccess(requestId, HandleTestReachability());
  } else if (StrEqual(action, "getGameIcon")) {
    HandleGetGameIcon(requestId);
  } else if (StrEqual(action, "getPlayers")) {
    RespondSuccess(requestId, HandleGetPlayers());
  } else if (StrEqual(action, "getPlayer")) {
    HandleGetPlayer(requestId, request);
  } else if (StrEqual(action, "sendMessage")) {
    HandleSendMessage(requestId, request);
  } else if (StrEqual(action, "executeConsoleCommand")) {
    HandleExecuteConsoleCommand(requestId, request);
  } else if (StrEqual(action, "getPlayerLocation")) {
    HandleGetPlayerLocation(requestId, request);
  } else if (StrEqual(action, "teleportPlayer")) {
    HandleTeleportPlayer(requestId, request);
  } else if (StrEqual(action, "kickPlayer")) {
    HandleKickPlayer(requestId, request);
  } else if (StrEqual(action, "banPlayer")) {
    HandleBanPlayer(requestId, request);
  } else if (StrEqual(action, "unbanPlayer")) {
    HandleUnbanPlayer(requestId, request);
  } else if (StrEqual(action, "listBans")) {
    if (g_BansUnreadable) {
      RespondBansUnreadable(requestId);
    } else {
      RespondSuccess(requestId, HandleListBans());
    }
  } else if (StrEqual(action, "shutdown")) {
    HandleShutdown(requestId);
  } else if (StrEqual(action, "getPlayerInventory")) {
    HandleGetPlayerInventory(requestId, request);
  } else if (StrEqual(action, "listItems")) {
    RespondSuccess(requestId, HandleListItems());
  } else if (StrEqual(action, "listEntities")) {
    RespondSuccess(requestId, HandleListEntities());
  } else if (StrEqual(action, "listLocations")) {
    RespondSuccess(requestId, HandleListLocations());
  } else if (StrEqual(action, "getMapInfo")) {
    RespondSuccess(requestId, HandleGetMapInfo());
  } else if (StrEqual(action, "getMapTile")) {
    RespondString(requestId, "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAFgwJ/lP8X2wAAAABJRU5ErkJggg==");
  } else if (StrEqual(action, "giveItem")) {
    HandleGiveItem(requestId, request);
  } else {
    SendErrorResponse(requestId, "unknown-action", "Unknown Takaro action");
  }
}

JSONObject HandleTestReachability()
{
  JSONObject result = new JSONObject();
  result.SetBool("connectable", true);
  result.SetNull("reason");
  result.SetString("connector", TAKARO_PLUGIN_NAME);
  result.SetString("version", PLUGIN_VERSION);
  result.SetBool("websocketConnected", g_Connected);
  result.SetBool("identified", g_Identified);
  result.SetInt("maxPlayers", MaxClients);
  result.SetInt("onlinePlayers", CountTakaroClients());
  result.SetBool("includeBots", g_CvarIncludeBots.BoolValue);
  result.SetBool("shutdownEnabled", g_CvarShutdownEnabled.BoolValue);

  char map[128];
  GetCurrentMap(map, sizeof(map));
  result.SetString("map", map);

  JSONObject extensions = new JSONObject();
  extensions.SetString("websocket", "required: ProjectSky sm-ext-websocket");
  extensions.SetString("json", "required: ProjectSky sm-ext-json");
  result.Set("extensions", extensions);
  delete extensions;

  return result;
}

JSONArray HandleGetPlayers()
{
  JSONArray players = new JSONArray();

  for (int client = 1; client <= MaxClients; client++) {
    if (!IsTakaroClient(client)) {
      continue;
    }

    JSONObject player = BuildPlayerObject(client);
    players.Push(player);
    delete player;
  }

  return players;
}

void HandleGetPlayer(const char[] requestId, const JSON request)
{
  int client = ResolveClientFromRequest(request);
  if (client == 0) {
    SendErrorResponse(requestId, "player-not-found", "No online player matched the supplied identifier");
    return;
  }

  RespondSuccess(requestId, BuildPlayerObject(client));
}

void HandleSendMessage(const char[] requestId, const JSON request)
{
  char message[512];
  if (!ExtractStringArg(request, "message", message, sizeof(message))) {
    SendErrorResponse(requestId, "invalid-args", "sendMessage requires message");
    return;
  }

  char senderNameOverride[MAX_SERVER_CHAT_NAME_LENGTH];
  ExtractSenderNameOverride(request, senderNameOverride, sizeof(senderNameOverride));
  char configuredName[MAX_SERVER_CHAT_NAME_LENGTH];
  g_CvarServerChatName.GetString(configuredName, sizeof(configuredName));
  char senderName[MAX_SERVER_CHAT_NAME_LENGTH];
  ResolveServerChatName(senderNameOverride, configuredName, senderName, sizeof(senderName));
  char line[640];
  FormatServerChatMessage(senderName, message, line, sizeof(line));

  int recipient = ResolveRecipientFromRequest(request);
  if (recipient < 0) {
    // A private message to a player who is not online is refused, never broadcast.
    SendErrorResponse(requestId, "player-not-found", "The sendMessage recipient is not an online player");
    return;
  }
  if (recipient > 0) {
    PrintToChat(recipient, "%s", line);
  } else {
    PrintToChatAll("%s", line);
  }

  RespondNull(requestId);
}

void HandleExecuteConsoleCommand(const char[] requestId, const JSON request)
{
  char command[512];
  if (!ExtractStringArg(request, "command", command, sizeof(command))) {
    SendErrorResponse(requestId, "invalid-args", "executeConsoleCommand requires command");
    return;
  }

  TrimString(command);
  if (!IsCommandAllowed(command)) {
    SendErrorResponse(requestId, "command-not-allowed", "Command is not in the takaro_" ... TAKARO_GAME_ID ... "_command_allowlist cvars");
    return;
  }

  // ServerCommandEx runs the command now and returns what it printed to the console.
  char output[4096];
  ServerCommandEx(output, sizeof(output), "%s", command);
  TrimString(output);

  JSONObject result = new JSONObject();
  result.SetBool("success", true);
  result.SetString("rawResult", output);
  result.SetNull("errorMessage");
  RespondSuccess(requestId, result);
}

void HandleGetPlayerLocation(const char[] requestId, const JSON request)
{
  int client = ResolveClientFromRequest(request);
  // Version 1: a player without a position (offline or dead) answers null.
  if (g_ProtocolVersion == 1 && (client == 0 || !IsPlayerAlive(client))) {
    RespondNull(requestId);
    return;
  }
  if (client == 0) {
    SendErrorResponse(requestId, "player-not-found", "No online player matched the supplied identifier");
    return;
  }

  float origin[3];
  if (IsPlayerAlive(client)) {
    GetClientAbsOrigin(client, origin);
  } else {
    origin[0] = 0.0;
    origin[1] = 0.0;
    origin[2] = 0.0;
  }

  JSONObject location = new JSONObject();
  location.SetInt("x", RoundToNearest(origin[0]));
  location.SetInt("y", RoundToNearest(origin[1]));
  location.SetInt("z", RoundToNearest(origin[2]));
  // Same dimension as listLocations: the current map.
  char map[PLATFORM_MAX_PATH];
  GetCurrentMap(map, sizeof(map));
  location.SetString("dimension", map);
  RespondSuccess(requestId, location);
}

void HandleGetPlayerInventory(const char[] requestId, const JSON request)
{
  int client = ResolveClientFromRequest(request);
  if (client == 0) {
    SendErrorResponse(requestId, "player-not-found", "No online player matched the supplied identifier");
    return;
  }

  JSONArray inventory = new JSONArray();
  if (IsPlayerAlive(client)) {
    Adapter_GetInventory(client, inventory);
  }
  RespondSuccess(requestId, inventory);
}

// giveItem { gameId | player, item, amount, quality }: the adapter creates the item for the player.
void HandleGiveItem(const char[] requestId, const JSON request)
{
  int client = ResolveClientFromRequest(request);
  if (client == 0) {
    SendErrorResponse(requestId, "player-not-found", "No online player matched the supplied identifier");
    return;
  }

  char code[128];
  if (!ExtractStringArg(request, "item", code, sizeof(code)) && !ExtractStringArg(request, "code", code, sizeof(code))
    && !ExtractStringArg(request, "name", code, sizeof(code))) {
    SendErrorResponse(requestId, "invalid-args", "giveItem requires item");
    return;
  }
  TrimString(code);

  int amount = 1;
  if (!ExtractIntArg(request, "amount", amount)) {
    amount = 1;
  }
  if (amount < 1) {
    SendErrorResponse(requestId, "invalid-args", "giveItem amount must be at least 1");
    return;
  }
  if (!IsPlayerAlive(client)) {
    SendErrorResponse(requestId, "game-error", "The player is dead; items can be given to living players only");
    return;
  }

  char error[256];
  if (!Adapter_GiveItem(client, code, amount, error, sizeof(error))) {
    SendErrorResponse(requestId, StrContains(error, "unknown item") == 0 ? "invalid-args" : "game-error", error);
    return;
  }

  char name[MAX_NAME_LENGTH];
  GetClientName(client, name, sizeof(name));
  char line[300];
  Format(line, sizeof(line), "Gave %d x %s to %s", amount, code, name);
  EmitLogEvent("info", line);
  RespondNull(requestId);
}

JSONArray HandleListItems()
{
  JSONArray items = new JSONArray();
  Adapter_ListItems(items);
  return items;
}

JSONArray HandleListEntities()
{
  JSONArray entities = new JSONArray();
  Adapter_ListEntities(entities);
  return entities;
}

JSONArray HandleListLocations()
{
  JSONArray locations = new JSONArray();
  char map[128];
  GetCurrentMap(map, sizeof(map));
  Adapter_ListLocations(locations, map);
  return locations;
}

void StringToLower(char[] text)
{
  for (int i = 0; text[i] != '\0'; i++) {
    text[i] = CharToLower(text[i]);
  }
}

JSONObject HandleGetMapInfo()
{
  JSONObject info = new JSONObject();
  info.SetBool("enabled", false);
  info.SetInt("mapBlockSize", 0);
  info.SetInt("maxZoom", 0);
  info.SetInt("mapSizeX", 0);
  info.SetInt("mapSizeY", 0);
  info.SetInt("mapSizeZ", 0);
  return info;
}

void HandleBanPlayer(const char[] requestId, const JSON request)
{
  if (g_BansUnreadable) {
    RespondBansUnreadable(requestId);
    return;
  }
  char identity[64];
  int client = 0;
  if (!ExtractBanIdentity(request, identity, sizeof(identity), client)) {
    SendErrorResponse(requestId, "invalid-args", "banPlayer requires a real SteamID64 identity; SOURCE_*/BOT_* fallback ids are not safe to ban.");
    return;
  }

  char reason[256];
  if (!ExtractStringArg(request, "reason", reason, sizeof(reason))) {
    strcopy(reason, sizeof(reason), "Banned by Takaro");
  }

  char expiresAt[64];
  int minutes = ExtractBanMinutes(request, expiresAt, sizeof(expiresAt));
  if (minutes < 0) {
    char message[192];
    Format(message, sizeof(message), "banPlayer expiresAt must be a future ISO 8601 UTC time, for example 2031-12-31T23:59:59Z (got \"%s\").", expiresAt);
    SendErrorResponse(requestId, "invalid-args", message);
    return;
  }

  char authId[64];
  if (!SteamId64ToSteam2(identity, authId, sizeof(authId))) {
    SendErrorResponse(requestId, "invalid-args", "banPlayer could not convert SteamID64 to Source engine Steam2 auth format.");
    return;
  }

  // Also drops a matching client that is still loading (not in game yet, so not resolved above).
  char name[MAX_NAME_LENGTH];
  name[0] = '\0';
  int connected = FindConnectedClientBySteamId64(identity);
  if (connected > 0) {
    GetClientName(connected, name, sizeof(name));
  }

  // listBans must report the player's real name: Takaro's ban sync renames the profile to it.
  if (name[0] == '\0' && !g_LastSeenNames.GetString(identity, name, sizeof(name))
    && !ExtractStringArg(request, "player/name", name, sizeof(name))) {
    strcopy(name, sizeof(name), identity);
  }

  // The ledger is written first: a ban that cannot be stored would be gone after a restart, so it is
  // not made and Takaro gets an error.
  char oldAuthId[64], oldReason[256], oldExpiresAt[64], oldName[MAX_NAME_LENGTH];
  bool hadBan = g_TakaroBans.ContainsKey(identity);
  g_TakaroBanAuthIds.GetString(identity, oldAuthId, sizeof(oldAuthId));
  g_TakaroBanReasons.GetString(identity, oldReason, sizeof(oldReason));
  g_TakaroBanExpiresAt.GetString(identity, oldExpiresAt, sizeof(oldExpiresAt));
  g_TakaroBanNames.GetString(identity, oldName, sizeof(oldName));
  g_TakaroBans.SetString(identity, identity);
  g_TakaroBanAuthIds.SetString(identity, authId);
  g_TakaroBanReasons.SetString(identity, reason);
  g_TakaroBanExpiresAt.SetString(identity, expiresAt);
  g_TakaroBanNames.SetString(identity, name);
  if (!SaveBans()) {
    ForgetTakaroBan(identity);
    if (hadBan) {
      g_TakaroBans.SetString(identity, identity);
      g_TakaroBanAuthIds.SetString(identity, oldAuthId);
      g_TakaroBanReasons.SetString(identity, oldReason);
      g_TakaroBanExpiresAt.SetString(identity, oldExpiresAt);
      g_TakaroBanNames.SetString(identity, oldName);
    }
    SendErrorResponse(requestId, "game-error", "The ban could not be saved to the Takaro ban file (see the SourceMod error log); the player was not banned.");
    return;
  }

  ServerCommand("banid %d %s", minutes, authId);
  ServerExecute();
  if (connected > 0 && IsClientConnected(connected)) {
    KickClient(connected, "%s", reason);
  }
  RespondNull(requestId);
}

void HandleUnbanPlayer(const char[] requestId, const JSON request)
{
  if (g_BansUnreadable) {
    RespondBansUnreadable(requestId);
    return;
  }
  char identity[64];
  int client = 0;
  if (!ExtractBanIdentity(request, identity, sizeof(identity), client)) {
    SendErrorResponse(requestId, "invalid-args", "unbanPlayer requires a real SteamID64 identity.");
    return;
  }

  char authId[64];
  if (!g_TakaroBanAuthIds.GetString(identity, authId, sizeof(authId)) && !SteamId64ToSteam2(identity, authId, sizeof(authId))) {
    SendErrorResponse(requestId, "invalid-args", "unbanPlayer could not convert SteamID64 to Source engine Steam2 auth format.");
    return;
  }

  // The ledger is written first: an unban that cannot be stored would come back after a restart.
  if (g_TakaroBans.ContainsKey(identity)) {
    char oldReason[256], oldExpiresAt[64], oldName[MAX_NAME_LENGTH];
    g_TakaroBanReasons.GetString(identity, oldReason, sizeof(oldReason));
    g_TakaroBanExpiresAt.GetString(identity, oldExpiresAt, sizeof(oldExpiresAt));
    g_TakaroBanNames.GetString(identity, oldName, sizeof(oldName));
    ForgetTakaroBan(identity);
    if (!SaveBans()) {
      g_TakaroBans.SetString(identity, identity);
      g_TakaroBanAuthIds.SetString(identity, authId);
      g_TakaroBanReasons.SetString(identity, oldReason);
      g_TakaroBanExpiresAt.SetString(identity, oldExpiresAt);
      g_TakaroBanNames.SetString(identity, oldName);
      SendErrorResponse(requestId, "game-error", "The unban could not be saved to the Takaro ban file (see the SourceMod error log); the player is still banned.");
      return;
    }
  }

  ServerCommand("removeid %s", authId);
  // Rewrite banned_user.cfg so a permanent ban made outside Takaro is lifted for good, too.
  ServerCommand("writeid");
  ServerExecute();
  RespondNull(requestId);
}

JSONArray HandleListBans()
{
  JSONArray bans = new JSONArray();
  StringMapSnapshot snapshot = g_TakaroBans.Snapshot();

  for (int i = 0; i < snapshot.Length; i++) {
    char identity[64];
    snapshot.GetKey(i, identity, sizeof(identity));

    char reason[256];
    if (!g_TakaroBanReasons.GetString(identity, reason, sizeof(reason))) {
      strcopy(reason, sizeof(reason), "Banned by Takaro");
    }

    char expiresAt[64];
    if (!g_TakaroBanExpiresAt.GetString(identity, expiresAt, sizeof(expiresAt))) {
      strcopy(expiresAt, sizeof(expiresAt), "9999-12-31T23:59:59Z");
    }
    if (BanMinutesLeft(expiresAt) <= 0) {
      continue; // the engine already lifted it
    }

    char name[MAX_NAME_LENGTH];
    if (!g_TakaroBanNames.GetString(identity, name, sizeof(name)) && !g_LastSeenNames.GetString(identity, name, sizeof(name))) {
      strcopy(name, sizeof(name), identity);
    }

    PushBanDTO(bans, identity, name, reason, expiresAt);
  }

  delete snapshot;
  PushEngineBans(bans);
  return bans;
}

// Permanent bans made outside Takaro (sm_ban, banid + writeid) live in cfg/banned_user.cfg as
// "banid 0 STEAM_0:Y:Z". Report them too so Takaro's ban list matches what the server enforces.
void PushEngineBans(JSONArray bans)
{
  File file = OpenFile("cfg/banned_user.cfg", "r", true);
  if (file == null) {
    return;
  }

  char line[128];
  while (file.ReadLine(line, sizeof(line))) {
    TrimString(line);
    char parts[3][64];
    if (ExplodeString(line, " ", parts, sizeof(parts), sizeof(parts[])) != 3 || !StrEqual(parts[0], "banid", false)) {
      continue;
    }

    char identity[32];
    if (!Steam2ToSteamId64(parts[2], identity, sizeof(identity)) || g_TakaroBans.ContainsKey(identity)) {
      continue;
    }

    char name[MAX_NAME_LENGTH];
    if (!g_LastSeenNames.GetString(identity, name, sizeof(name))) {
      strcopy(name, sizeof(name), identity);
    }
    PushBanDTO(bans, identity, name, "Banned on the server", "9999-12-31T23:59:59Z");
  }
  delete file;
}

// STEAM_X:Y:Z -> SteamID64 (76561197960265728 + Z * 2 + Y), with decimal string addition
// because the result does not fit a 32-bit cell.
bool Steam2ToSteamId64(const char[] steam2, char[] steamId64, int maxlen)
{
  if (StrContains(steam2, "STEAM_", false) != 0) {
    return false;
  }
  char parts[3][16];
  if (ExplodeString(steam2[6], ":", parts, sizeof(parts), sizeof(parts[])) != 3) {
    return false;
  }
  int accountId = StringToInt(parts[2]) * 2 + StringToInt(parts[1]);
  if (accountId <= 0) {
    return false;
  }

  char result[18] = "76561197960265728";
  int carry = accountId;
  for (int i = 16; i >= 0 && carry > 0; i--) {
    int digit = (result[i] - '0') + (carry % 10);
    carry /= 10;
    if (digit >= 10) {
      digit -= 10;
      carry++;
    }
    result[i] = digit + '0';
  }
  if (carry > 0) {
    return false;
  }
  strcopy(steamId64, maxlen, result);
  return true;
}

void HandleTeleportPlayer(const char[] requestId, const JSON request)
{
  int client = ResolveClientFromRequest(request);
  if (client == 0) {
    SendErrorResponse(requestId, "player-not-found", "No online player matched the supplied identifier");
    return;
  }

  float target[3];
  if (!ExtractPosition(request, target)) {
    SendErrorResponse(requestId, "invalid-args", "teleportPlayer requires x, y, and z");
    return;
  }

  if (!IsPlayerAlive(client)) {
    SendErrorResponse(requestId, "invalid-args", "The player is dead; teleport after they respawn");
    return;
  }
  // A point outside the map leaves the player stuck in the void, so refuse it instead. A player's
  // origin is at their feet and often sits in the floor brush, so a point 32 units higher counts too.
  float above[3];
  above = target;
  above[2] += 32.0;
  if (TR_PointOutsideWorld(target) && TR_PointOutsideWorld(above)) {
    SendErrorResponse(requestId, "invalid-args", "The position is outside the map");
    return;
  }

  // Takaro stores positions as whole numbers, so a saved spot (a teleports module waypoint) can sit a
  // fraction of a unit inside the floor. The engine then finds the player stuck on its next movement
  // tick and puts them back where they were, after this action already answered success. Lift the
  // point until the player's hull fits; the player drops back onto the floor.
  float spot[3];
  FindFreeTeleportSpot(client, target, spot);
  TeleportEntity(client, spot, NULL_VECTOR, view_as<float>({0.0, 0.0, 0.0}));

  float now[3];
  GetClientAbsOrigin(client, now);
  if (GetVectorDistance(now, spot) > 1.0) {
    SendErrorResponse(requestId, "teleport-failed", "The game did not move the player to the position");
    return;
  }

  RespondNull(requestId);
}

// Writes to spot the lowest point at most 32 units above target where the client's hull is free,
// or target itself when none is.
void FindFreeTeleportSpot(int client, const float target[3], float spot[3])
{
  float mins[3], maxs[3];
  GetClientMins(client, mins);
  GetClientMaxs(client, maxs);
  spot = target;
  for (int step = 0; step <= 8; step++) {
    spot[2] = target[2] + float(step) * 4.0;
    TR_TraceHullFilter(spot, spot, mins, maxs, MASK_PLAYERSOLID, TraceIgnoreEntity, client);
    if (!TR_DidHit() && !TR_StartSolid()) return;
  }
  spot = target;
}

public bool TraceIgnoreEntity(int entity, int contentsMask, any ignored)
{
  return entity != ignored;
}

void HandleKickPlayer(const char[] requestId, const JSON request)
{
  int client = ResolveClientFromRequest(request);
  if (client == 0) {
    SendErrorResponse(requestId, "player-not-found", "No online player matched the supplied identifier");
    return;
  }

  char reason[256];
  if (!ExtractStringArg(request, "reason", reason, sizeof(reason))) {
    strcopy(reason, sizeof(reason), "Kicked by Takaro");
  }

  KickClient(client, "%s", reason);

  RespondNull(requestId);
}

void HandleShutdown(const char[] requestId)
{
  if (!g_CvarShutdownEnabled.BoolValue) {
    SendErrorResponse(requestId, "shutdown-disabled", "Shutdown is disabled. Set takaro_" ... TAKARO_GAME_ID ... "_shutdown_enabled 1 to allow it.");
    return;
  }

  RespondNull(requestId);

  ServerCommand("quit");
}

void RespondNull(const char[] requestId)
{
  JSONObject response = new JSONObject();
  response.SetString("type", "response");
  response.SetString("requestId", requestId);
  response.SetNull("payload");
  SendJson(response);
  delete response;
}

void RespondString(const char[] requestId, const char[] payload)
{
  JSONObject response = new JSONObject();
  response.SetString("type", "response");
  response.SetString("requestId", requestId);
  response.SetString("payload", payload);
  SendJson(response);
  delete response;
}

// Logs one wire frame for takaro_<game>_debug, cut to 1000 characters. ToString throws on a
// short buffer, so the buffer is sized from GetSerializedSize.
void LogJsonDebug(const char[] kind, const char[] requestId, const char[] action, JSON value)
{
  int size = value.GetSerializedSize();
  char[] text = new char[size];
  value.ToString(text, size);
  if (size > 1000) {
    text[1000] = '\0';
  }
  LogMessage("[Takaro] %s %s %s %s", kind, requestId, action, text);
}

void RespondSuccess(const char[] requestId, JSON payload)
{
  JSONObject response = new JSONObject();
  response.SetString("type", "response");
  response.SetString("requestId", requestId);
  response.Set("payload", payload);
  if (g_CvarDebug != null && g_CvarDebug.BoolValue) {
    LogJsonDebug("response", requestId, "", payload);
  }
  SendJson(response);
  delete response;
  delete payload;
}

void SendErrorResponse(const char[] requestId, const char[] code, const char[] message)
{
  if (g_ProtocolVersion == 1) {
    SendErrorResponseV1(requestId, code, message);
    EmitLogEvent("warn", message);
    return;
  }

  JSONObject payload = new JSONObject();
  payload.SetBool("success", false);
  payload.SetString("errorCode", code);
  payload.SetString("message", message);
  payload.SetNull("payload");

  JSONObject response = new JSONObject();
  response.SetString("type", "response");
  response.SetString("requestId", requestId);
  response.Set("payload", payload);

  SendJson(response);
  delete response;
  delete payload;

  EmitLogEvent("warn", message);
}

// Version 1 answers failures as { error: { code, message } } with Takaro's standard codes. A refused console
// command is not a failure but a valid CommandOutput with success false.
void SendErrorResponseV1(const char[] requestId, const char[] code, const char[] message)
{
  JSONObject response = new JSONObject();
  response.SetString("type", "response");
  response.SetString("requestId", requestId);

  if (StrEqual(code, "command-not-allowed")) {
    JSONObject output = new JSONObject();
    output.SetBool("success", false);
    output.SetString("rawResult", "");
    output.SetString("errorMessage", message);
    response.Set("payload", output);
    delete output;
  } else {
    char v1Code[16];
    if (StrEqual(code, "unknown-action") || StrEqual(code, "unsupported-action") || StrEqual(code, "shutdown-disabled")) {
      strcopy(v1Code, sizeof(v1Code), "unsupported");
    } else if (StrEqual(code, "invalid-args") || StrEqual(code, "missing-action") || StrEqual(code, "malformed-message")) {
      strcopy(v1Code, sizeof(v1Code), "invalid_args");
    } else if (StrEqual(code, "player-not-found")) {
      strcopy(v1Code, sizeof(v1Code), "not_found");
    } else {
      strcopy(v1Code, sizeof(v1Code), "game_error");
    }

    JSONObject error = new JSONObject();
    error.SetString("code", v1Code);
    error.SetString("message", message);
    response.Set("error", error);
    delete error;
  }

  SendJson(response);
  delete response;
}

void EmitGameEvent(const char[] eventType, JSON data)
{
  if (!CollectsPlayerData()) {
    return;
  }
  SyncEventAccount();

  char text[OUTBOX_DATA_BYTES];
  if (data.ToString(text, sizeof(text)) >= sizeof(text) - 1) {
    PrintToServer("[Takaro] [warn] %s event dropped: payload larger than %d bytes", eventType, OUTBOX_DATA_BYTES);
    return;
  }

  if (g_OutboxSeq.Length >= OUTBOX_MAX_EVENTS) {
    RemoveOutboxEntry(0);
    PrintToServer("[Takaro] [warn] event queue full; oldest unconfirmed event dropped");
  }

  g_OutboxSeq.Push(g_NextSeq++);
  g_OutboxType.PushString(eventType);
  g_OutboxData.PushString(text);

  if (g_Identified) {
    int index = g_OutboxSeq.Length - 1;
    SendOutboxEntry(index);
    if (g_ProtocolVersion == 0) {
      RemoveOutboxEntry(index);
    }
  }
}

JSONObject CurrentPlayerPosition(int client)
{
  float origin[3];
  GetClientAbsOrigin(client, origin);
  JSONObject position = new JSONObject();
  position.SetFloat("x", origin[0]);
  position.SetFloat("y", origin[1]);
  position.SetFloat("z", origin[2]);
  char map[PLATFORM_MAX_PATH];
  GetCurrentMap(map, sizeof(map));
  position.SetString("dimension", map);
  return position;
}

Action Timer_PlayerPositions(Handle timer)
{
  if (!g_Identified || g_ProtocolVersion != 1) {
    return Plugin_Continue;
  }

  if (!g_PositionReceipt.Ready(GetEngineTime()) || g_WebSocket == null || !g_WebSocket.Connected) {
    return Plugin_Continue;
  }

  // Dead players and spectators still expose their current server entity origin.
  for (int client = 1; client <= MaxClients; client++) {
    if (IsTakaroClient(client) && !IsValidEntity(client)) {
      return Plugin_Continue;
    }
  }

  JSONArray positions = new JSONArray();
  for (int client = 1; client <= MaxClients; client++) {
    if (!IsTakaroClient(client)) {
      continue;
    }
    char gameId[64], steamId[64], platformId[80];
    ResolveClientIdentity(client, gameId, sizeof(gameId), steamId, sizeof(steamId), platformId, sizeof(platformId));
    JSONObject entry = new JSONObject();
    entry.SetString("gameId", gameId);
    JSONObject position = CurrentPlayerPosition(client);
    entry.Set("position", position);
    positions.Push(entry);
    delete position;
    delete entry;
  }

  JSONObject data = new JSONObject();
  data.Set("positions", positions);
  JSONObject payload = new JSONObject();
  payload.SetString("type", "player-positions");
  payload.Set("data", data);
  payload.SetString("streamId", g_PositionStreamId);
  int seq = g_PositionSeq++;
  payload.SetInt("seq", seq);
  JSONObject frame = new JSONObject();
  frame.SetString("type", "gameEvent");
  frame.Set("payload", payload);
  SendJson(frame);
  g_PositionReceipt.Sent(seq, GetEngineTime());
  delete frame;
  delete payload;
  delete data;
  delete positions;
  return Plugin_Continue;
}

void SendOutboxEntry(int index)
{
  if (g_WebSocket == null || !g_WebSocket.Connected) {
    return;
  }

  char eventType[32];
  char data[OUTBOX_DATA_BYTES];
  g_OutboxType.GetString(index, eventType, sizeof(eventType));
  g_OutboxData.GetString(index, data, sizeof(data));

  char frame[OUTBOX_DATA_BYTES + 192];
  if (g_ProtocolVersion == 1) {
    if (index == 0) {
      g_LastAckTime = GetEngineTime();
    }
    Format(frame, sizeof(frame), "{\"type\":\"gameEvent\",\"payload\":{\"type\":\"%s\",\"data\":%s,\"streamId\":\"%s\",\"seq\":%d}}",
      eventType, data, g_StreamId, g_OutboxSeq.Get(index));
  } else {
    Format(frame, sizeof(frame), "{\"type\":\"gameEvent\",\"payload\":{\"type\":\"%s\",\"data\":%s}}", eventType, data);
  }
  g_WebSocket.WriteString(frame);
}

void RemoveOutboxEntry(int index)
{
  g_OutboxSeq.Erase(index);
  g_OutboxType.Erase(index);
  g_OutboxData.Erase(index);
}

// Sends everything queued before identify (and, on version 1, everything Takaro has not confirmed yet).
void FlushOutbox()
{
  for (int i = 0; i < g_OutboxSeq.Length; i++) {
    SendOutboxEntry(i);
  }
  if (g_ProtocolVersion == 0) {
    g_OutboxSeq.Clear();
    g_OutboxType.Clear();
    g_OutboxData.Clear();
  }
}

// Version 1 eventAck { streamId, upTo }: cumulative, drops every queued event with seq <= upTo.
void HandleEventAck(const JSON message)
{
  char streamId[48];
  if (!message.PtrTryGetString("/payload/streamId", streamId, sizeof(streamId))) {
    return;
  }

  int upTo;
  if (!message.PtrTryGetInt("/payload/upTo", upTo)) {
    char error[256];
    if (message.PtrTryGetString("/payload/error/message", error, sizeof(error))) {
      PrintToServer("[Takaro] [warn] Takaro rejected an event: %s", error);
    }
    return;
  }

  if (StrEqual(streamId, g_PositionStreamId)) {
    g_PositionReceipt.Acknowledge(upTo, GetEngineTime());
    return;
  }
  if (!StrEqual(streamId, g_StreamId)) return;

  while (g_OutboxSeq.Length > 0 && g_OutboxSeq.Get(0) <= upTo) {
    RemoveOutboxEntry(0);
  }
  g_LastAckTime = GetEngineTime();
}

// Version 1: no eventAck for ACK_TIMEOUT_SECONDS while events are pending -> reconnect, which resends them.
Action Timer_CheckEventAck(Handle timer)
{
  if (g_ProtocolVersion == 1 && g_Identified && g_PositionReceipt.Expired(GetEngineTime())) {
    DropConnection("position acknowledgement timed out after 30 seconds");
    return Plugin_Continue;
  }
  if (g_ProtocolVersion == 1 && g_Identified && g_OutboxSeq.Length > 0
    && GetEngineTime() - g_LastAckTime > ACK_TIMEOUT_SECONDS) {
    char reason[96];
    Format(reason, sizeof(reason), "no eventAck for %.0f s with %d event(s) pending", ACK_TIMEOUT_SECONDS, g_OutboxSeq.Length);
    DropConnection(reason);
  }
  return Plugin_Continue;
}

void EmitLogEvent(const char[] level, const char[] message)
{
  JSONObject data = new JSONObject();
  data.SetString("msg", message);
  EmitGameEvent("log", data);
  delete data;
  PrintToServer("[Takaro] [%s] %s", level, message);
}

void SendJson(JSON message)
{
  if (g_WebSocket == null || !g_WebSocket.Connected) {
    return;
  }

  g_WebSocket.WriteJSON(message);
}

void PushItemDTO(JSONArray items, const char[] code, const char[] name, const char[] description, const char[] quality, int amount)
{
  JSONObject item = new JSONObject();
  item.SetString("code", code);
  item.SetString("name", name);
  item.SetString("description", description);
  item.SetInt("amount", amount);
  item.SetString("quality", quality);
  items.Push(item);
  delete item;
}

void PushLocationDTO(JSONArray locations, const char[] code, const char[] name, const char[] dimension, int x, int y, int z, int radius)
{
  JSONObject location = new JSONObject();
  location.SetString("code", code);
  location.SetString("name", name);
  location.SetInt("radius", radius);

  JSONObject position = new JSONObject();
  position.SetInt("x", x);
  position.SetInt("y", y);
  position.SetInt("z", z);
  position.SetString("dimension", dimension);
  location.Set("position", position);
  delete position;

  JSONObject metadata = new JSONObject();
  metadata.SetString("source", "map entities");
  location.Set("metadata", metadata);
  delete metadata;

  locations.Push(location);
  delete location;
}

void PushBanDTO(JSONArray bans, const char[] identity, const char[] name, const char[] reason, const char[] expiresAt)
{
  JSONObject ban = new JSONObject();

  JSONObject player = new JSONObject();
  player.SetString("gameId", identity);
  player.SetString("steamId", identity);

  char platformId[80];
  Format(platformId, sizeof(platformId), "steam:%s", identity);
  player.SetString("platformId", platformId);

  player.SetString("name", name);

  ban.Set("player", player);
  delete player;

  ban.SetString("reason", reason);
  ban.SetString("expiresAt", expiresAt);
  bans.Push(ban);
  delete ban;
}

// type is Takaro's hostile, friendly or neutral.
void PushEntityDTO(JSONArray entities, const char[] code, const char[] name, const char[] type)
{
  JSONObject entity = new JSONObject();
  entity.SetString("code", code);
  entity.SetString("name", name);
  entity.SetString("type", type);
  entities.Push(entity);
  delete entity;
}

JSONObject BuildPlayerObject(int client)
{
  CacheClientIdentity(client);

  char gameId[64];
  char steamId[64];
  char platformId[80];
  ResolveClientIdentity(client, gameId, sizeof(gameId), steamId, sizeof(steamId), platformId, sizeof(platformId));

  char name[MAX_NAME_LENGTH];
  GetClientName(client, name, sizeof(name));

  JSONObject player = new JSONObject();
  SetPlayerIdentity(player, gameId, platformId);
  player.SetString("name", name);

  int ping = IsFakeClient(client) ? 0 : RoundToNearest(GetClientAvgLatency(client, NetFlow_Outgoing) * 1000.0);
  player.SetInt("ping", ping);

  return player;
}

bool IsTakaroClient(int client)
{
  if (client <= 0 || client > MaxClients) {
    return false;
  }

  if (!IsClientInGame(client)) {
    return false;
  }

  if (!g_CvarIncludeBots.BoolValue && IsFakeClient(client)) {
    return false;
  }

  return true;
}

void CacheClientIdentity(int client)
{
  char key[16];
  ClientKey(client, key, sizeof(key));

  char gameId[64];
  char steamId[64];
  char platformId[80];
  ResolveClientIdentity(client, gameId, sizeof(gameId), steamId, sizeof(steamId), platformId, sizeof(platformId));

  char name[MAX_NAME_LENGTH];
  GetClientName(client, name, sizeof(name));

  g_PlayerSteamIds.SetString(key, gameId);
  g_PlayerNames.SetString(key, name);
  g_PlayerPlatformIds.SetString(key, platformId);
  if (IsSteamId64(gameId)) {
    g_LastSeenNames.SetString(gameId, name);
  }
}

void ResolveClientIdentity(int client, char[] gameId, int gameIdMaxLen, char[] steamId, int steamIdMaxLen, char[] platformId, int platformIdMaxLen)
{
  if (GetClientSteamId64(client, steamId, steamIdMaxLen)) {
    strcopy(gameId, gameIdMaxLen, steamId);
    Format(platformId, platformIdMaxLen, "steam:%s", steamId);
    return;
  }

  // Bots and unauthenticated clients have no SteamID64, so steamId stays empty.
  steamId[0] = '\0';

  if (IsFakeClient(client)) {
    Format(gameId, gameIdMaxLen, "BOT_%d", client);
    Format(platformId, platformIdMaxLen, "%s:bot_%d", TAKARO_GAME_ID, client);
    return;
  }

  int userid = GetClientUserId(client);
  Format(gameId, gameIdMaxLen, "SOURCE_%d", userid);
  Format(platformId, platformIdMaxLen, "source:userid_%d", userid);
}

void SetPlayerIdentity(JSONObject player, const char[] gameId, const char[] platformId)
{
  player.SetString("gameId", gameId);
  if (IsSteamId64(gameId)) {
    player.SetString("steamId", gameId);
  }
  player.SetString("platformId", platformId);
}

bool GetClientSteamId64(int client, char[] steamId, int maxlen)
{
  if (!GetClientAuthId(client, AuthId_SteamID64, steamId, maxlen, true)) {
    steamId[0] = '\0';
    return false;
  }

  return steamId[0] != '\0';
}

void ClientKey(int client, char[] buffer, int maxlen)
{
  IntToString(GetClientUserId(client), buffer, maxlen);
}

int CountTakaroClients()
{
  int count = 0;
  for (int client = 1; client <= MaxClients; client++) {
    if (IsTakaroClient(client)) {
      count++;
    }
  }
  return count;
}

// 0 = no recipient (broadcast), -1 = a recipient that is not online, else the client index.
int ResolveRecipientFromRequest(const JSON request)
{
  // Pointers checked: /args/opts/recipient/gameId, steamId, platformId (and /payload/args/...).
  static const char fields[][] = { "gameId", "steamId", "platformId" };
  char identifier[128];
  char pointer[96];
  for (int i = 0; i < sizeof(fields); i++) {
    Format(pointer, sizeof(pointer), "opts/recipient/%s", fields[i]);
    // Takaro sends args either as an object or as a JSON-encoded string.
    if (PtrTryGetArg(request, "/args/", pointer, identifier, sizeof(identifier))
      || PtrTryGetArg(request, "/payload/args/", pointer, identifier, sizeof(identifier))
      || ExtractStringArgFromArgsString(request, "/args", pointer, identifier, sizeof(identifier))
      || ExtractStringArgFromArgsString(request, "/payload/args", pointer, identifier, sizeof(identifier))) {
      int client = ResolveClientByIdentifier(identifier);
      return client > 0 ? client : -1;
    }
  }
  return 0;
}

bool PtrTryGetArg(const JSON request, const char[] prefix, const char[] path, char[] buffer, int maxlen)
{
  char pointer[160];
  Format(pointer, sizeof(pointer), "%s%s", prefix, path);
  return request.PtrTryGetString(pointer, buffer, maxlen);
}

bool ExtractSenderNameOverride(const JSON request, char[] buffer, int maxlen)
{
  // Takaro sends args either as an object or as a JSON-encoded string.
  bool found = request.PtrTryGetString("/args/opts/senderNameOverride", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/opts/senderNameOverride", buffer, maxlen)
    || ExtractStringArgFromArgsString(request, "/args", "opts/senderNameOverride", buffer, maxlen)
    || ExtractStringArgFromArgsString(request, "/payload/args", "opts/senderNameOverride", buffer, maxlen);

  if (!found) {
    buffer[0] = '\0';
    return false;
  }

  TrimString(buffer);
  return buffer[0] != '\0';
}

int ResolveClientFromRequest(const JSON request)
{
  char identifier[128];
  if (!ExtractPlayerIdentifier(request, identifier, sizeof(identifier))) {
    return 0;
  }

  return ResolveClientByIdentifier(identifier);
}

bool ExtractPlayerIdentifier(const JSON request, char[] buffer, int maxlen)
{
  if (request.PtrTryGetString("/gameId", buffer, maxlen)
    || request.PtrTryGetString("/steamId", buffer, maxlen)
    || request.PtrTryGetString("/platformId", buffer, maxlen)
    || request.PtrTryGetString("/name", buffer, maxlen)
    || request.PtrTryGetString("/args/gameId", buffer, maxlen)
    || request.PtrTryGetString("/args/steamId", buffer, maxlen)
    || request.PtrTryGetString("/args/platformId", buffer, maxlen)
    || request.PtrTryGetString("/args/name", buffer, maxlen)
    || request.PtrTryGetString("/args/player/gameId", buffer, maxlen)
    || request.PtrTryGetString("/args/player/steamId", buffer, maxlen)
    || request.PtrTryGetString("/args/player/platformId", buffer, maxlen)
    || request.PtrTryGetString("/args/player/name", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/gameId", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/steamId", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/platformId", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/name", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/player/gameId", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/player/steamId", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/player/platformId", buffer, maxlen)
    || request.PtrTryGetString("/payload/args/player/name", buffer, maxlen)) {
    return buffer[0] != '\0';
  }

  if (ExtractPlayerIdentifierFromArgsString(request, "/args", buffer, maxlen)
    || ExtractPlayerIdentifierFromArgsString(request, "/payload/args", buffer, maxlen)) {
    return buffer[0] != '\0';
  }

  return false;
}

int FindConnectedClientBySteamId64(const char[] steamId)
{
  char clientSteamId[32];
  for (int client = 1; client <= MaxClients; client++) {
    if (IsClientConnected(client) && !IsFakeClient(client)
      && GetClientAuthId(client, AuthId_SteamID64, clientSteamId, sizeof(clientSteamId), false)
      && StrEqual(clientSteamId, steamId)) {
      return client;
    }
  }
  return 0;
}

bool ExtractBanIdentity(const JSON request, char[] identity, int maxlen, int &client)
{
  client = 0;

  char rawIdentifier[128];
  if (!ExtractPlayerIdentifier(request, rawIdentifier, sizeof(rawIdentifier))) {
    return false;
  }

  client = ResolveClientByIdentifier(rawIdentifier);
  if (client > 0 && GetClientSteamId64(client, identity, maxlen)) {
    return true;
  }

  StripSteamPlatformPrefix(rawIdentifier, sizeof(rawIdentifier));
  if (!IsSteamId64(rawIdentifier)) {
    identity[0] = '\0';
    return false;
  }

  strcopy(identity, maxlen, rawIdentifier);
  return true;
}

bool IsSteamId64(const char[] value)
{
  int length = strlen(value);
  if (length != 17) {
    return false;
  }

  if (StrContains(value, "7656", false) != 0) {
    return false;
  }

  for (int i = 0; i < length; i++) {
    if (value[i] < '0' || value[i] > '9') {
      return false;
    }
  }

  return true;
}

bool SteamId64ToSteam2(const char[] steamId64, char[] authId, int maxlen)
{
  if (!IsSteamId64(steamId64)) {
    authId[0] = '\0';
    return false;
  }

  char base[18] = "76561197960265728";
  char accountDigits[18];
  accountDigits[17] = '\0';
  int borrow = 0;

  for (int i = 16; i >= 0; i--) {
    int digit = steamId64[i] - base[i] - borrow;
    if (digit < 0) {
      digit += 10;
      borrow = 1;
    } else {
      borrow = 0;
    }
    accountDigits[i] = digit + '0';
  }

  if (borrow != 0) {
    authId[0] = '\0';
    return false;
  }

  int start = 0;
  while (start < 16 && accountDigits[start] == '0') {
    start++;
  }

  char accountString[18];
  strcopy(accountString, sizeof(accountString), accountDigits[start]);
  int accountId = StringToInt(accountString);
  if (accountId <= 0) {
    authId[0] = '\0';
    return false;
  }

  int y = accountId % 2;
  int z = accountId / 2;
  Format(authId, maxlen, "STEAM_1:%d:%d", y, z);
  return true;
}

// Minutes for banid from banPlayer's expiresAt: 0 = permanent, -1 = not a ban (unreadable or already over).
// Only an absent or null expiresAt is permanent. A string that is not an ISO 8601 date, an empty string
// or any other JSON type is refused, never turned into a permanent ban.
int ExtractBanMinutes(const JSON request, char[] expiresAt, int maxlen)
{
  int found = ExtractExpiresAt(request, expiresAt, maxlen);
  if (found == 0) {
    strcopy(expiresAt, maxlen, "9999-12-31T23:59:59Z");
    return 0;
  }
  if (found < 0) {
    strcopy(expiresAt, maxlen, "(not a string)");
    return -1;
  }
  int unixTime;
  BanTime kind = ParseBanTime(expiresAt, unixTime);
  if (kind == BanTime_FarFuture) {
    return 0;
  }
  if (kind == BanTime_Invalid) {
    return -1;
  }
  int minutes = BanMinutesLeft(expiresAt);
  return minutes > 0 ? minutes : -1;
}

// banPlayer's expiresAt: 1 = a string (in buffer), 0 = absent or null, -1 = another JSON type.
int ExtractExpiresAt(const JSON request, char[] buffer, int maxlen)
{
  buffer[0] = '\0';
  static const char prefixes[][] = { "/", "/args/", "/payload/args/" };
  char pointer[64];
  for (int i = 0; i < sizeof(prefixes); i++) {
    Format(pointer, sizeof(pointer), "%sexpiresAt", prefixes[i]);
    int found = ClassifyExpiresAt(request, pointer, buffer, maxlen);
    if (found != 0) {
      return found;
    }
  }

  static const char argPointers[][] = { "/args", "/payload/args" };
  for (int i = 0; i < sizeof(argPointers); i++) {
    char rawArgs[MAX_TAKARO_MESSAGE_LENGTH];
    if (!request.PtrTryGetString(argPointers[i], rawArgs, sizeof(rawArgs))) {
      continue;
    }
    JSON args = JSON.Parse(rawArgs, false, false, JSON_READ_STOP_WHEN_DONE);
    if (args == null) {
      continue;
    }
    int found = ClassifyExpiresAt(args, "/expiresAt", buffer, maxlen);
    delete args;
    if (found != 0) {
      return found;
    }
  }
  return 0;
}

int ClassifyExpiresAt(const JSON document, const char[] pointer, char[] buffer, int maxlen)
{
  if (document.PtrTryGetString(pointer, buffer, maxlen)) {
    return 1;
  }
  JSON value;
  if (!document.PtrTryGetVal(pointer, value)) {
    return 0;
  }
  bool isNull = value == null || value.Type == JSON_TYPE_NULL;
  delete value;
  return isNull ? 0 : -1;
}

// Takaro sends a permanent ban as a far-future time (3021-01-01T00:00:00.000Z). Unix time in a
// SourcePawn int ends in 2038, so every readable date from 2038 on counts as permanent.
bool IsPermanentBan(const char[] expiresAt)
{
  int unixTime;
  return ParseBanTime(expiresAt, unixTime) == BanTime_FarFuture;
}

// Minutes until an ISO 8601 time (Takaro sends "...T10:50:00.000Z"); a permanent ban never runs out,
// an unreadable one is -1.
int BanMinutesLeft(const char[] expiresAt)
{
  if (IsPermanentBan(expiresAt)) {
    return 2147483647;
  }

  int expiresAtUnix = ParseIsoUtc(expiresAt);
  if (expiresAtUnix <= 0) {
    return -1;
  }
  return (expiresAtUnix - GetTime() + 59) / 60;
}

// Unix time of an ISO 8601 time, its UTC offset applied; -1 when unreadable or from 2038 on.
int ParseIsoUtc(const char[] iso)
{
  int unixTime;
  if (ParseBanTime(iso, unixTime) != BanTime_At) {
    return -1;
  }
  return unixTime;
}

// banid only takes whole minutes (rounded up), so the engine would hold a timed ban up to 59 s
// past its expiresAt. Lift it at the exact time instead.
public Action Timer_ExpireBans(Handle timer)
{
  StringMapSnapshot snapshot = g_TakaroBans.Snapshot();
  bool changed = false;
  int now = GetTime();
  for (int i = 0; i < snapshot.Length; i++) {
    char identity[64];
    snapshot.GetKey(i, identity, sizeof(identity));
    char expiresAt[64];
    if (!g_TakaroBanExpiresAt.GetString(identity, expiresAt, sizeof(expiresAt)) || IsPermanentBan(expiresAt)) {
      continue;
    }
    int expiresAtUnix = ParseIsoUtc(expiresAt);
    if (expiresAtUnix <= 0 || expiresAtUnix > now) {
      continue;
    }

    char authId[64];
    if (g_TakaroBanAuthIds.GetString(identity, authId, sizeof(authId)) || SteamId64ToSteam2(identity, authId, sizeof(authId))) {
      ServerCommand("removeid %s", authId);
    }
    ForgetTakaroBan(identity);
    changed = true;
    LogMessage("[Takaro] Timed ban of %s ended at %s and was lifted", identity, expiresAt);
  }
  delete snapshot;
  if (changed) {
    SaveBans();
  }
  return Plugin_Continue;
}

// The ban ledger is kept in data/takaro_<game>_bans.txt so listBans and the engine ban survive a restart
// (banid alone only lives in memory). It is written to a temporary file that then replaces it, so a crash
// mid-write never leaves half a ledger. False when the ledger could not be written (or must not be: see
// g_BansUnreadable); the file then still holds the previous bans.
bool SaveBans()
{
  if (g_BansUnreadable) {
    return false;
  }
  KeyValues kv = new KeyValues(TAKARO_PLUGIN_NAME ... "_bans");
  StringMapSnapshot snapshot = g_TakaroBans.Snapshot();
  // First in the file, so the next load can tell a complete ledger from a cut-off one.
  kv.SetNum("count", snapshot.Length);
  char identity[64];
  char value[256];
  for (int i = 0; i < snapshot.Length; i++) {
    snapshot.GetKey(i, identity, sizeof(identity));
    kv.JumpToKey(identity, true);
    if (g_TakaroBanAuthIds.GetString(identity, value, sizeof(value))) kv.SetString("authId", value);
    if (g_TakaroBanReasons.GetString(identity, value, sizeof(value))) kv.SetString("reason", value);
    if (g_TakaroBanExpiresAt.GetString(identity, value, sizeof(value))) kv.SetString("expiresAt", value);
    if (g_TakaroBanNames.GetString(identity, value, sizeof(value))) kv.SetString("name", value);
    kv.GoBack();
  }
  delete snapshot;

  char path[PLATFORM_MAX_PATH];
  char temp[PLATFORM_MAX_PATH];
  BuildPath(Path_SM, path, sizeof(path), TAKARO_BANS_FILE);
  FormatEx(temp, sizeof(temp), "%s.tmp", path);
  kv.Rewind();
  bool written = kv.ExportToFile(temp);
  delete kv;
  // Windows renames onto an existing file only after it is deleted.
  if (!written || (!RenameFile(path, temp) && (!DeleteFile(path) || !RenameFile(path, temp)))) {
    LogError("[Takaro] Could not write the ban ledger %s; the ban change was not made", path);
    return false;
  }
  return true;
}

// Takes one ban out of the in-memory ledger.
void ForgetTakaroBan(const char[] identity)
{
  g_TakaroBans.Remove(identity);
  g_TakaroBanAuthIds.Remove(identity);
  g_TakaroBanReasons.Remove(identity);
  g_TakaroBanExpiresAt.Remove(identity);
  g_TakaroBanNames.Remove(identity);
}

// The answer for ban, unban and listBans while the ledger could not be read at start.
void RespondBansUnreadable(const char[] requestId)
{
  char message[PLATFORM_MAX_PATH + 256];
  FormatEx(message, sizeof(message), "The Takaro ban file could not be read at start; a copy was kept as %s. "
    ... "Fix or remove addons/sourcemod/" ... TAKARO_BANS_FILE ... ", then restart the server.", g_BansUnreadableCopy);
  SendErrorResponse(requestId, "game-error", message);
}

// Copies a file byte for byte (SourceMod has no copy native).
bool CopyBanFile(const char[] from, const char[] to)
{
  File source = OpenFile(from, "rb");
  if (source == null) {
    return false;
  }
  File target = OpenFile(to, "wb");
  if (target == null) {
    delete source;
    return false;
  }
  int buffer[1024];
  int read;
  bool ok = true;
  while ((read = source.Read(buffer, sizeof(buffer), 1)) > 0) {
    if (!target.Write(buffer, read, 1)) {
      ok = false;
      break;
    }
  }
  delete source;
  delete target;
  return ok;
}

// A ledger that cannot be read is copied aside and never written over: ban, unban and listBans answer an
// error until an admin fixes or removes it, so Takaro does not take the missing bans as lifted.
void MarkBansUnreadable(const char[] path, const char[] why)
{
  g_BansUnreadable = true;
  FormatEx(g_BansUnreadableCopy, sizeof(g_BansUnreadableCopy), "%s.unreadable-%d", path, GetTime());
  if (!CopyBanFile(path, g_BansUnreadableCopy)) {
    strcopy(g_BansUnreadableCopy, sizeof(g_BansUnreadableCopy), "(copy failed; the original is left as it was)");
  }
  LogError("[Takaro] The ban ledger %s could not be read (%s). It is left untouched, a copy is %s; Takaro bans, unbans and ban lists answer an error until it is fixed or removed and the server restarted.",
    path, why, g_BansUnreadableCopy);
}

// Loads the ledger and re-applies every ban that has not run out yet.
void LoadAndApplyBans()
{
  char path[PLATFORM_MAX_PATH];
  BuildPath(Path_SM, path, sizeof(path), TAKARO_BANS_FILE);
  if (!FileExists(path)) {
    return;
  }

  KeyValues kv = new KeyValues(TAKARO_PLUGIN_NAME ... "_bans");
  if (!kv.ImportFromFile(path)) {
    delete kv;
    MarkBansUnreadable(path, "not a KeyValues file");
    return;
  }
  int expected = kv.GetNum("count", -1);

  StringMap authIds = new StringMap();
  StringMap reasons = new StringMap();
  StringMap expiries = new StringMap();
  StringMap names = new StringMap();
  char identity[64];
  char authId[64];
  char reason[256];
  char expiresAt[64];
  char name[MAX_NAME_LENGTH];
  char why[128];
  int entries = 0;
  if (kv.GotoFirstSubKey()) {
    do {
      entries++;
      kv.GetSectionName(identity, sizeof(identity));
      kv.GetString("authId", authId, sizeof(authId));
      kv.GetString("reason", reason, sizeof(reason), "Banned by Takaro");
      kv.GetString("expiresAt", expiresAt, sizeof(expiresAt), "9999-12-31T23:59:59Z");
      kv.GetString("name", name, sizeof(name), identity);
      int unixTime;
      if (authId[0] == '\0' || ParseBanTime(expiresAt, unixTime) == BanTime_Invalid) {
        FormatEx(why, sizeof(why), "entry %s has no authId or an unreadable expiresAt", identity);
        break;
      }
      authIds.SetString(identity, authId);
      reasons.SetString(identity, reason);
      expiries.SetString(identity, expiresAt);
      names.SetString(identity, name);
    } while (kv.GotoNextKey());
  }
  delete kv;
  if (why[0] == '\0' && expected >= 0 && expected != entries) {
    FormatEx(why, sizeof(why), "it lists %d of the %d bans it was written with", entries, expected);
  }
  if (why[0] != '\0') {
    delete authIds;
    delete reasons;
    delete expiries;
    delete names;
    MarkBansUnreadable(path, why);
    return;
  }

  StringMapSnapshot snapshot = authIds.Snapshot();
  for (int i = 0; i < snapshot.Length; i++) {
    snapshot.GetKey(i, identity, sizeof(identity));
    authIds.GetString(identity, authId, sizeof(authId));
    expiries.GetString(identity, expiresAt, sizeof(expiresAt));
    int minutes = BanMinutesLeft(expiresAt);
    if (minutes <= 0) {
      continue;
    }
    reasons.GetString(identity, reason, sizeof(reason));
    names.GetString(identity, name, sizeof(name));
    ServerCommand("banid %d %s", IsPermanentBan(expiresAt) ? 0 : minutes, authId);
    g_TakaroBans.SetString(identity, identity);
    g_TakaroBanAuthIds.SetString(identity, authId);
    g_TakaroBanReasons.SetString(identity, reason);
    g_TakaroBanExpiresAt.SetString(identity, expiresAt);
    g_TakaroBanNames.SetString(identity, name);
  }
  delete snapshot;
  delete authIds;
  delete reasons;
  delete expiries;
  delete names;

  SaveBans(); // drops expired entries from the file
}

int ResolveClientByIdentifier(const char[] rawIdentifier)
{
  char identifier[128];
  strcopy(identifier, sizeof(identifier), rawIdentifier);
  StripSteamPlatformPrefix(identifier, sizeof(identifier));
  if (identifier[0] == '\0') {
    return 0;
  }

  for (int client = 1; client <= MaxClients; client++) {
    if (!IsTakaroClient(client)) {
      continue;
    }

    char gameId[64];
    char steamId[64];
    char platformId[80];
    ResolveClientIdentity(client, gameId, sizeof(gameId), steamId, sizeof(steamId), platformId, sizeof(platformId));

    if (StrEqual(gameId, identifier, false)
      || (steamId[0] != '\0' && StrEqual(steamId, identifier, false))
      || StrEqual(platformId, rawIdentifier, false)) {
      return client;
    }

    if (IsFakeClient(client)) {
      char botId[64];
      Format(botId, sizeof(botId), "BOT_%d", client);
      if (StrEqual(botId, identifier, false)) {
        return client;
      }
    }

    char name[MAX_NAME_LENGTH];
    GetClientName(client, name, sizeof(name));
    if (StrEqual(name, rawIdentifier, false)) {
      return client;
    }
  }

  return 0;
}

void StripSteamPlatformPrefix(char[] value, int maxlen)
{
  if (StrContains(value, "steam:", false) == 0) {
    char stripped[128];
    strcopy(stripped, sizeof(stripped), value[6]);
    strcopy(value, maxlen, stripped);
  }
}

bool ExtractStringArg(const JSON request, const char[] key, char[] buffer, int maxlen)
{
  char pointer[128];

  Format(pointer, sizeof(pointer), "/%s", key);
  if (request.PtrTryGetString(pointer, buffer, maxlen)) {
    return true;
  }

  Format(pointer, sizeof(pointer), "/args/%s", key);
  if (request.PtrTryGetString(pointer, buffer, maxlen)) {
    return true;
  }

  Format(pointer, sizeof(pointer), "/payload/args/%s", key);
  if (request.PtrTryGetString(pointer, buffer, maxlen)) {
    return true;
  }

  if (ExtractStringArgFromArgsString(request, "/args", key, buffer, maxlen)
    || ExtractStringArgFromArgsString(request, "/payload/args", key, buffer, maxlen)) {
    return true;
  }

  return false;
}

// An integer argument sent as a number or as a numeric string, in args or in a JSON-string args.
bool ExtractIntArg(const JSON request, const char[] key, int &value)
{
  char pointer[128];
  static const char prefixes[][] = { "/", "/args/", "/payload/args/" };
  for (int i = 0; i < sizeof(prefixes); i++) {
    Format(pointer, sizeof(pointer), "%s%s", prefixes[i], key);
    if (request.PtrTryGetInt(pointer, value)) {
      return true;
    }
    float number;
    if (request.PtrTryGetFloat(pointer, number)) {
      value = RoundToFloor(number);
      return true;
    }
  }

  char text[32];
  if (ExtractStringArg(request, key, text, sizeof(text))) {
    TrimString(text);
    if (text[0] != '\0' && StringToIntEx(text, value) == strlen(text)) {
      return true;
    }
  }

  static const char argPointers[][] = { "/args", "/payload/args" };
  for (int i = 0; i < sizeof(argPointers); i++) {
    char rawArgs[MAX_TAKARO_MESSAGE_LENGTH];
    if (!request.PtrTryGetString(argPointers[i], rawArgs, sizeof(rawArgs))) {
      continue;
    }
    JSON args = JSON.Parse(rawArgs, false, false, JSON_READ_STOP_WHEN_DONE);
    if (args == null) {
      continue;
    }
    Format(pointer, sizeof(pointer), "/%s", key);
    bool found = args.PtrTryGetInt(pointer, value);
    delete args;
    if (found) {
      return true;
    }
  }
  return false;
}

bool ExtractPosition(const JSON request, float target[3])
{
  float x;
  float y;
  float z;

  if ((request.PtrTryGetFloat("/x", x) || request.PtrTryGetFloat("/args/x", x) || request.PtrTryGetFloat("/payload/args/x", x) || request.PtrTryGetFloat("/args/position/x", x) || request.PtrTryGetFloat("/payload/args/position/x", x))
    && (request.PtrTryGetFloat("/y", y) || request.PtrTryGetFloat("/args/y", y) || request.PtrTryGetFloat("/payload/args/y", y) || request.PtrTryGetFloat("/args/position/y", y) || request.PtrTryGetFloat("/payload/args/position/y", y))
    && (request.PtrTryGetFloat("/z", z) || request.PtrTryGetFloat("/args/z", z) || request.PtrTryGetFloat("/payload/args/z", z) || request.PtrTryGetFloat("/args/position/z", z) || request.PtrTryGetFloat("/payload/args/position/z", z))) {
    target[0] = x;
    target[1] = y;
    target[2] = z;
    return true;
  }

  if (ExtractPositionFromArgsString(request, "/args", target)
    || ExtractPositionFromArgsString(request, "/payload/args", target)) {
    return true;
  }

  return false;
}

bool ExtractStringArgFromArgsString(const JSON request, const char[] pointer, const char[] key, char[] buffer, int maxlen)
{
  char rawArgs[MAX_TAKARO_MESSAGE_LENGTH];
  if (!request.PtrTryGetString(pointer, rawArgs, sizeof(rawArgs))) {
    return false;
  }

  JSON args = JSON.Parse(rawArgs, false, false, JSON_READ_STOP_WHEN_DONE);
  if (args == null) {
    return false;
  }

  char keyPointer[128];
  Format(keyPointer, sizeof(keyPointer), "/%s", key);
  bool found = args.PtrTryGetString(keyPointer, buffer, maxlen);
  delete args;
  return found;
}

bool ExtractPlayerIdentifierFromArgsString(const JSON request, const char[] pointer, char[] buffer, int maxlen)
{
  char rawArgs[MAX_TAKARO_MESSAGE_LENGTH];
  if (!request.PtrTryGetString(pointer, rawArgs, sizeof(rawArgs))) {
    return false;
  }

  JSON args = JSON.Parse(rawArgs, false, false, JSON_READ_STOP_WHEN_DONE);
  if (args == null) {
    return false;
  }

  bool found = args.PtrTryGetString("/gameId", buffer, maxlen)
    || args.PtrTryGetString("/steamId", buffer, maxlen)
    || args.PtrTryGetString("/platformId", buffer, maxlen)
    || args.PtrTryGetString("/name", buffer, maxlen)
    || args.PtrTryGetString("/player/gameId", buffer, maxlen)
    || args.PtrTryGetString("/player/steamId", buffer, maxlen)
    || args.PtrTryGetString("/player/platformId", buffer, maxlen)
    || args.PtrTryGetString("/player/name", buffer, maxlen);

  delete args;
  return found && buffer[0] != '\0';
}

bool ExtractPositionFromArgsString(const JSON request, const char[] pointer, float target[3])
{
  char rawArgs[MAX_TAKARO_MESSAGE_LENGTH];
  if (!request.PtrTryGetString(pointer, rawArgs, sizeof(rawArgs))) {
    return false;
  }

  JSON args = JSON.Parse(rawArgs, false, false, JSON_READ_STOP_WHEN_DONE);
  if (args == null) {
    return false;
  }

  float x;
  float y;
  float z;
  bool found = (args.PtrTryGetFloat("/x", x) || args.PtrTryGetFloat("/position/x", x))
    && (args.PtrTryGetFloat("/y", y) || args.PtrTryGetFloat("/position/y", y))
    && (args.PtrTryGetFloat("/z", z) || args.PtrTryGetFloat("/position/z", z));

  if (found) {
    target[0] = x;
    target[1] = y;
    target[2] = z;
  }

  delete args;
  return found;
}

bool IsCommandAllowed(const char[] command)
{
  if (command[0] == '\0') {
    return false;
  }

  char exactPolicy[MAX_COMMAND_POLICY_LENGTH];
  g_CvarCommandAllowlistExact.GetString(exactPolicy, sizeof(exactPolicy));
  if (PolicyContainsExact(exactPolicy, command)) {
    return true;
  }

  char prefixPolicy[MAX_COMMAND_POLICY_LENGTH];
  g_CvarCommandAllowlistPrefixes.GetString(prefixPolicy, sizeof(prefixPolicy));
  if (PolicyContainsPrefix(prefixPolicy, command)) {
    return true;
  }

  return false;
}

bool PolicyContainsExact(const char[] policy, const char[] command)
{
  char entries[32][128];
  int count = ExplodeString(policy, ";", entries, sizeof(entries), sizeof(entries[]));

  for (int i = 0; i < count; i++) {
    TrimString(entries[i]);
    if (entries[i][0] != '\0' && StrEqual(entries[i], command, false)) {
      return true;
    }
  }

  return false;
}

bool PolicyContainsPrefix(const char[] policy, const char[] command)
{
  char entries[32][128];
  int count = ExplodeString(policy, ";", entries, sizeof(entries), sizeof(entries[]));

  for (int i = 0; i < count; i++) {
    TrimString(entries[i]);
    if (entries[i][0] == '\0') {
      continue;
    }

    if (StrContains(command, entries[i], false) == 0) {
      return true;
    }
  }

  return false;
}

// Session file: one section per online human player, keyed by gameId, with platformId and name.
// The server process can end without OnClientDisconnect (crash, kill, container stop); the next
// start then sends the player-disconnected Takaro never got, so no session stays open.
void RecordSession(int client)
{
  if (IsFakeClient(client)) {
    return;
  }
  char key[16];
  ClientKey(client, key, sizeof(key));
  char gameId[64];
  char platformId[80];
  char name[MAX_NAME_LENGTH];
  if (!g_PlayerSteamIds.GetString(key, gameId, sizeof(gameId))
      || !g_PlayerPlatformIds.GetString(key, platformId, sizeof(platformId))
      || !g_PlayerNames.GetString(key, name, sizeof(name))) {
    return;
  }

  char path[PLATFORM_MAX_PATH];
  BuildPath(Path_SM, path, sizeof(path), TAKARO_SESSIONS_FILE);
  KeyValues kv = new KeyValues("sessions");
  kv.ImportFromFile(path);
  kv.SetString("account", g_EventAccount);
  kv.JumpToKey(gameId, true);
  kv.SetString("platformId", platformId);
  kv.SetString("name", name);
  kv.Rewind();
  kv.ExportToFile(path);
  delete kv;
}

void ForgetSession(const char[] gameId)
{
  char path[PLATFORM_MAX_PATH];
  BuildPath(Path_SM, path, sizeof(path), TAKARO_SESSIONS_FILE);
  KeyValues kv = new KeyValues("sessions");
  if (kv.ImportFromFile(path) && kv.JumpToKey(gameId)) {
    kv.DeleteThis();
    kv.Rewind();
    kv.ExportToFile(path);
  }
  delete kv;
}

bool IsGameIdInGame(const char[] gameId)
{
  for (int client = 1; client <= MaxClients; client++) {
    if (!IsClientInGame(client) || IsFakeClient(client)) {
      continue;
    }
    char id[64];
    if (GetClientSteamId64(client, id, sizeof(id)) && StrEqual(id, gameId)) {
      return true;
    }
  }
  return false;
}

void CloseStaleSessions()
{
  char path[PLATFORM_MAX_PATH];
  BuildPath(Path_SM, path, sizeof(path), TAKARO_SESSIONS_FILE);
  KeyValues kv = new KeyValues("sessions");
  KeyValues kept = new KeyValues("sessions");
  int closed = 0;
  // Sessions of another Takaro account (or of none) are not closed on this one. A file without an
  // account comes from an older plugin version and is taken as this account's.
  bool collects = CollectsPlayerData();
  if (collects) {
    SyncEventAccount();
  }
  kept.SetString("account", g_EventAccount);
  char account[72];
  bool imported = kv.ImportFromFile(path);
  kv.GetString("account", account, sizeof(account), g_EventAccount);
  if (imported && collects && StrEqual(account, g_EventAccount) && kv.GotoFirstSubKey()) {
    do {
      char gameId[64];
      char platformId[80];
      char name[MAX_NAME_LENGTH];
      kv.GetSectionName(gameId, sizeof(gameId));
      kv.GetString("platformId", platformId, sizeof(platformId));
      kv.GetString("name", name, sizeof(name));
      if (IsGameIdInGame(gameId)) {
        kept.JumpToKey(gameId, true);
        kept.SetString("platformId", platformId);
        kept.SetString("name", name);
        kept.GoBack();
        continue;
      }

      JSONObject data = new JSONObject();
      JSONObject player = new JSONObject();
      SetPlayerIdentity(player, gameId, platformId);
      player.SetString("name", name);
      data.Set("player", player);
      EmitGameEvent("player-disconnected", data);
      delete data;
      delete player;
      closed++;
    } while (kv.GotoNextKey());
  }
  delete kv;

  kept.Rewind();
  kept.ExportToFile(path);
  delete kept;
  if (closed > 0) {
    LogMessage("[Takaro] Closed %d session(s) left open by the previous server run", closed);
  }

  // A plugin (re)load while players are on: record them, as their connect event ran before.
  for (int client = 1; collects && client <= MaxClients; client++) {
    if (IsClientInGame(client) && !IsFakeClient(client) && IsClientAuthorized(client)) {
      CacheClientIdentity(client);
      RecordSession(client);
      char gameId[64];
      char name[MAX_NAME_LENGTH];
      if (GetClientSteamId64(client, gameId, sizeof(gameId))) {
        GetClientName(client, name, sizeof(name));
        g_OpenSessions.SetString(gameId, name);
      }
    }
  }
}

void EmitPlayerDisconnected(const char[] gameId, const char[] platformId, const char[] name)
{
  JSONObject data = new JSONObject();
  JSONObject player = new JSONObject();
  SetPlayerIdentity(player, gameId, platformId);
  player.SetString("name", name);
  data.Set("player", player);
  EmitGameEvent("player-disconnected", data);
  delete data;
  delete player;
}

public Action Event_PlayerDisconnect(Event event, const char[] eventName, bool dontBroadcast)
{
  int client = GetClientOfUserId(event.GetInt("userid"));
  if (client == 0 || IsFakeClient(client)) {
    return Plugin_Continue;
  }
  char gameId[64];
  if (!GetClientSteamId64(client, gameId, sizeof(gameId))) {
    return Plugin_Continue;
  }
  char name[MAX_NAME_LENGTH];
  if (!g_OpenSessions.GetString(gameId, name, sizeof(name))) {
    return Plugin_Continue; // left before the connect was sent
  }
  g_OpenSessions.Remove(gameId);
  ForgetSession(gameId);

  char platformId[80];
  Format(platformId, sizeof(platformId), "steam:%s", gameId);
  EmitPlayerDisconnected(gameId, platformId, name);
  return Plugin_Continue;
}

// Reads the shipped icon once at start. The revision is derived from the bytes, so Takaro only fetches the
// icon again when the file changes.
void LoadGameIcon()
{
  g_IconBytes = 0;
  g_IconBase64[0] = '\0';
  char path[PLATFORM_MAX_PATH];
  BuildPath(Path_SM, path, sizeof(path), TAKARO_ICON_FILE);
  int size = FileSize(path);
  if (size <= 0 || size > TAKARO_ICON_MAX_BYTES) {
    if (size > TAKARO_ICON_MAX_BYTES) {
      LogError("[Takaro] %s is larger than %d bytes; the game icon is not sent", path, TAKARO_ICON_MAX_BYTES);
    }
    return;
  }
  File file = OpenFile(path, "rb");
  if (file == null) {
    return;
  }
  int[] bytes = new int[size];
  int read = file.Read(bytes, size, 1);
  delete file;
  if (read != size) {
    return;
  }

  static const char alphabet[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
  int out = 0;
  for (int i = 0; i < size; i += 3) {
    int b0 = bytes[i] & 0xFF;
    int b1 = i + 1 < size ? bytes[i + 1] & 0xFF : 0;
    int b2 = i + 2 < size ? bytes[i + 2] & 0xFF : 0;
    g_IconBase64[out++] = alphabet[b0 >> 2];
    g_IconBase64[out++] = alphabet[((b0 & 0x03) << 4) | (b1 >> 4)];
    g_IconBase64[out++] = i + 1 < size ? alphabet[((b1 & 0x0F) << 2) | (b2 >> 6)] : '=';
    g_IconBase64[out++] = i + 2 < size ? alphabet[b2 & 0x3F] : '=';
  }
  g_IconBase64[out] = '\0';
  // Takaro checks the revision against the bytes: the first 12 hex characters of their sha256.
  int digest[8];
  Sha256(bytes, size, digest);
  FormatEx(g_IconRevision, sizeof(g_IconRevision), "%08x%04x", digest[0], (digest[1] >>> 16) & 0xFFFF);
  g_IconBytes = size;
}

void HandleGetGameIcon(const char[] requestId)
{
  if (g_IconBytes == 0) {
    SendErrorResponse(requestId, "unsupported", "No game icon is installed (" ... TAKARO_ICON_FILE ... ").");
    return;
  }
  JSONObject icon = new JSONObject();
  icon.SetString("revision", g_IconRevision);
  icon.SetString("data", g_IconBase64);
  RespondSuccess(requestId, icon);
}

int Sha256Rotr(int x, int n)
{
  return (x >>> n) | (x << (32 - n));
}

// SHA-256 of bytes (each 0-255) into eight 32-bit words, for the icon revision.
void Sha256(const int[] bytes, int size, int digest[8])
{
  static const int k[64] = {
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2
  };
  digest[0] = 0x6a09e667; digest[1] = 0xbb67ae85; digest[2] = 0x3c6ef372; digest[3] = 0xa54ff53a;
  digest[4] = 0x510e527f; digest[5] = 0x9b05688c; digest[6] = 0x1f83d9ab; digest[7] = 0x5be0cd19;

  // message + 0x80 + zero padding + 64-bit big-endian bit length, in 64-byte blocks
  int total = ((size + 9 + 63) / 64) * 64;
  int w[64];
  for (int block = 0; block < total; block += 64) {
    for (int i = 0; i < 16; i++) {
      int word = 0;
      for (int j = 0; j < 4; j++) {
        int index = block + i * 4 + j;
        int value;
        if (index < size) {
          value = bytes[index] & 0xFF;
        } else if (index == size) {
          value = 0x80;
        } else if (index >= total - 4) {
          // the bit length; its high 32 bits are zero for any file under 512 MB
          value = ((size << 3) >>> ((total - 1 - index) * 8)) & 0xFF;
        } else {
          value = 0;
        }
        word = (word << 8) | value;
      }
      w[i] = word;
    }
    for (int i = 16; i < 64; i++) {
      int s0 = Sha256Rotr(w[i - 15], 7) ^ Sha256Rotr(w[i - 15], 18) ^ (w[i - 15] >>> 3);
      int s1 = Sha256Rotr(w[i - 2], 17) ^ Sha256Rotr(w[i - 2], 19) ^ (w[i - 2] >>> 10);
      w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }
    int a = digest[0], b = digest[1], c = digest[2], d = digest[3];
    int e = digest[4], f = digest[5], g = digest[6], h = digest[7];
    for (int i = 0; i < 64; i++) {
      int t1 = h + (Sha256Rotr(e, 6) ^ Sha256Rotr(e, 11) ^ Sha256Rotr(e, 25)) + ((e & f) ^ (~e & g)) + k[i] + w[i];
      int t2 = (Sha256Rotr(a, 2) ^ Sha256Rotr(a, 13) ^ Sha256Rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
      h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
    }
    digest[0] += a; digest[1] += b; digest[2] += c; digest[3] += d;
    digest[4] += e; digest[5] += f; digest[6] += g; digest[7] += h;
  }
}
