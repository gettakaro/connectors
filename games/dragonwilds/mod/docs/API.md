# Takaro Dragonwilds plugin: native connector contract

The plugin is `libtakaro-dragonwilds.so`, loaded into `RSDragonwildsServer-Linux-Shipping` through
`LD_PRELOAD`. Since the native generation it **is** the connector: it holds the Takaro WebSocket
itself (outbound `wss://`, no inbound port) and there is no sidecar. The loopback HTTP API that the
0.2.x sidecar used is kept as an optional, authenticated diagnostics surface.

```
game hooks ──► event ring ──► bridge worker ──► durable outbox ──► transport worker ──► Takaro
                                   ▲  │                                    │
             log tail (raw lines) ─┘  └──► action worker ──► GameThread jobs ◄─ requests
```

Wire shapes are the 0.2.x sidecar's (`sidecar/src/dragonwilds/{adapter,mapping}.ts` was the parity
reference; `tests/native_behavior_parity.cpp` and `tests/native_full_bridge.py` pin them). State
files: `native-state.md`. Game-thread rules: `gamethread-policy.md`.

## Configuration

Each key is read from the game process environment (a non-empty value wins) or from `takaro.cfg` next to
the library (`TAKARO_CONFIG_FILE` overrides the path), the one config file; the connector creates it
when it is missing. Only the first four are re-read while the server runs.

