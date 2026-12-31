#!/usr/bin/env node
// Source-level contract checks for one Source game served by the shared SourceMod plugin:
// every Takaro action and event in the game-neutral core, the cvars, the wire shapes, the game
// adapter contract and the capabilities.json the game declares.
//
//   node games/source-sm/tests/validate-static.mjs <game>      (l4d2, css)
//
// The compile itself (zero warnings allowed) runs in the release build.
import { readFileSync, existsSync } from "node:fs";
import { join, resolve } from "node:path";

const GAMES = {
  l4d2: {
    name: "Left 4 Dead 2",
    gameDir: "left4dead2",
    events: ['HookEvent("infected_death"', 'HookEvent("witch_killed"'],
    minItems: 40,
    itemCodes: ['"autoshotgun"', '"first_aid_kit"', '"vomitjar"', '"katana"'],
    entityCodes: ['"tank"', '"witch"', '"infected"'],
  },
  css: {
    name: "Counter-Strike: Source",
    gameDir: "cstrike",
    events: ['HookEvent("hostage_killed"'],
    minItems: 25,
    itemCodes: ['"ak47"', '"awp"', '"kevlar"', '"money"'],
    entityCodes: ['"bot_t"', '"bot_ct"', '"hostage"'],
  },
};

const game = process.argv[2];
if (!GAMES[game]) {
  console.error(`usage: validate-static.mjs <${Object.keys(GAMES).join("|")}>`);
  process.exit(2);
}
const spec = GAMES[game];
const plugin = `takaro_${game}`;

const sharedRoot = resolve(new URL("..", import.meta.url).pathname);
const repoRoot = resolve(sharedRoot, "../..");
const projectRoot = join(repoRoot, "games", game);
const coreScripting = join(sharedRoot, "scripting");
const gameScripting = join(projectRoot, "mod", "addons", "sourcemod", "scripting");

const paths = {
  core: join(coreScripting, "takaro_source_core.inc"),
  chat: join(coreScripting, "takaro_source_chat.inc"),
  reconnect: join(coreScripting, "takaro_source_reconnect.inc"),
  adapterContract: join(coreScripting, "takaro_source_adapter.inc"),
  plugin: join(gameScripting, `${plugin}.sp`),
  catalog: join(gameScripting, `${plugin}_catalog.inc`),
  config: join(projectRoot, "mod", "cfg", "sourcemod", `${plugin}.cfg`),
  readme: join(projectRoot, "README.md"),
  capabilities: join(projectRoot, "capabilities.json"),
  connector: join(projectRoot, "connector.json"),
  version: join(projectRoot, "version.txt"),
  wrapper: join(projectRoot, "scripts", "build-release.sh"),
  build: join(sharedRoot, "scripts", "build-release.sh"),
  chatTest: join(sharedRoot, "tests", "takaro_source_chat_test.sp"),
  reconnectTest: join(sharedRoot, "tests", "takaro_source_reconnect_test.sp"),
  banTimeTest: join(sharedRoot, "tests", "takaro_source_bantime_test.sp"),
};

const failures = [];
function assert(condition, message) {
  if (!condition) failures.push(message);
}
for (const path of Object.values(paths)) {
  assert(existsSync(path), `missing required file: ${path.replace(`${repoRoot}/`, "")}`);
}
if (failures.length) {
  console.error(`${spec.name} static validation failed:`);
  for (const failure of failures) console.error(`- ${failure}`);
  process.exit(1);
}

const read = (path) => readFileSync(path, "utf8");
const core = read(paths.core);
const gamePlugin = read(paths.plugin);
const catalog = read(paths.catalog);
const chatHelpers = read(paths.chat);
const reconnect = read(paths.reconnect);
const contract = read(paths.adapterContract);
const config = read(paths.config);
const readme = read(paths.readme);
const capabilities = JSON.parse(read(paths.capabilities));
const connector = JSON.parse(read(paths.connector));
const version = read(paths.version).trim();
const build = read(paths.build);
const all = `${core}\n${gamePlugin}\n${catalog}`;

