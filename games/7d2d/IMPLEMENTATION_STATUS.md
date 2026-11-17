# Takaro 7D2D Mod - Implementation Status

> **Qualification status:** Source presence is classified separately from
> runtime support. All twenty-three Coverage Cells are Live-supported. The
> V3.1.0 forward-compatibility refresh includes a vanilla client and the
> generated Takaro `listLocations` route.

## Executive Summary

This document tracks the mod-7d2d implementation against the [official Takaro specification](https://docs.takaro.io/advanced/adding-support-for-a-new-game).

**Qualification status: 23/23 Coverage Cells are Live-supported.**

## 📊 Quick Status Overview

| Category | Status | Progress |
|----------|--------|----------|
| Contract/build foundation | Locally verified | 329 contract assertions; V3 Release build |
| Function source paths | 17 implemented | Seventeen Live-supported |
| Function placeholders | 0 stubs | Entity and placed-POI catalogues are mirror-backed |
| Event source paths | 6 implemented | Six Live-supported |
| Live-supported | 23/23 | Seventeen functions and six events |

---

## 🏗️ Architecture

The mod is built around an **event-driven state mirror** so that Takaro can
hammer the connector with read requests without touching the game simulation.

```
        Game main thread                              Background threads
┌─────────────────────────────────────┐   ┌────────────────────────────────────────┐
│ ModEvents handlers + Harmony chat   │   │ WebSocketTransport (websocket-sharp)   │
│ ModEvents.GameUpdate ──► dispatcher │   │   recv → RequestRouter                 │
│ pump + PositionSampler (~3s)        │   │   ReadHandlers  → LiteDB (mirror)      │
│ cheap POCO snapshots → enqueue ─────┼──►│   ActionHandlers→ MainThreadDispatcher │
└─────────────────────────────────────┘   │                  (await TCS)           │
                                          │ DbWriter thread → LiteDatabase         │
                                          └────────────────────────────────────────┘
```

**Threading invariants:**

1. The WebSocket thread never touches game APIs. Read requests are answered
   from the LiteDB mirror; action requests are marshalled onto the game main
   thread via `MainThreadDispatcher` and awaited.
2. The game main thread never does DB I/O. Event handlers and the sampler
   capture plain POCO snapshots and enqueue them; the `DbWriter` background
   thread performs all LiteDB writes.
3. One shared `LiteDatabase` (LiteDB 5.0.21), a file in the world's save
   directory (`takaro.db`, opened on write-through streams; see
   DEVELOPMENT.md, "Storage"): the DbWriter thread writes, the WebSocket
   thread reads. All access holds `Database.SyncRoot` — LiteDB's engine is
   not reliably safe under concurrent reads and writes, and both sides run off
   the game thread so the lock never blocks the game. Console commands read
   the player registry under the same lock on the main thread, briefly.

**Mirror lifecycle:** every collection is either **rebuilt at boot** (items,
entities, locations, bans, inventories: dropped when the database opens and
reseeded from game truth at `GameStartDone`) or **durable** (players,
waypoints, settings). The durable `players` collection is the player
registry: everyone is marked offline at boot, and offline players keep their
last sampled position, so console commands can resolve them. Ordinary player
reads still serve only online players; the location read alone retains the
last sample for a bounded 10 minutes after disconnect so Takaro can enrich the
lifecycle event. Seeding happens *before* the WebSocket connects, so requests
never observe a cold mirror.

### Per-endpoint data flow

| Action | Served from | Updated by | Staleness bound |
|---|---|---|---|
| `testReachability` | cached game-ready lifecycle state | game start/shutdown | lifecycle-bound; Live-supported |
| `getPlayers`, `getPlayer` | `players` collection (Online=true) | spawn/disconnect events; sampler refreshes ping | identity exact; ping ≤3s; Live-supported |
| `getPlayerLocation` | `players.X/Y/Z` | PositionSampler (~3s); bounded disconnect snapshot | ≤3s online; ≤10 min after disconnect for Takaro enrichment (outlasts an outage replay); Live-supported |
| `getPlayerInventory` | `inventories` collection | join + `ModEvents.SavePlayerData` | client playerdata sync interval (~30s); Live-supported through Takaro inventory sync |
| `listItems` | `items` collection | seeded once at GameStartDone (static) | 0; Live-supported |
| `listEntities` | `entities` collection | seeded from `EntityClass.list.Dict` at GameStartDone | 0; Live-supported |
| `listLocations` | `locations` collection | seeded from placed `DynamicPrefabDecorator` POIs at GameStartDone | 0; Live-supported through the generated Takaro route |
| `listBans` | `bans` collection | seed; refreshed after Takaro ban/unban; 60s resync catches console bans | ≤60s for console-issued bans; timed path Live-supported |
| `giveItem` | first-party player-proximate world drop inside a main-thread dispatcher closure | — | Live-supported |
| `banPlayer`, `unbanPlayer` | game API calls inside a main-thread dispatcher closure | — | timed and permanent paths Live-supported |
| `sendMessage`, `kickPlayer`, `teleportPlayer` | game API calls inside a main-thread dispatcher closure | — | Live-supported |
| `executeConsoleCommand` | `SdtdConsole.ExecuteAsync` plus native-result classifier | — | Live-supported for valid, unknown, and invalid-argument paths |
| `shutdown` | `SdtdConsole.ExecuteAsync` (async by design) | — | Live-supported |

---

## Function source classification

Read requests (mirror-backed, `mod/src/WebSocket/ReadHandlers.cs`):

- **`testReachability`** — Live-supported; reports cached game lifecycle readiness
- **`getPlayers`** — Live-supported; online players from the mirror
- **`getPlayer`** — Live-supported; recipient-scoped message metadata proves the Takaro-owned caller and DTO validation path
- **`getPlayerLocation`** — Live-supported; a unique move and restoration were persisted by Takaro player sync
- **`getPlayerInventory`** — Live-supported; post-deployment validated observations were persisted by Takaro inventory sync
- **`listItems`** — Live-supported; localized item catalogue
- **`listEntities`** — Live-supported; spawnable living non-player entity catalogue
- **`listLocations`** — Live-supported; the generated Takaro API route returned
  368 validated placed POIs while an unmodified V3.1.0 client was online
- **`listBans`** — Live-supported for the timed-ban path; merged timed and permanent ban sources

Action requests (main-thread dispatched, `mod/src/WebSocket/ActionHandlers.cs`):

- **`giveItem`** — Live-supported; combined direct and exact-current-build proof
  covers the Takaro-owned first-party world drop, exact vanilla pickup
  quantity, correlated readback, and full-inventory refusal on V3.0.1
- **`sendMessage`** — Live-supported; global and recipient branches are visible in the vanilla client.
  The sender is `opts.senderNameOverride`, else Config.xml `ServerChatName`, else the game's "Server"
  (`ServerChatName.cs` resolves and renders, `ServerChat.cs` sends)
- **`executeConsoleCommand`** — Live-supported; valid output remains successful,
  while unknown commands and V3 invalid-argument output preserve `rawResult`
  and return a bounded failure
- **`kickPlayer`** — Live-supported; the optional reason is visible in the vanilla client and the player leaves game state
- **`banPlayer`** — Live-supported for timed and permanent paths; UTC input is converted to the game-local deadline and persistence is verified before kick
- **`unbanPlayer`** — Live-supported for timed and permanent paths; game-owned removal, empty Takaro list, and successful vanilla reconnect proven. It lifts every Blacklist entry that `listBans` reports under the given gameId, including `Steam_`/`XBL_` entries of that player, and does so as well when the player also had a BlockedPlayerList block
- **`teleportPlayer`** — Live-supported; spawned-state rejection, bounded movement, and exact restoration are client-log proven
- **`shutdown`** — Live-supported; Takaro success, native save/cleanup, normal WebSocket close, and actual process exit proven

The complete live-proof record is maintained in the El-Limon/gamingconnectors
incubation workspace. The callable platform route is pending review in
[`gettakaro/takaro` PR #3093](https://github.com/gettakaro/takaro/pull/3093);
production installations require that platform change to be merged and
deployed.

---

## Event source classification

All published via `mod/src/WebSocket/GameEventPublisher.cs` (non-blocking outbound queue):

- **`player-connected`** — Live-supported; native spawn and Takaro event are correlated
- **`player-disconnected`** — Live-supported; stable identity snapshot, bounded
  post-disconnect location enrichment, exact single Takaro event, and zero
  online-player readback; shutdown disconnects remain excluded
- **`chat-message`** — Live-supported; unique vanilla-client message is correlated through native and Takaro event timestamps
- **`player-positions`** — verified live on Linux V 3.4.0 b10 with an unmodified
  Windows client. The main-thread sampler captures the full online-player snapshot
  every 3 seconds. Pending snapshots
  replace older ones, expire after 5 seconds, and are discarded on reconnect rather
  than replayed. The sender keeps one batch in flight and waits at least 3 seconds
  after Takaro's acknowledgement before sending another; gameplay events can pass a
  parked batch. Actual send cadence includes receipt and sampling delays. Missing
  receipts reconnect after 30 seconds; that deadline applies only to the current
  identified socket generation. Elapsed-time checks use a monotonic clock. Live
  verification covered movement, no periodic location polling, a chat command
  saving the current position and fresh snapshots after an outage. Other game
  builds are outside this live qualification.
- **`entity-killed`** — Live-supported; real vanilla-client non-player kill with
  player attribution and non-empty held weapon
- **`player-death`** — Live-supported; real vanilla-client fall death with
  linked player and position
- **`log`** — Live-supported; native server stream plus bounded one-shot
  server-message echo suppression proven against a temporary Takaro hook

---

## 📁 File Structure

```
mod/src/
├── API.cs                      # Mod entry point: ModEvents wiring, Harmony chat patch
├── Shared.cs                   # Player/item/ban/entity/location DTOs and transforms
├── CommandResult.cs            # IConsoleConnection → TaskCompletionSource bridge
├── ServiceRegistry.cs          # Ordered service init/destroy
├── Interfaces/IService.cs
├── Commands/
│   ├── Debug.cs                # takaro-debug console command
│   ├── PrismaCoreCommand.cs    # base of the PrismaCore-compatible commands (main thread)
│   ├── PlayerTarget.cs         # shared player-id resolver (online: game; offline: registry)
│   ├── ProgressionCommands.cs  # resetlevel/rl, resetskillpoints/rs
│   ├── BloodMoonCommands.cs    # isbloodmoon
│   └── Contract/               # game-free output contracts + PrismaCore detection
├── Config/ConfigFiles.cs       # Config.xml read/create/write identity (no game types)
├── Config/ConfigManager.cs     # loads Takaro/Config.xml, watches it for changes
├── Persistence/
│   ├── Database.cs             # The LiteDB file in the save dir, collections, access lock
│   ├── StorageLifecycle.cs     # Every collection's boot lifecycle (rebuilt or durable)
│   ├── WriteThroughFileStream.cs # The stream LiteDB writes through (Mono buffer fix)
│   └── Records.cs              # Player, inventory, ban, item, entity, location, setting records
├── Services/
│   ├── LogService.cs           # File + console logging
│   ├── DbWriter.cs             # Background writer thread (all DB writes)
│   ├── MainThreadDispatcher.cs # WS thread → game main thread marshalling
│   ├── BanExpiry.cs             # UTC ↔ game-local timed-ban conversion
│   ├── ConsoleCommandOutcome.cs # native console failure classification
│   ├── ProtocolDiagnostics.cs   # bounded Takaro error diagnostics
│   ├── PlayerLocationReadWindow.cs # bounded post-disconnect location access
│   ├── PlayerCharacter.cs      # players.characters capability and character id (game-free)
│   ├── PlayerProgression.cs    # getPlayerProgression track rules (game-free)
│   ├── ServerMessageEchoGuard.cs # bounded one-shot native chat echo guard
│   ├── ServerChatName.cs       # game-free chat sender name resolution and rendering
│   ├── ServerChat.cs           # sends server chat (global, whisper) with that name
│   ├── PlayerIdResolver.cs     # game-free player-id resolution and the game's failure lines
│   ├── PrismaCoreConflict.cs   # one warning when a PrismaCore mod is loaded
│   ├── StateMirror.cs          # Mirror reads (WS thread) + snapshot writes (main thread)
│   └── PositionSampler.cs      # ~3s position/ping sampling + 60s ban resync
└── WebSocket/
    ├── WebSocketTransport.cs   # Connection, identify, heartbeat, reconnect, send queue
    ├── ProtocolHandshake.cs    # Identify payload, Capability Manifest, event stream framing
    ├── RequestRouter.cs        # Message parsing, dispatch, error boundary
    ├── ReadHandlers.cs         # Mirror-backed read requests
    ├── ActionHandlers.cs       # Main-thread-dispatched action requests
    ├── GameEventPublisher.cs   # Game event publishing
    └── WebSocketMessage.cs     # Message envelope
```

---

## 🔍 Key Implementation Details

### Player Identification
- Uses EOS CrossplatformId as primary gameId (`EOS_` prefix stripped)
- Supports Steam (`Steam_`), Xbox (`XBL_`) platform IDs
- Every player object on the wire (player list, single player, ban list, connect/disconnect,
  chat, death, kill) carries `steamId` / `xboxLiveId` (whichever applies) and `platformId`.
  Takaro matches profiles on those ids and never derives `steamId` from `platformId`, so
  sending only `platformId` duplicated players that Takaro's built-in 7D2D integration had
  created
- `epicOnlineServicesId` is sent only for a player with no Steam or Xbox id (Epic store).
  Takaro keeps one EOS id per player and the game's EOS id is per game, so sending it for a
  Steam or Xbox player overwrote the EOS id another game had stored on the same player

### Connection & Authentication
- WebSocket endpoint from `Config.xml` (default `wss://connect.takaro.io/`)
- Identity + registration token system; identity token auto-generated (UUID)
- Reconnect (`ReconnectPolicy`): a drop after a confirmed connection that stayed up 10 s is
  retried after 0.1-0.5 s; consecutive failures back off from `ReconnectIntervalSeconds`
  (default 2 s), doubling, with jitter, capped at 60 s
- 15 s heartbeat; no inbound frame for 45 s closes the socket (half-open link)
- Shutdown sends the closing handshake on a healthy socket and waits at most 2 s for it
- Outbound messages drained by a dedicated sender thread — event publishing
  from the game thread never blocks on socket I/O

### Protocol (Generic Game Protocol v1)
- Identify offers `protocolVersions: [0, 1]` and the version in Takaro's `identifyResponse` is
  used from then on (absent means 0, which is what Takaro releases without negotiation answer).
  A socket is confirmed only by a successful `identifyResponse`. The TCP connect, TLS handshake,
  WebSocket upgrade and identify answer share one 15 s deadline; an attempt that misses it (for
  example an endpoint that accepts TCP and never answers TLS) is abandoned, its TCP connection shut
  down, and retried with backoff. The blocking connect runs on its own thread, never under the
  connect lock, so a config reload or server shutdown never waits on the network.
- Identify carries the Capability Manifest, derived from `RequestRouter.SupportedActions` (the
  cases of `Dispatch`) plus `events.<type>` for every event the mod emits. The harness fails when
  the manifest and the answered actions disagree. `getMapInfo` is v0 only.
- `map` is declared when the server renders map tiles (`EnableMapRendering`) or already has a tile
  cache under `<save>/map/`: one tiled Dimension `world`, +x right, +z (north) up, tile size and
  zoom count from the renderer's `mapinfo.json` (128 px, 5 zooms by default). The frame is the
  square `[-h, h]²`, `h` the smallest power-of-two multiple of the game's zoom-0 tile that holds the
  world (Navezgane: ±4096, Takaro zooms 2-6), so each Takaro tile is exactly one game tile:
  game zoom = `zoom - minZoom`, x = `x - 2^(zoom-1)`, y = `2^(zoom-1) - 1 - y` (`MapFrame`).
  v1 `getMapTile {dimension, zoom, x, y}` answers `{mimeType: "image/png", data}`; an unrendered
  tile is `not_found` (Takaro shows it transparent). v0 `getMapTile {x, y, z}` still answers the
  bare base64 tile at the game's own index.
- `players.progression` is declared with `source: client-reported`: the client earns the XP and
  sends its level, perks and crafting skills in `NetPackagePlayerStats`, and the server keeps what
  it is told. The live entity only gets new values when the client's stats flag is set, so
  `StateMirror.UpsertProgression` reads the `PlayerDataFile` the client pushes at login and on every
  save (about 30 s) instead, parsing the blob itself because the game's `Progression.Read` writes into
  the entity it is given.
  `getPlayerProgression` answers from that cache on the WebSocket thread: `character` (`experience`
  is lifetime XP, derived from the level costs), then attributes, perks and crafting skills, also at
  level 0, with the game's own names as keys (it stores them in lowercase, such as `perkminer69r`). Skills are left out (the game reports them at their
  maximum) and so are books (collected, not levelled). Keys Takaro would refuse, from a modded
  `progression.xml`, are left out so one bad name cannot fail the reading.
- `players.characters` is declared only when the server's death penalty is Permanent Death: an
  account otherwise has one avatar per save, so Takaro's implicit Character fits. It needs a Takaro
  version with Characters support (2.3 or later); `<ReportCharacters>` in Config.xml is on by default
  and turns it off. Config.xml carries a layout version on its root: a file without one comes from
  0.9 to 0.10, which wrote `false` as their default, so that `false` is read as unset and the file is
  rewritten once as version 2 with `true`; in a version 2 file `false` is the admin's choice. `held` is `server` and `ends` is `death`. The game has no character
  id, so the id is `<gameId>-<life>`, with `life` kept in the player registry. `character` goes on
  `getPlayers`, `getPlayer` and every player event, and `player-death` carries `characterEnded`.
  The game resets the player at the respawn, so saves between the death and the `Died` respawn
  still hold the old character and are ignored.
- `game` is `7d2d`. `migration.native { from: "7d2d" }` is the promise that the mod meets the
  parity contract of Takaro's built-in integration (gettakaro/connectors#419,
  gettakaro/takaro#4349); do not declare it for a change that weakens that parity.
- Game Profile: identify carries `connector: { name: "takaro-7d2d", version }`, where `version` is
  the deployed `ModInfo.xml` version (stamped by release-please and the release build; left out
  if it is not strict semver). The manifest declares `game.profile` with `name: "7 Days to Die"`,
  `version` from `Constants.cVersionInformation.LongString` (for example `V 3.3.0 (b18)`) and
  `icon: { revision, size }` for `assets/icon-256.png`, which is embedded in `Takaro.dll`; the
  revision is the first 12 hex characters of its sha256, computed at startup. `getGameIcon`
  answers `{ revision, data }` with the whole PNG in base64, or `game_error` without an icon.
- Item icons: the manifest declares `items.icons` when the server holds item art. `listItems` reports
  `iconHash`, the SHA-256 of the PNG on disk, for each item whose icon name (`ItemClass.GetIconName`)
  has a file in `Data/ItemIcons` or a loaded mod's `ItemIcons` or `UIAtlases/ItemIconAtlas`; later
  folders win. Files are hashed once at startup on a pool thread before the WebSocket connects.
  `getItemIcons` reads from disk on the WebSocket thread and walks the request in order: unknown,
  changed or unreadable hashes are skipped, and the walk stops before 1 MiB of decoded PNG. Items the
  game tints when drawing report no hash, because the file is an untinted template and connector
  bytes would replace a correct Icon Pack picture.
- On v1, game events are sent as `{type, data, streamId, seq}`. `streamId` is new for every mod
  process; `seq` is assigned when the event enters `OutboundLedger`, so numbering equals write
  order. Events stay in flight until Takaro's cumulative `eventAck`; a pong no longer confirms
  them. On v0 the pong-based confirmation is unchanged.
- On v1 a failed request is answered `{type: "response", payload: null, error: {code, message}}`
  with `unsupported`, `invalid_args`, `not_found`, `game_error` or `internal`; v0 keeps the bare
  `error` frame.

### Dependencies
- `websocket-sharp` (built from source) and `LiteDB 5.0.21` (NuGet, net45
  target) are fetched by the `deps` docker-compose service into
  `_data/7dtd-binaries/` and ship in the mod folder alongside `Takaro.dll`