| key | default | meaning |
|---|---|---|
| `TAKARO_WS_URL` | `wss://connect.takaro.io/` | Takaro WebSocket; must be `wss://` |
| `TAKARO_IDENTITY_TOKEN` | a new UUID, written into `takaro.cfg` | identity token (server identity in Takaro) |
| `TAKARO_REGISTRATION_TOKEN` | — | registration token, sent with `identify` when set (trimmed) |
| `Dragonwilds (<first 8 identity characters>)` | name sent with `identify`; last chat-sender fallback |
| `TAKARO_SENDER_NAME` | — | chat sender name (`TAKARO_SERVER_CHAT_NAME` is the alias) |
| `TAKARO_COMMAND_PREFIXES` | `/` | chat prefixes of silent native commands, separated by spaces; `none` turns them off and leaves `commands.native` out of `identify` |
| `TAKARO_CA_FILE` | `/etc/ssl/certs/ca-certificates.crt` | CA bundle; chain and host name are always verified |
| `TAKARO_RECONNECT_BASE_MS` / `TAKARO_RECONNECT_MAX_MS` | `2000` / `60000` | backoff for consecutive connect failures (2000..60000); the first retry after an established connection drops is always 0.1-0.5 s |
| `TAKARO_REQUEST_DEADLINE_MS` | `8500` | every Takaro request is answered within this (1000..9500); Takaro gives up at 10 s |
| `TAKARO_STATE_DIR` | `<data dir>` | connector state, see `native-state.md` |
| `TAKARO_CURSOR_FILE`, `TAKARO_ONLINE_FILE`, `TAKARO_BAN_FILE`, `TAKARO_KNOWN_PLAYERS_FILE` | in the state dir | 0.2.x file locations, see `native-state.md` |
| `DRAGONWILDS_LOG_TAIL` | `auto` | `auto`: the log tail takes over join/leave while the `players` capability is degraded; `always`; `never` |
| `DRAGONWILDS_LOG_EVENTS` | `filtered` | `log` events: `filtered` drops UE/EOS noise and every `Verbose`/`VeryVerbose` line; `all`; `none` |
| `DRAGONWILDS_LOG_RATE` | `40` | most `log` events forwarded per 30 s (Takaro rate-limits `log` at ~50 per 30 s per server); the rest are counted and summarised in one `[takaro] N server log line(s) not forwarded` line; `0` = unlimited |
| `DRAGONWILDS_LOG_FILE` | — | server log path; honoured only if it exists in the game process (it was the sidecar's mount path) |
| `TAKARO_LOG_PATH` | `<game>/Saved/Logs/RSDragonwilds.log` | server log path |
| `TAKARO_TICK_BUDGET_US` | `500` | game-thread job budget per tick (50..33000) |
| `TAKARO_PLUGIN_IDLE` | off | `1`: load, log one line, do nothing else (A/B arm) |
| `TAKARO_NATIVE_DISABLE` | off | `1`: no Takaro connection (hooks and pump still run) |
| `TAKARO_PLUGIN_TOKEN` | — | enables the diagnostic HTTP listener; not needed for Takaro |
| `TAKARO_PLUGIN_PORT` | `18890` | diagnostic listener port (loopback only) |
| `TAKARO_PLUGIN_DEBUG` | off | enables `/debug/*` and per-request logging |
| `TAKARO_WIRE_DEBUG` | off | `1` logs every Takaro frame (requests, responses, events, error frames; truncated to 1500 bytes), and who each chat line was sent to, to `plugin.log`; the identify frame is never logged |
| `TAKARO_SYM_PATH` | `<exe>.sym` | symbol database |
| `TAKARO_PLUGIN_DATA_DIR` | `<exe dir>/takaro` | `plugin.log`, `symcache.json`, `bans.json` |

`TAKARO_NATIVE_GATE=1` is a test-only transport mode (memory outbox, three actions); never use it in
an installation. `plugin.log` lines are redacted (`*Password`, `*Token`, `Ticket` values).

## Silent native commands

`src/native_commands.{h,cpp}`, protocol version 1, capability `commands.native`.

- Takaro sends its command catalog as `syncCommandCatalog` (`{revision, commands[]}`, a full snapshot);
  the answer has a `null` payload. The last snapshot stays in memory across reconnects, not across a
  server restart: until the first snapshot, every line is chat.
- The chat hook takes a line only when it starts with a prefix directly followed by a trigger or alias
  of the catalog (any letter case). The original `Server_SendChatMessage` is skipped and no
  `chat-message` is emitted. Every other line is untouched, including unknown commands.
- The sender comes from the chat component's owner, never from the message. A command whose sender
  cannot be read is dropped and logged, never shown in chat.
- The bridge thread splits the arguments like Takaro's chat parser and sends
  `{type:"commandInvocation", requestId, payload:{invocationId, player, trigger, args, revision}}`.
  Takaro answers `commandInvocationResponse` and sends every result itself as a private `sendMessage`.
- The connector answers privately only when Takaro does not: offline, refused, connection lost, no
  answer in 8 s, too long (32 arguments of 256 characters), or busy (4 waiting per player, 32 in
  total). A command is never queued for later or sent twice, and a late answer is dropped.
- `/health.native.commands` has the prefixes, the catalog revision and the counters. The arguments of
  `link` are never logged. The vanilla chat box has no autocomplete.

## Takaro protocol behaviour

- `identify` with the identity token (+ registration token, + name) on every new socket.
  `identifyResponse` is the moment the connector is live; a rejected identity closes the socket and
  reconnects with backoff.
- Reconnect (`src/reconnect_policy.h`): losing a connection that was identified and stayed up 10 s is
  retried after 0.1-0.5 s (random), so Takaro sees the server back within about 2 s. Only consecutive
  failures back off: `TAKARO_RECONNECT_BASE_MS` doubling to `TAKARO_RECONNECT_MAX_MS`, each delay a
  random point in its upper half; a stable session ends the streak. A dead link without a FIN or RST
  is noticed by the WebSocket ping every 5 s: two unanswered pings or 20 s without any inbound frame
  close it, and the fast retry follows. `plugin.log` records each close and the chosen delay. Takaro `ping` frames get `pong`; Takaro `error` frames are counted
  (`/health.native.protocolErrorCount`) and the last one is kept in `lastError` with tokens redacted.
- Requests: `payload.args` may be `[]`, `{}`, an object, `null` or a JSON-encoded string; nesting
  deeper than 64 is refused. Every request is answered once, by `requestId`, within
  `TAKARO_REQUEST_DEADLINE_MS` (a request still queued then is dropped unexecuted and answered with an
  error; a running one is answered with an error, finishes, and its late response is suppressed).
  Unknown action → error frame `Unknown Takaro action '<x>'`. Request ids over 128 bytes close the
  socket; duplicates are refused.
- Events: gameplay `gameEvent` frames are built by one whitelist (`NativeBehavior::MapEventData`) with
  exactly the keys Takaro's DTOs accept, plus `timestamp` (the moment the game produced it). They
  are admitted durably and sent only on an OPEN and identified socket. Version 0 confirms them by a
  pong after the write (F10, F20); version 1 uses `eventAck`. Unconfirmed gameplay events are re-sent
  after the next identify, also after a crash. Position snapshots use a separate replaceable,
  connection-scoped queue and are never replayed.
- Shutdown (`shutdown`, or `executeConsoleCommand shutdown`): the response is written and pong-
  confirmed first (bounded, 2 s), then the plugin saves (`CanSave` → `RequestSaveGame`) and sends
  itself `SIGTERM`. A response that cannot be written cancels the shutdown. Not gated, as in 0.2.x.
- Timed bans: Takaro never sends an unban for a timed ban. The connector lifts it at `expiresAt`
  (checked every second, across restarts), through the same unban path with a revision guard so a
  newer permanent ban is never lifted by an older schedule. Every ban mutation is journaled in
  `ban-intent.json` first and verified against both lists after a crash.
- Online reconcile: at identify and every 30 s, players Takaro was told are online but the game no
  longer lists get a `player-disconnected` (server crash with players connected). A connect admitted
  within the last 30 s is never undone by a reconcile read taken before it. A player the game listed
  on the previous pass of this process left while the leave hooks were watching, so the reconcile
  waits one more pass for their event instead of sending a second `player-disconnected`.

### Actions

| action | behaviour |
|---|---|
| `testReachability` | `{connectable:true, reason}`; `reason` is `null` when healthy, else `Dragonwilds plugin degraded` and/or `capabilities not ok: a=degraded, …` (`unimplemented` is not news) |
| `getPlayers` | online players only, IGamePlayer |
| `getPlayer` | online → the player; seen before → last-known record with `online:false`; never seen → `{gameId,name:gameId,epicOnlineServicesId,platformId,online:false}` built from the id (F7). Never `{}`, `null` or an error for a valid id |
| `getPlayerLocation` | `{x,y,z}`; within 60 s of a connect/disconnect event a failed lookup answers the last position or the origin (Takaro stores the event only when this succeeds) |
| `getPlayerInventory` | `[{code,name,amount}]` |
| `giveItem` | `item` / `itemCode` / `code` / `item.code` / `item.name` / `name`; `amount` (or `quantity`, default 1, must be > 0); `quality` ignored |
| `listItems` / `listEntities` / `listLocations` | bare arrays with display names |
| `executeConsoleCommand` | `CommandOutput`; a command the plugin refuses (unknown verb, bad arguments, `cheat`) is `{success:false, rawResult:"", errorMessage}` (F1), never an error frame |
| `sendMessage` | no recipient = everyone; `opts.recipient.{gameId,epicOnlineServicesId,steamId,platformId}` = that player; sender `opts.senderNameOverride` → `TAKARO_SENDER_NAME` → `TAKARO_SERVER_CHAT_NAME` → `TAKARO_SERVER_NAME` → `Server`, blank values skipped (`src/chat_sender.h`). Rendered under the receiving player's name as `[sender] text` |
| `teleportPlayer` | numeric `x,y,z` (numbers or numeric strings) or a named `target`; `yaw` optional; `dimension` ignored |
| `kickPlayer` | `reason` optional |
| `banPlayer` / `unbanPlayer` | plugin `bans.json` + `KnownPlayerList[].bIsBanned` + `PerformConfigSave` + `BanPlayer` when online, PostLogin kick on rejoin; `expiresAt` (ISO-8601 string or positive epoch ms; only absent or `null` = permanent; anything unreadable is `invalid_args` and bans nobody; a date already past answers success without a ban); an unban also removes the player from the game's login ban set (`FNetworkMatcherSession`, loaded at start-up) through its own `RequestRemoveBanPlayer`, so a player who was banned when the server started can rejoin without a restart |
| `listBans` | bare array `[{player, reason, expiresAt}]`; a scheduled timed ban the game no longer lists is still reported until it expires |
| `shutdown` | see above |

Every optional argument accepts absent, `null` or a wrong type (`""`, `0`, `false`, `[]`, `{}`); a
player is `{gameId}`, `{epicOnlineServicesId}`, `{steamId}`, `{platformId:"epic:…"}` or nested
`{player:{…}}` / `{playerRef:{…}}` (the full pog row).

### Events (wire)

| type | data |
|---|---|
| `player-connected` / `player-disconnected` | `{player}` |
| `chat-message` | `{msg, channel, player?, position?}` (`position` when the sender has a readable pawn) |
| `player-positions` | `{positions:[{gameId,position:{x,y,z,dimension}}], timestamp?}`; v1 manifest declares `intervalSeconds:3` |
| `player-death` | `{player, position?, attacker?, msg?}` (`msg` = `<name> was killed by <creature>`) |
| `entity-killed` | `{player, entity, weapon}` (`weapon` is a string, `""` when unresolved) |
| `log` | `{msg}` redacted: `*Password` values, `?p=<base64>`, `*Token`/`Ticket` values; a line mentioning a password in free text becomes `[redacted: line mentions a password]` |

IGamePlayer: `{gameId:<puid>, name:<character name>, platformId, steamId?, epicOnlineServicesId?, xboxLiveId?, ip?, ping?}`;
a Steam player has `steamId` and `platformId:"steam:<steamId>"`, everyone else `epicOnlineServicesId:<puid>` and
`platformId:"epic:<puid>"` (see Identity).

## Diagnostic HTTP surface (optional)

Off unless `TAKARO_PLUGIN_TOKEN` is set. Loopback only.
- HTTP/1.1, one short-lived thread per connection, every response closes it (`Connection: close`).
  Bodies are JSON (`Content-Type: application/json`), UTF-8.
- Every request needs `Authorization: Bearer <token>`; wrong or missing → `401 {"error":"unauthorized"}`.
- Errors are always `{"error":"<message>"}`:
  - `400` bad body or missing field · `404` unknown path or player not online · `405` known path,
    wrong method · `409` the game refused the action · `413` body over 1 MiB ·
    `501 {"error":"unimplemented", "capability":"..."}` · `503` the game thread is unavailable.
- The listener binds loopback only and retries every 5 s if the port is busy.
- The action endpoints below call the same handlers the bridge uses; ban changes made through them
  are picked up by the connector's expiry schedule within 2 s.

## Identity
`gameId` is the player's **EOS ProductUserId** (32 hex chars, lower case, shown at the bottom of the
in-game Settings screen). The game objects and the log carry only that id, so the plugin asks EOS
Connect for the accounts linked to it: `EOS_Connect_QueryProductUserIdMappings` with no local user
(the dedicated-server form), through the server's own EOS SDK. The plugin interposes
`EOS_Platform_Tick` (the server imports it from `libEOSSDK-Linux-Shipping.so`) only to learn the
platform handle. The answer takes a few hundred ms and is cached per PUID; `player-connected` waits
for it up to 15 s after login.
- Steam player: `steamId` = SteamID64, `platformId` = `steam:<steamId>` (the values every Steam
  connector sends), and **no** `epicOnlineServicesId`. Takaro keeps `steamId`,
  `epicOnlineServicesId` and `platformId` unique per domain and stores one EOS id per player. The
  PUID is specific to Dragonwilds, so it never matches a player across games, but it does collide:
  a player with a Steam profile from another game and an older Dragonwilds-only profile (created
  before the Steam ID was known) has the PUID on the second profile, and Takaro drops every event
  (seen live 2026-10-05). The PUID still travels as `gameId`.