// -- the game plugin ---------------------------------------------------------------------------
assert(gamePlugin.includes(`#define TAKARO_GAME_ID "${game}"`), `${plugin}.sp must define TAKARO_GAME_ID "${game}"`);
assert(gamePlugin.includes(`#define TAKARO_GAME_NAME "${spec.name}"`), `${plugin}.sp must define TAKARO_GAME_NAME "${spec.name}"`);
assert(gamePlugin.includes('#include "takaro_source_core.inc"'), `${plugin}.sp must include the shared core`);
assert(gamePlugin.includes(`#include "${plugin}_catalog.inc"`), `${plugin}.sp must include its catalog`);
{
  const match = gamePlugin.match(/^#define PLUGIN_VERSION "([^"]*)" \/\/ x-release-please-version$/m);
  assert(match, `${plugin}.sp must carry PLUGIN_VERSION with the x-release-please-version marker`);
  assert(match && match[1] === version, `PLUGIN_VERSION (${match && match[1]}) must equal version.txt (${version})`);
}
// Every adapter hook the core calls is defined by the game, with the documented signature.
for (const [, signature] of contract.matchAll(/^\/\/\s+((?:void|bool) Adapter_\w+\([^)]*\))/gm)) {
  const name = signature.match(/Adapter_\w+/)[0];
  assert(gamePlugin.includes(name + "("), `${plugin}.sp must implement ${signature}`);
  assert(core.includes(name + "("), `the core must call ${name}`);
}
for (const hook of spec.events) {
  assert(gamePlugin.includes(hook), `${plugin}.sp must hook ${hook.slice(11)}`);
}
for (const code of spec.itemCodes) {
  assert(catalog.includes(code), `the ${game} item catalog must list ${code}`);
}
for (const code of spec.entityCodes) {
  assert(catalog.includes(code), `the ${game} entity catalog must list ${code}`);
}
// The catalogue sent to Takaro: parallel code and name arrays, names human, never codes.
function stringArray(source, suffix) {
  const match = source.match(new RegExp(`const char g_\\w+${suffix}\\[[^\\]]*\\]\\[\\] = \\{([\\s\\S]*?)\\};`));
  if (!match) return null;
  const body = match[1].replace(/\/\/.*$/gm, "");
  return [...body.matchAll(/"([^"]*)"/g)].map((m) => m[1]);
}
for (const kind of ["Item", "Entity"]) {
  const codes = stringArray(catalog, `${kind}Codes`);
  const names = stringArray(catalog, `${kind}Names`);
  assert(codes && names, `the ${game} catalog must hold g_*${kind}Codes and g_*${kind}Names arrays`);
  if (!codes || !names) continue;
  assert(codes.length === names.length, `${kind} codes (${codes.length}) and names (${names.length}) must pair up`);
  assert(new Set(codes).size === codes.length, `${kind} codes must be unique`);
  const raw = names.filter((name, i) => !name || name === codes[i] || /^[a-z0-9_]+$/.test(name));
  assert(raw.length === 0, `${kind} names must be human names, not codes: ${raw.join(", ")}`);
  if (kind === "Item") {
    assert(codes.length >= spec.minItems, `the ${game} catalog must hold at least ${spec.minItems} items, found ${codes.length}`);
  }
}
assert(!/Left4DHooks|left4dhooks|GameData\(|LoadGameConfigFile|SDKCall\(|DHook/.test(all), "the plugin must use SourceMod core only: no gamedata signatures, SDKCall or DHooks");
// Takaro positions are whole numbers, so a saved spot can sit inside the floor: teleport must lift it to a free hull.
assert(/FindFreeTeleportSpot\(client, target, spot\);\s*TeleportEntity\(client, spot,/.test(core), "teleportPlayer must move the player to a free hull spot (FindFreeTeleportSpot), not the raw target");

// -- actions and events ------------------------------------------------------------------------
const actions = [
  "testReachability", "getPlayers", "getPlayer", "sendMessage", "executeConsoleCommand",
  "getPlayerLocation", "teleportPlayer", "kickPlayer", "banPlayer", "unbanPlayer", "listBans",
  "shutdown", "getPlayerInventory", "giveItem", "listItems", "listEntities", "listLocations",
  "getMapInfo", "getMapTile",
];
for (const action of actions) {
  assert(core.includes(`"${action}"`), `core does not handle action ${action}`);
  assert(capabilities.functions[action], `capabilities missing function ${action}`);
}
for (const event of ["player-connected", "player-disconnected", "chat-message", "player-death", "entity-killed", "log"]) {
  assert(core.includes(`EmitGameEvent("${event}"`), `core never emits ${event}`);
  assert(capabilities.events[event], `capabilities missing event ${event}`);
}

// -- cvars -------------------------------------------------------------------------------------
const configCvars = [
  "ws_url", "server_name", "identity_token", "registration_token", "include_bots", "reconnect_min_ms",
  "reconnect_max_ms", "command_allowlist_exact", "command_allowlist_prefixes", "shutdown_enabled",
  "server_chat_name", "keep_awake",
];
for (const cvar of [...configCvars, "protocol"]) {
  assert(core.includes(`TAKARO_CVAR("${cvar}")`), `core missing cvar ${cvar}`);
}
for (const cvar of configCvars) {
  assert(new RegExp(`^${plugin}_${cvar} "`, "m").test(config), `config template missing ${plugin}_${cvar}`);
}
assert(core.includes('#define TAKARO_PLUGIN_NAME "takaro_" ... TAKARO_GAME_ID'), "cvars, config and logs must be named takaro_<game>");
assert(core.includes("AutoExecConfig(true, TAKARO_PLUGIN_NAME)"), "the config file must be cfg/sourcemod/takaro_<game>.cfg");
assert(/^\w+_reconnect_max_ms "60000"/m.test(config) && core.includes('TAKARO_CVAR("reconnect_max_ms"), "60000"'), "the backoff cap defaults to 60 s");
assert(!config.match(/token_[A-Za-z0-9]|eyJ[A-Za-z0-9_-]+/), "the config template appears to contain a secret token");
assert(/_command_allowlist_exact "status"/.test(config) && /_shutdown_enabled "0"/.test(config), "the config template must default to the status-only allowlist and shutdown off");
assert(core.includes('FindConVar("sv_hibernate_when_empty")'), "keep_awake must hold sv_hibernate_when_empty at 0, or plugin timers stop on an empty server");

// -- hooks -------------------------------------------------------------------------------------
for (const hook of [
  "public void OnClientPostAdminCheck(int client)", "OnClientDisconnect", "AddCommandListener(Command_Say",
  "AddCommandListener(Command_TeamSay", 'HookEvent("player_death"', "EmitLogEvent(",
]) {
  assert(core.includes(hook), `core missing hook ${hook}`);
}

// -- wire shapes -------------------------------------------------------------------------------
assert(core.includes("new WebSocket(url, WebSocket_JSON)"), "the core must use ProjectSky JSON WebSocket mode");
assert(core.includes("JSON.Parse(") && core.includes("WriteJSON("), "the core must read and write JSON through the extensions");
assert(core.includes('message.Set("payload", data)'), "identify must wrap connector fields in a payload object");
assert(core.includes('data.SetString("game", TAKARO_GAME_ID)') && core.includes('connector.SetString("name", "takaro-" ... TAKARO_GAME_ID)') && core.includes('connector.SetString("version", PLUGIN_VERSION)'), "identify must name the game and the connector (game profile)");
assert(core.includes('profile.SetString("name", "game.profile")'), "the manifest must advertise game.profile");
assert(core.includes('"items.give"'), "the manifest must declare giveItem (items.give)");
assert(core.includes('{\\"type\\":\\"gameEvent\\",\\"payload\\":{\\"type\\":\\"%s\\",\\"data\\":%s}}'), "v0 gameEvent must wrap event type/data in a payload object");
assert(core.includes('\\"streamId\\":\\"%s\\",\\"seq\\":%d'), "v1 gameEvent must carry streamId and seq");
assert(core.includes('"eventAck"') && core.includes("HandleEventAck"), "v1 events must be confirmed by eventAck");
assert(core.includes('data.Set("protocolVersions", versions)') && core.includes('data.Set("capabilities", capabilities)'), "identify must offer protocol versions and the capability manifest");
assert(core.includes('positions.SetString("name", "events.player-positions")') && core.includes('parameters.SetInt("intervalSeconds", 3)'), "the v1 manifest must advertise three-second position snapshots");
assert(core.includes("if (!g_Identified || g_ProtocolVersion != 1)") && core.includes("Timer_PlayerPositions"), "position snapshots must require an identified v1 session");
assert(core.includes('entry.SetString("gameId", gameId)') && core.includes('entry.Set("position", position)'), "position entries must carry a stable gameId and the current position");
assert(core.includes("Format(g_PositionStreamId") && core.includes('payload.SetString("streamId", g_PositionStreamId)'), "transient positions need a fresh stream on each identify");
assert(!core.includes('response.SetBool("success"'), "responses must not set top-level success fields");
{
  const v1Start = core.indexOf("void SendErrorResponseV1(");
  const v1End = core.indexOf("\nvoid ", v1Start + 1);
  const outsideV1 = core.slice(0, v1Start) + core.slice(v1End);
  assert(v1Start !== -1 && core.slice(v1Start, v1End).includes('response.Set("error", error)'), "v1 errors must be { error: { code, message } }");
  assert(!outsideV1.includes('response.Set("error"'), "v0 errors must be encoded in the response payload");
}
assert(core.includes('payload.SetString("errorCode"'), "error responses must include payload.errorCode");
assert(core.includes('result.SetBool("connectable", true)'), "testReachability must return payload.connectable");
assert(core.includes('data.SetString("msg", message)'), "log events must include data.msg");
assert(!core.includes('data.SetString("level"') && !core.includes('data.SetString("message", message)'), "log events carry msg only (EventLogLine)");
assert(core.includes('data.SetString("msg", text)') && core.includes('data.SetString("channel"'), "chat-message events must include data.msg and data.channel");
assert(!core.includes('data.SetString("message", text)') && !core.includes('data.SetBool("teamOnly"'), "chat-message events carry only channel/player/recipient/msg");
assert(core.includes('data.Set("position", position)'), "chat should carry the sender's live position");
assert(core.includes('HookUserMessage(GetUserMessageId("SayText2"), UserMsg_SayText2)') && core.includes("ConfirmsPlayerChat(format"), "player chat must wait for the game's SayText2, so rate-limited or blocked chat is not reported");
{
  const handler = core.slice(core.indexOf("Action HandleChatCommand("), core.indexOf("public Action UserMsg_SayText2("));
  assert((handler.match(/EmitChatMessage\(/g) || []).length === 1 && handler.includes("if (IsFakeClient(client)) {\n    EmitChatMessage("), "the say listener emits directly only for bots");
}
{
  const start = core.indexOf("void EmitEntityKilled(");
  const killed = core.slice(start, core.indexOf("\n}\n", start));
  // Takaro validates events with forbidNonWhitelisted: any field beyond player/entity/weapon/position/msg drops the event.
  const keys = [...killed.matchAll(/data\.Set(?:String|Int|Float|Bool)?\("([^"]+)"/g)].map((m) => m[1]);
  assert(start !== -1 && keys.includes("entity") && keys.includes("weapon"), "entity-killed must send entity and weapon display names");
  assert(keys.every((k) => ["player", "entity", "weapon", "position", "msg"].includes(k)), `entity-killed must only send fields Takaro accepts, got ${keys.join(",")}`);
  assert(core.includes("Adapter_BotEntityName(") && core.includes("Adapter_KillWeaponName("), "a bot killed by a player must be reported through the adapter's entity and weapon names");
}
assert(!core.includes('data.SetString("timestamp"'), "events must not carry a local-time timestamp; Takaro stamps events itself");

// -- reconnect policy --------------------------------------------------------------------------
assert(core.includes('#include "takaro_source_reconnect.inc"'), "the core must use the shared reconnect policy");
assert(core.includes("g_WebSocket.AutoReconnect = false;") && !core.includes("MinReconnectWait"), "the extension's automatic reconnection must stay off");
assert(core.includes("ReconnectDelayMs(g_FailureStreak") && core.includes("NextFailureStreak(g_FailureStreak"), "reconnect waits must come from ReconnectDelayMs and the failure streak");
assert(core.includes("INBOUND_TIMEOUT_SECONDS") && core.includes('WriteString("{\\"type\\":\\"ping\\"}")'), "a silent link must be detected by heartbeat and inbound timeout");
assert(/#define RECONNECT_FAST_MIN_MS 250\b/.test(reconnect) && /#define RECONNECT_FAST_JITTER_MS 750\b/.test(reconnect), "the first retry after a stable session must stay within 0.25-1.0 s");
assert(build.includes("tests\"/*_test.sp") || build.includes("tests/*_test.sp"), "the release build must compile the unit-test plugins");

// -- bans and event safety ---------------------------------------------------------------------
assert(core.includes('#include "takaro_source_bantime.inc"') && !core.includes("ParseTime("), "ban end times must be read by ParseBanTime, never SourceMod's throwing 32-bit ParseTime");
assert(/if \(found < 0\) \{[\s\S]{0,120}return -1;/.test(core) && /BanTime_Invalid\) \{\s*return -1;/.test(core), "only an absent or null expiresAt may be a permanent ban; other types and unreadable dates are refused");
assert(/bool SaveBans\(\)/.test(core) && core.includes("if (!SaveBans()) {"), "ban and unban must answer an error when the ledger cannot be written");
assert(core.includes("MarkBansUnreadable(") && (core.match(/if \(g_BansUnreadable\) \{\s*RespondBansUnreadable\(requestId\);/g) || []).length === 3, "an unreadable ledger must be copied aside and refuse ban, unban and listBans");
assert(/void EmitGameEvent\([^)]*\)\s*\{\s*if \(!CollectsPlayerData\(\)\) \{\s*return;\s*\}\s*SyncEventAccount\(\);/.test(core), "no event may be queued without a registration token, and a changed account must drop the queue");

// -- actions -----------------------------------------------------------------------------------
assert(core.includes("IsCommandAllowed"), "executeConsoleCommand must enforce the allowlist");
assert(core.includes('ServerCommand("quit")'), "shutdown must map to quit, gated by the shutdown cvar");
assert(/if \(g_CvarShutdownEnabled\.BoolValue\) \{\s*JSONObject capability[\s\S]{0,80}"server\.shutdown"/.test(core), "server.shutdown is declared only when the shutdown cvar is on");
assert(core.includes("GetClientAuthId(client, AuthId_SteamID64") && core.includes("steam:%s"), "players must be identified by SteamID64 and steam:<steam64> platform ids");
assert(core.includes('"SOURCE_%d"'), "insecure LAN clients without Steam auth keep a fallback id");
assert(core.includes("ResolveClientIdentity(client, gameId") && core.includes("StrEqual(platformId, rawIdentifier"), "player actions must resolve the same gameId/steamId/platformId tuple getPlayers emits");
assert(core.includes("g_PlayerPlatformIds.SetString(key, platformId)") && core.includes("g_PlayerPlatformIds.GetString"), "disconnect events must reuse the cached platformId");
assert(core.includes("ResolveRecipientFromRequest") && core.includes("/args/opts/recipient/gameId"), "sendMessage must support opts.recipient");
assert(core.includes("if (recipient < 0) {") && core.includes("return client > 0 ? client : -1;"), "sendMessage to an offline recipient must be refused, never broadcast");
assert(core.includes("ExtractSenderNameOverride") && core.includes("/args/opts/senderNameOverride"), "sendMessage must support opts.senderNameOverride");
assert(core.includes('#include "takaro_source_chat.inc"') && chatHelpers.includes('#define TAKARO_CHAT_DEFAULT_SENDER "Takaro"'), "without a sender name, Takaro messages keep the [Takaro] prefix");
{
  const send = core.slice(core.indexOf("void HandleSendMessage("), core.indexOf("bool PtrTryGetArg("));
  assert(send.includes("ResolveServerChatName(senderNameOverride, configuredName") && send.includes("FormatServerChatMessage("), "sendMessage must render the sender through takaro_source_chat.inc");
  assert(send.includes('PrintToChat(recipient, "%s", line)') && send.includes('PrintToChatAll("%s", line)'), "global and private messages must print the same rendered line");
}
assert(core.includes('ServerCommand("banid %d %s"') && core.includes('ServerCommand("removeid %s"'), "ban and unban must route through the engine banid/removeid commands");
assert(core.includes("IsSteamId64") && core.includes("SteamId64ToSteam2") && core.includes("SOURCE_*/BOT_* fallback ids are not safe to ban"), "banPlayer must refuse fallback ids and convert SteamID64 to Source auth");
assert(core.includes("HandleListBans") && core.includes("g_TakaroBans.Snapshot()"), "listBans must expose connector-managed bans");
assert(core.includes("SaveBans()") && core.includes("LoadAndApplyBans()") && core.includes("TAKARO_BANS_FILE"), "the ban ledger must persist across restarts");
assert(core.includes("cfg/banned_user.cfg") && core.includes("Steam2ToSteamId64"), "listBans must include permanent bans made outside Takaro");
assert(core.includes("HandleGiveItem") && core.includes("Adapter_GiveItem(client, code, amount, error"), "giveItem must go through the game adapter");
assert(core.includes("HandleGetMapInfo") && core.includes('info.SetBool("enabled", false)'), "getMapInfo must return a disabled MapInfoDTO");
assert(core.includes('StrEqual(action, "getMapTile")') && core.includes("iVBORw0KGgo"), "getMapTile must return a transparent placeholder tile");
assert(core.includes('item.SetString("code", code)') && core.includes('item.SetString("name", name)'), "item DTOs must carry code and name");
assert(!all.includes("child_process") && !/\bnode /.test(all), "the plugin must not depend on a sidecar");

// -- docs and declarations ---------------------------------------------------------------------
assert(readme.includes("## What works") && readme.includes("## Install") && readme.includes("| ❌ |"), "README must hold the works table (including what does not work) and the install guide");
assert(readme.includes("Tested on Linux") && !/\bonly (on )?Linux\b|Linux only/i.test(readme), "README must say what was tested, not what is the only platform");
assert(!/\b(Windows or Linux|Linux or Windows)\b/.test(JSON.stringify(connector)), "connector.json must not claim an untested platform as supported");

function capabilityStatus(value) {
  return value && typeof value === "object" ? value.status : value;
}
const allowedStatuses = new Set(["implemented", "partial", "stub", "missing", "live-supported", "schema-fallback", "unsupported"]);
for (const section of ["functions", "events"]) {
  for (const [name, value] of Object.entries(capabilities[section])) {
    assert(allowedStatuses.has(capabilityStatus(value)), `invalid ${section} status for ${name}: ${capabilityStatus(value)}`);
  }
}
assert(capabilities.game === spec.name, `capabilities.game must be "${spec.name}"`);
assert(capabilities.architecture === "in-game mod", "architecture must be in-game mod");
assert(capabilities.takaroConnection === "outbound_websocket", "the Takaro connection must be outbound_websocket");
assert(capabilityStatus(capabilities.functions.giveItem) === "live-supported", "giveItem is implemented by the game adapter");
assert(capabilityStatus(capabilities.functions.getMapInfo) === "schema-fallback" && capabilityStatus(capabilities.functions.getMapTile) === "schema-fallback", "Source games have no map tiles");
assert(capabilityStatus(capabilities.functions.shutdown) === "schema-fallback", "shutdown is schema-fallback because it is disabled by default");
assert(Array.isArray(capabilities.knownGaps) && capabilities.knownGaps.length > 0, "capabilities must list known gaps");

if (failures.length) {
  console.error(`${spec.name} static validation failed:`);
  for (const failure of failures) console.error(`- ${failure}`);
  process.exit(1);
}
console.log(`OK: ${spec.name} static validation passed for ${paths.plugin.replace(`${repoRoot}/`, "")}`);