- `xboxLiveId` = the linked XUID when EOS reports one; `platformId` stays `epic:<puid>`.
- Anyone else, or EOS unreachable: `epicOnlineServicesId` = PUID, `platformId` = `epic:<puid>`, no
  `steamId`. Never guessed. `name` is the in-game character name (from the server's `PlayerChar entered world` log line;
`ADominionPlayerState::GetCharacterDisplayName` is never called - it crashes the server).

## GET /health
```json
{"status":"ok","version":"0.2.0","bootId":"c07f7763cfbf47c9","pid":48,
 "gameBuild":"++dominion+staging-CL-240163","engineVersion":"5.6.1-240163",
 "buildId":"3b4ce30aed886594","uptimeMs":26709,
 "capabilities":{"gameThread":"ok","reflection":"ok","players":"unimplemented", ...},
 "capabilityDetails":{"players":"lane L3 not wired yet", ...},
 "symCache":{"path":"...","symPath":"...","buildId":"...","hit":true,"loadMs":0},
 "native":{"connection":{"state":"connected","identified":true,"epoch":1},
           "queues":{"inbound":0,"actions":0,"runningActions":0,"outbound":0,"outbox":0,"rawLogs":0,…},
           "deliveryLosses":0,"persistenceErrors":0,"banRecoveryPending":false,"banMetadataError":"",
           "outboxDurabilityPending":false,"rawLogLosses":0,"overloads":0,"prunedEvents":0,
           "confirmedSeq":330,"scanSeq":330,"lastError":"","requestCount":12,"lastRequestAction":"getPlayers",
           "protocolErrorCount":0,"deadlineAnswers":0,"stateVersion":1,"persistenceLastError":"",
           "behavior":{"knownPlayers":3,"onlinePlayers":1,"timedBans":0,"banPersistenceError":"",
                       "logTailOwnsConnections":false,"logParserError":"","lastError":""},
           "gate":{"experimental":false,"durableOutbox":true}},
 "diagnostics":{
   "sym":{"resolved":74,"wanted":74,"processEventSlot":77},
   "selfChecks":[{"check":"_init: sym=0xdc2dd90 elfSection=0xdc2dd90","ok":true}, ...],
   "reflect":{"objName":24,"classDefaultObject":272, ...,"validations":[{"check":"findFunctionNative","ok":true,"detail":"..."}]},
   "gameThread":{"installed":true,"how":"...","alive":true,"tickCount":698,"tickThreadId":47,
                 "tickThreadChanges":0,"approxHz":28.8,"jobsRun":2,"jobsTimedOut":0,"maxJobMs":9,"tickBudgetUs":500},
   "perf":{"windowMs":60000,"tick":{"count":1800,"avgUs":2.6,"p50Us":1.1,"p99Us":40,"maxUs":900,"hz":30,"budgetHits":0,…},
           "jobs":{…},"gameThreadEntries":{"count":12,"perSecond":0.2},
           "processEventFilter":{"calls":90000,"avgNs":60,"maxNs":4000,"hits":3,"cacheHits":89950,…},
           "eventHandlers":{…},"sweeps":{"housekeep.sweep":{"calls":12,"avgUs":800,…},"GET /players":{…}}},
   "pluginLogDropped":0,
   "http":{"port":18890,"requests":12,"unauthorized":2,"handlerErrors":0},
   "events":{"buffered":0,"latestSeq":0},
   "hooksInstalled":3,
   "resolved":[{"name":"UObject::ProcessEvent","rva":"0x4e3cf50","addr":"0x503cf50","how":"symcache",
                "hooked":false,"fired":0,"signature":"UObject::ProcessEvent(UFunction*, void*)",
                "records":37,"contiguous":true}, ...]}}
```
- `status` is `"ok"` only when every self-check passed, `reflection` is `ok`, the bridge is identified
  with Takaro and no persistence / ban-recovery / log-grammar error is pending; otherwise `"degraded"`.
  A degraded plugin keeps serving; the server is never affected.
- `capabilities` values are `"ok"`, `"degraded"` or `"unimplemented"`; the reason for a degrade is in
  `capabilityDetails`. `"ok"` means resolved/hooked, **not** proven — live proof lives in
  `context/games/dragonwilds/evidence/`.
- `bootId` is random per server process.
- `native` is the bridge's own health (`protocolErrorCount` counts Takaro error frames,
  `deadlineAnswers` requests answered by the deadline); `diagnostics` is informational. Do not code
  against their exact shape.

## GET /events?since=\<seq\>[&limit=\<n\>] (diagnostics; the bridge reads the same ring in-process)
```json
{"bootId":"c07f7763cfbf47c9","seq":328,"latestSeq":330,"truncated":false,
 "events":[{"seq":328,"type":"player-connected","data":{...},"ts":"2026-09-16T18:22:37.107Z"}]}
```
- Ring buffer of the last 5000 events. `seq` is monotonic, starts at 1, resets on restart.
- Returns events with `seq > since`, oldest first, capped at `limit` (default and maximum 5000).
- Pass the response `seq` back as the next `since`: it is the last returned event, or the current
  latest when nothing is new.
- `since > latestSeq` means the server restarted; reset to `0`.
- `truncated: true` means events between `since` and the oldest buffered event were dropped.
- Types: `player-connected`, `player-disconnected`, `chat-message`, `player-positions`, `player-death`, `entity-killed`,
  `log`. `player-positions` snapshots are captured on the game thread while a v1
  Takaro connection is identified. The next snapshot is sampled at least three seconds after Takaro
  acknowledges the previous one, so transport stalls cannot bunch receipts inside the declared interval.
  These connection-scoped snapshots are discarded on disconnect rather than replayed. Players without a spawned, readable pawn are omitted. A failed
  snapshot is skipped. Position delivery and the chat teleport command were verified on server build 26574459. `entity-killed` carries a readable `entity` name
  (`ADominionAICharacter::AIName`) with the Blueprint class in `entityCode`/`entityClass`, and the
  weapon that made the kill in `weapon`/`weaponCode`; `weaponSource` names the route that resolved
  it (the fatal damage event's source item, the killer's equipped main/off hand, the loadout scan,
  or `unresolved`). `weapon` is empty for a bare-handed kill and for an unresolved one alike -
  `weaponSource` is what tells those apart. Only `weapon` is forwarded to Takaro; the other keys are
  plugin-side, because Takaro's EventEntityKilled schema does not carry them.

### Event payloads (real output, build `++dominion+staging-CL-240163`)
The `player` object is `{gameId, name, characterName?, platformName?, characterGuid?, steamId?, xboxLiveId?, platformId}`;
`gameId` is the bare 32-hex EOS ProductUserId.
```json
{"type":"player-connected","data":{"player":{"gameId":"0123456789ab…","name":"takarotester","characterName":"takarotester","characterGuid":"41C4B04F…","platformId":"epic:0123456789ab…"}}}
{"type":"player-disconnected","data":{"player":{…}}}
{"type":"chat-message","data":{"msg":"hello","channel":"global","player":{…}}}
{"type":"player-death","data":{"player":{…},"position":{"x":0,"y":0,"z":0},"attacker":{…}?,"killerEntity":"FallDamageActor","source":"telemetry|health-edge"}}
{"type":"entity-killed","data":{"entity":"Cow","entityCode":"BP_AI_Cow_Character_C",
  "entityClass":"BP_AI_Cow_Character_C","weapon":"Rune Sword","weaponCode":"…",
  "weaponSource":"the killer's equipped main hand (ELoadoutSlot::HeldRight)",
  "source":"BP_OnDeath","attribution":"the fatal damage event's instigator","player":{…}}}
{"type":"log","data":{"msg":"[2026.09.16-17.46.33:165][355]LogNet: Login request: ?p=<redacted>…"}}
```
- `position` is omitted when the game did not fill the victim location; `attacker` only appears for a
  player killer, a creature/environment killer goes into `killerEntity`.
- `log` ring events exist only while the native bridge is not running (`TAKARO_NATIVE_DISABLE=1`):
  redacted, UE noise dropped, at most 120 per 2 s cycle. With the bridge running, every raw log line
  goes to the bridge, which redacts, filters (`DRAGONWILDS_LOG_EVENTS`) and admits `log` events to the
  durable outbox itself.
- Event sources and their hook state are in `/health.diagnostics.eventSources`
  (`{source, hooked, fired, emitted, note}`, plus `processEventVTables`, `trackedConnections`, `logPath`).

## Debug endpoints (need the token *and* `TAKARO_PLUGIN_DEBUG=1`; otherwise `404`)
| endpoint | returns |
|---|---|
| `GET /debug/gamethread` | `{"ranOnThreadId":47,"httpThreadId":123,"latencyMs":31,"stats":{...}}`. Runs a no-op job on the game thread. `503` if the pump never ticked. |
| `GET /debug/symbols` | the ELF facts, the symcache block and the full resolved table. |
| `GET /debug/object?path=/Script/Pkg.Name` or `?ptr=0x...` | the object's UPROPERTY tree up the class chain: `{name, type, offset, value}` per property, values decoded for primitives, `FString`, `FName` and object pointers. When the object is itself a `UClass`/`UScriptStruct` the properties it *declares* are listed under `declaredProperties`. `ptr` is refused unless it is inside a readable mapping. |
| `GET /debug/perf[?reset=1]` | the game-thread counters (same as `/health.diagnostics.perf`); `reset=1` starts a new window after answering. |
| `POST /debug/kill-nearest {gameId?, radius?}` | kills the AI nearest to a player through the game's own damage pipeline, with that player as instigator, so `entity-killed` can be proven without a human at the PC. |
| `GET /debug/eos-linked?puid=<32 hex>` | the EOS Connect lookup for any PUID, online or not: `{puid, lookup:"Unavailable"\|"Pending"\|"Done", steamId, xboxLiveId, eos:{...}}`. The first call starts the query; poll until `Done`. |
| `GET /debug/structs?name=X` | property table of a `UClass`/`UScriptStruct`. `X` is a full path (`/Script/JagexChatBackend.ChatMessageData`) or a plain name, which is resolved by scanning the live object array (so the owning module does not have to be known). |

Example (real output, build `++dominion+staging-CL-240163`):
```
GET /debug/structs?name=ChatMessageData
{"package":"/Script/JagexChatBackend","name":"ChatMessageData","class":"ScriptStruct",
 "propertiesSize":136,"super":"",
 "properties":[{"name":"SenderData","type":"StructProperty","offset":0},
               {"name":"MessageBody","type":"StrProperty","offset":120}]}
```

## Diagnostic action endpoints (lane L3) — real shapes

Identity: `gameId` is the bare 32-hex EOS ProductUserId, lower-cased (a `RedpointEOS:` prefix is
stripped). `GET /players/{id}`, `/give`, `/teleport`, `/kick`, `/ban`, `/unban` also accept the
character name or the platform name for convenience.

| endpoint | body (required in bold) | response |
|---|---|---|
| `GET /players` | — | `[{gameId,name,characterName,platformName,epicOnlineServicesId,platformId:"epic:<puid>",steamId?,xboxLiveId?,character?:{id,name},ping,spawned,online:true,connectedAt}]` (raw plugin rows; the bridge maps them to IGamePlayer as in Identity) |
| `GET /players/{id}` | — | one player object, else `404 {"error":"player not online"}` |
| `GET /players/{id}/location` | — | `{x,y,z,yaw,pitch}` (UE cm, doubles); `503` when the player has no pawn yet |
| `GET /players/{id}/inventory` | — | `[{code,name,amount,inventory,slot}]` — one entry per item across every `UInventoryComponent` under the pawn and the controller (`inventory` is the component name, e.g. `BP_Components_Inventory`, `BP_Components_Loadout`) |
| `GET /players/{id}/progression` | — | `[{key,name,level,experience,progress?}]` — the last reading of the player's skills, copied on the housekeeping job every 5 s once their character has loaded; no game-thread call. `progress` is absent at the top level. `404` when there is no reading of the player's current character yet |
| `GET /items[?search=]` | — | `[{code,name,description,category}]`, 1536 entries on this build; `search` matches code or name, case-insensitive |
| `GET /entities` | — | `[{code,name,type:"hostile",description}]` — the AI character classes and `UAIDataAsset` assets currently loaded (AI content streams in on demand, so this is not the full bestiary) |
| `GET /locations` | — | `[{code,name,position:{x,y,z}}]` — lodestone actors currently streamed in |
| `GET /bans` | — | `[{gameId,name,reason,expiresAt,createdAt,enforcedBy,inGameList,inPluginList}]` — the union of the game's own `KnownPlayerList` (`bIsBanned=True`) and the plugin ban list in `<serverdir>/takaro/bans.json`. The game stores neither a reason nor an expiry, so those come from the plugin list; the native bridge lifts timed bans. `enforcedBy` is `"plugin"` when the `PreLogin` hook is installed and the entry is in the plugin list (the rejoin is refused immediately) and `"game"` for an entry only a restarted server would honour |
| `POST /message` | **text**, `recipientGameId?`, `senderName?` | `{success:true,delivered:<n>}`. Without a recipient the message goes to everyone. The client renders it under the *receiving* player's name, so the sender is prefixed: `[<senderName>] <text>`. `senderName` resolves like `sendMessage` without an override |
| `POST /teleport` | **gameId**, **x**,**y**,**z** *or* **target**, `yaw?` | `{success:true,position:{x,y,z}}`; `404` unknown target, `409` when the game refuses the destination |
| `POST /give` | **gameId**, **code**, `amount` (default 1) | `{success:true,code,name,amount}`; `404` unknown/ambiguous code, `409` when the game refuses (full inventory) |
| `POST /kick` | **gameId**, `reason?` | `{success:true,gameId,online:true}`; `404` when the player is not online |
| `POST /ban` | **gameId**, `reason?`, `expiresAt?` (ISO-8601 UTC, stored in `bans.json`) | `{success:true,gameId,online,persisted,pluginList,enforcedBy,detail}`. Three things happen: the id goes into the plugin ban list (`takaro/bans.json`), which the `PreLogin` hook refuses a rejoin with **immediately, with no restart** (the client sees the game's own `PLogBanned` refusal); an online player is disconnected through `ADominionGameSession::BanPlayer`; and `KnownPlayerList[…].bIsBanned` is set and saved to `DedicatedServer.ini` so the game itself keeps refusing the login after a restart. `persisted:false` with `pluginList:true` means the server has never seen that player, so only the plugin list carries the ban — which is enough |
| `POST /unban` | **gameId** | `{success:true,gameId,pluginList,persisted,detail}`; removes the id from the plugin ban list and clears `bIsBanned` in the game's list, then saves. The player can rejoin at once. An id neither list holds and the server never saw is already unbanned (200) |
| `POST /command` | **command** | `{success,output}` — `output` is a string (JSON text for the list commands) |
| `POST /shutdown` | — | `{success:true,"detail":"saving, then SIGTERM"}`, then `CanSave` → `RequestSaveGame` → `SIGTERM` to our own pid; the container restarts under its compose policy |

### `POST /command` command set
```
help | players | bans | items [query] | entities | locations
say <msg> | whisper <gameId> <msg>
give <gameId> <code> [amount] | tp <gameId> <x> <y> <z>
kick <gameId> [reason] | ban <gameId> [reason] | unban <gameId>
save | shutdown
raw <console command>        # UEngine::Exec with our own FOutputDevice; output is captured
cheat <gameId> <dom command> # 501: the Shipping dedicated server creates no CheatManager
```
`raw` only reaches commands that survive into a Shipping build (`log list` works; `obj list`,
`stat unit` and `memreport` answer `(command not recognised by the engine)`).

## Implementation notes (for capability owners)
- **Symbols** (`src/sym.cpp`): every address comes from the depot's `<exe>.sym` at runtime; no RVA is
  ever hard-coded. Format: `u32 N`, `N` x 20-byte `{u64 rva, u32 line, u32 fileOff, u32 nameOff}`
  sorted by rva, then a `\n`-separated name table shared by source paths and demangled signatures.
  A function's address is the **lowest rva of its record run**; `vaddr = rva + the first PT_LOAD
  p_vaddr` read from the ELF (`0x200000` on this build). A wanted entry either pins one exact
  signature or matches by base name (lowest rva across overloads). Results are cached in
  `<data dir>/symcache.json` keyed on `.note.gnu.build-id`, so a game update invalidates it.
  Addresses outside an executable segment, or starting with `0x00`/`0xCC`, are rejected.
- **Boot self-checks** (`/health.diagnostics.selfChecks`): `_init`/`_fini` from `.sym` must equal the
  ELF section addresses; `UObject::ProcessEvent` must appear **exactly once** in
  `dlsym("_ZTV7UObject")` (that match is the ProcessEvent slot index, 77 on this build); at least 40
  names must resolve.
- **Reflection** (`src/reflect.cpp`): UE 5.6 offsets are declared in one `Layout` struct and
  *validated against the live process*; on mismatch they are re-discovered by scanning, and on
  failure the capability degrades. Confirmed on this build: `UObject::NamePrivate 0x18`,
  `UClass::ClassDefaultObject 0x110`, `UFunction::Func 0xD8`, `UStruct::ChildProperties 0x50`,
  `FField::Next 0x18`, `FField::NamePrivate 0x20`, `FProperty::Offset_Internal 0x44`.
  The decisive check is `FindFunction(CDO PlayerChatComponent,"Server_SendChatMessage")->Func ==
  sym("UPlayerChatComponent::execServer_SendChatMessage")`.
  **Never stringify an unvalidated `FName`**: `FName::ToString` indexes the engine name pool and
  segfaults on a bogus index. Discovery compares raw `FName` values (via `FindPropertyByName`) and
  only converts to text once the offset is confirmed.
  All game-struct property offsets come from `FindPropertyByName` at runtime, never from constants.
- **Game thread** (`src/gamethread.cpp`): the engine `Tick` is hooked by vtable slot swap. Hooking
  the declaring class is not enough — a derived class has its own vtable holding the *same* inherited
  pointer. The plugin therefore sweeps every exported `_ZTV*` symbol (44 800 of them) and swaps every
  slot holding the target. On this build the live engine is `UDomGameEngine`, whose slot 98 holds
  `UJgxGameEngine::Tick` up to CL-247725 and its own `UDomGameEngine::Tick` from CL-248854;
  hooking only `_ZTV14UJgxGameEngine` never fires. The detour calls the
  original first, then drains at most 16 queued jobs within `TAKARO_TICK_BUDGET_US`. Workers only
  enqueue owned jobs and wait (5 s → 503). See `gamethread-policy.md`.
- **Hooks** (`src/hooks.cpp`): vtable slot swaps only, with `mprotect` + restore on unload. No inline
  detours. `/health.diagnostics.resolved` reports `hooked` and `fired` per name.
- **Native bridge** (`src/native_*.cpp`): `native_transport` (libwebsockets + OpenSSL, heartbeat,
  bounded queues), `native_bridge` (frames, requests, deadline, outbox, ring/raw-log intake,
  expiry/recovery/reconcile scheduling), `native_behavior` (Takaro shapes, ban journal),
  `native_persistence` (atomic state files), `native_log` (PCRE2 log grammar, redaction, noise).
  Statically linked, pinned dependencies in `third_party/README.md`; nothing is exported from the
  `.so` (`exports.map`).
- **Actions** (`src/actions.cpp`): every UObject touch runs inside `GameThread::Run`. The world is
  found through `GetObjectsOfClass(UWorld)`; players come from `GameState.PlayerArray`; the EOS id is
  found by scanning the first eight words of `APlayerState::UniqueID` for a pointer whose vtable is
  `_ZTV15FUniqueNetIdEOS` (never assume the `TSharedPtr` offset, and never stringify an unvalidated
  `FName`). `UTeleportationSubsystem::GetTargetLocationNames()` must **not** be called: its return
  convention does not match a by-value `TArray<FName>` here and it crashed the server once.
  Moderation state is `UDedicatedServerSettings::KnownPlayerList[…].bIsBanned` + `PerformConfigSave`,
  not `BannedUserList`/`SetBannedUsers`, which the game ignores on this build.
- **Safety**: every handler is wrapped in `try/catch(...)`; every game pointer is checked against a
  lock-free `/proc/self/maps` snapshot before dereference; a failed capability degrades with a reason and the
  server keeps running.
