# Takaro Valheim Connector — Development

Everything here is for people building, testing or changing the connector. Operators only
need [README.md](README.md).

## The catalog target

Everything here is built against one catalog target,
[`catalog/valheim/targets/linux-1.0.32.json`](../../catalog/valheim/targets/linux-1.0.32.json).
Unlike the other games in this catalog, a Valheim target pins **two** inputs:

- `inputs.server` — the Steam app, branch, build id and depot manifest that identify the
  dedicated server, plus the sha256 of each file the build and the run depend on.
- `inputs.bepinex` — the Thunderstore package (`denikson/BepInExPack_Valheim`) by
  namespace, name, version, zip sha256 and size. Thunderstore publishes no digest of its
  own, so the hash is self-recorded: it is written from two independent downloads that
  agreed.

An exact install is the depot set **plus** the pack unpacked into it, and both halves are
recorded in the install ledger. A replaced `BepInEx/core/BepInEx.dll` is as much a drifted
install as a replaced `valheim_server.x86_64`, and `takaro-maint ledger check` says so.

No script in this directory hard-codes a game build, a BepInEx version, an image digest, a
dependency URL or an artifact name. `scripts/lib-target.sh` resolves the target through
`takaro-maint targets resolve --game valheim` and exports it as `VALHEIM_*`:

| Key | What |
|---|---|
| `VALHEIM_TARGET`, `VALHEIM_REVISION` | the target id and the game version it names |
| `VALHEIM_FINGERPRINT`, `VALHEIM_FP16` | the hash of the whole record, and its short form |
| `VALHEIM_IMAGE`, `VALHEIM_TOOLCHAIN` | the server image and the .NET SDK image, both by digest |
| `VALHEIM_STEAM_APP/_BRANCH/_BUILDID/_DEPOTS` | the Steam pin |
| `VALHEIM_BEPINEX_PACKAGE/_PACK_VERSION/_URL/_SHA256/_SIZE/_FILE` | the pack pin |
| `VALHEIM_REFERENCES_DIR`, `VALHEIM_BEPINEX_DIR`, `VALHEIM_DEP_*` | where the build's inputs land, and where they come from |
| `VALHEIM_ARTIFACT_SERVER_PLUGIN` | the server plugin artifact name, with `{version}` still to substitute |
| `VALHEIM_ARTIFACT_CLIENT_COMPANION` | the optional client inventory companion artifact name, likewise |

What lands where, for the fingerprint of the target you resolved:

| Path | What |
|---|---|
| `_data/references/<fp16>/` | the game's compile references and `.takaro/references.json` |
| `_data/deps/bepinex/<fp16>/` | the unpacked BepInEx pack and `.takaro/loader-version` |
| `_data/dist/<fp16>/` | the server plugin zip, the optional inventory companion zip, and their `.meta.json` sidecars |

A different target has a different fingerprint and therefore its own directories; nothing
is shared between builds for different server versions.

There is no SteamCMD anywhere in this directory. `takaro-maint steam references` downloads
only the assemblies the build needs, straight from the pinned depot manifest, and the pack
is fetched from its exact Thunderstore version URL — never from the `latest` alias. See
[maintenance/docs/steam-install.md](../../maintenance/docs/steam-install.md).

`setup-environment.sh` runs on whatever host invokes it — a laptop, a CI runner, the
maintenance image — so it asks for very little: `curl`, `file`, and the `python3`
`takaro-maint` already needs. The pack is unpacked by a reader that refuses an entry
escaping the staging directory, not by `unzip`.

## Quick Start

Run the reference-free build and tests (no game assemblies needed):

```bash
dotnet test mod/Takaro.Valheim.sln
```

Fetch the target's inputs and build the release archive, in the pinned .NET SDK image:

```bash
./scripts/setup-environment.sh --target linux-1.0.32
./scripts/build-release.sh <version> dist --target linux-1.0.32
```

`--target` may be left out; the game's default target is resolved instead.
`VALHEIM_BUILD_TOOLCHAIN=host` keeps the build in place rather than re-execing into the
SDK image, and then needs `dotnet`, `zip`, `unzip`, `jq`, `rg` and `file` locally.

Through the maintenance CLI the same build is `takaro-maint build --game valheim
--toolchain container`. Pass that flag: only `VALHEIM_BUILD_TOOLCHAIN` selects where this
game compiles, while `--toolchain` is what `build-manifest.json` records as
`toolchain.mode`, and its default (`host`) would make the manifest name a build
environment this connector never uses.

Build the plugin by hand against references you already have:

```bash
dotnet build mod/src/Takaro.Valheim.Plugin/Takaro.Valheim.Plugin.csproj \
  -f net472 \
  -p:EnableValheimPluginBuild=true \
  -p:BepInExReferencePath=/path/to/BepInEx/core \
  -p:ValheimReferencePath=/path/to/valheim_server_Data/Managed
```

Build the optional client inventory companion the same way. It compiles against the same
`assembly_valheim` the server ships, so the server's `Managed` folder works as reference:

```bash
dotnet publish mod/src/Takaro.Valheim.Companion/Takaro.Valheim.Companion.csproj \
  -c Release -f net472 -o out/TakaroValheimInventoryCompanion \
  -p:EnableValheimCompanionBuild=true \
  -p:BepInExReferencePath=/path/to/BepInEx/core \
  -p:ValheimReferencePath=/path/to/valheim_server_Data/Managed
```

## Re-pinning

Valheim patches often, and BepInExPack moves on its own schedule, and
`catalog/valheim/game.json` declares a watch block for each. They do not deliver the same
thing. The Steam watch is a `game` watch: `takaro-maint scan` files one maintenance issue
per build it sees. The Thunderstore watch is a `framework` watch, and a framework
observation is reconciled into the game issue of the game version it is for -- which
Thunderstore does not publish for BepInExPack. So a moved pack is recorded as a head
observation and nothing else: read it out of `takaro-maint scan` (or the readiness state)
and re-pin by hand with step 3 below.

1. `takaro-maint steam pin --game valheim` — what does Steam serve on `public` now?
   `changed` lists the depots that moved.
2. `takaro-maint steam pin --game valheim --target linux-<new> --metadata --buildid <new>
   --record-files valheim_server.x86_64 --record-files
   valheim_server_Data/Managed/assembly_valheim.dll ... --write` — re-record the hashes
   from the new manifest into a new target record.
3. For a new pack: download the exact version zip twice, confirm the two sha256 agree, and
   write `inputs.bepinex.{version,sha256,size}`. Then
   `takaro-maint catalog validate --online`, which downloads it once more and compares.
4. `./scripts/setup-environment.sh --target linux-<new>` and
   `dotnet test mod/Takaro.Valheim.sln` — both bash behaviour harnesses run from there.
5. Re-prove the behaviour that matters (`takaro-maint verify --game valheim`), update
   `README.md`'s table with `takaro-maint docs render --game valheim --write`, and open a
   PR.

The target id, its fingerprint and the artifact name change with the build, which is the
point: nothing claims to have been proven on bytes it was not proven on.

## Windows references

The record's `support.notes` carries the Windows depot (`896662`) and the manifest of the
same build, for recovery only. `takaro-maint steam references` serves the pinned **Linux**
depot and nothing else: there is no platform loop and no Windows fallback, because a
fallback is how a build silently compiles against assemblies nobody pinned. If you need
Windows references — say the Linux depot is unavailable — download them by hand with
DepotDownloader against the recorded manifest and point
`-p:ValheimReferencePath=` at them; the resulting artifact is not a release artifact.

## `manifest.json` fields

The plugin zip carries a `manifest.json`. Three version-shaped fields live there and they
mean three different things:

| Field | What it is |
|---|---|
| `productVersion` | the connector release version, full SemVer (`3.0.3`, `3.0.3-dev.abc1234`) |
| `pluginVersion` | the numeric core BepInEx parses out of `[BepInPlugin]` (`3.0.3`) — the **plugin's** version |
| `bepInExPack.version` | the pinned Thunderstore pack version (`5.4.2351`) |
| `bepInExVersion` | the **loader assembly** version read out of the pack's `BepInEx.dll` (`5.4.23.5`) |

`bepInExVersion` used to carry the connector's own numeric core, which presented the
connector's version as BepInEx's. It now carries the real loader version, recorded by
`scripts/bepinex-loader-version.proj` into `_data/deps/bepinex/<fp16>/.takaro/loader-version`
at setup time. `target.{game,id,revision,fingerprint}` names the build the zip was made
for. `processRole` is `dedicated-server` in the plugin zip and `graphical-client` in the
inventory companion zip; both carry `protocol: {minimum: 3, current: 3, maximum: 3}`.

## Catalogue names

`listItems` and `listEntities` return `code = prefab.name` (`SwordBronze`) and `name` = the
English display name (`Crude Bow`, `Raspberries`). `ValheimLocalizer` resolves
the `$token` through the game's own `Localization` singleton, which lives in
`assembly_guiutils.dll`; it is found by reflection, so the build needs no extra pinned
reference. Results are cached, and a token without a translation falls back to the code. The
same names are used for `giveItem` resolution and for the entity and weapon fields of events.

## Verification evidence policy

`takaro-maint verify --game valheim` boots a **dedicated server** with no game client attached.
What a run covers is startup, identify, `testReachability` and `getPlayers`, the catalogue, an
allowlisted console action, the refusal of an action the connector does not offer
(`unsupported`), reconnect after a dropped socket, and a clean stop. Chat, death, kill and
item-delivery rows need a real game client and are claimed only from a recorded run with one
attached. When such a row moves, say which run moved it and on which artifact — "the harness
passed" is not an answer, because the harness does not look.

### Runtime CI

Every PR that changes Valheim's build inputs, every push to `main` and every release run the
`verify` leg of `connector-release.yml`; `publish` needs it to pass. The required check is
`Valheim Connector / release / verify (linux-1.0.32)`, one per catalog target. It runs the same
command a maintainer runs locally:

```sh
maintenance/bin/takaro-maint build  --game valheim --target linux-1.0.32 --version 0.0.0-local \
  --out dist --toolchain container
maintenance/bin/takaro-maint verify --game valheim --target linux-1.0.32 --artifacts dist \
  --out reports --startup-timeout 600 --negative --cleanup-orphans
```

- **Runner:** `ubuntu-latest` (Linux x86_64) with Docker. The server runs in the pinned
  `mbround18/valheim` image with a 3 GB memory limit; a run needs about 6 GB of free disk (the
  2 GB depot set, its install copy and the image). The verify job takes about 3 minutes with
  the depot cache warm; a cold cache adds about a minute and a half of Steam download.
  The image's launcher always runs the server as its own `steam` user (uid 1000). On a host
  whose user has another uid (a hosted runner is 1001), that user joins the caller's group and
  the run makes its own data directory group-writable.
- **Inputs:** the Valheim dedicated server (Steam app 896660) is free and downloads anonymously,
  so no Steam account or secret is involved. The depots are cached under
  `valheim-depots-<fp16>`, so a run downloads them at most once per target fingerprint. The
  BepInEx pack comes from Thunderstore by its pinned version and hash.
- **Isolation:** every run generates a new world in a temporary data directory, publishes no
  host ports, and talks to a local fake Takaro on `host.docker.internal` with a throwaway
  token. Containers carry the run's `tm.run` label and are removed on success, failure
  or cancellation; tokens are redacted from the uploaded `verify-valheim-<target>` report.
- **Report:** `reports/<target>/report.json` names the source revision, the target fingerprint,
  the artifact hashes, the image digest and the Valheim and BepInEx versions that actually
  booted, with one row per check and the server, Docker and fake-Takaro logs.
- **Negative boot** (`--negative`, check `negative-wrong-package`): the same server boots again
  with the client companion unpacked where the plugin belongs. It passes only when the companion
  disables itself on the dedicated server and nothing identifies to Takaro.
- **Not covered, still manual:** the fake Takaro speaks protocol version 0, so the version 1
  handshake, its Capability Manifest and Game Profile are covered by unit tests and the staging
  live runs. Everything a connected player drives stays manual and needs a real vanilla client:
  `player-connected`/`player-disconnected`, `chat-message`, `player-death`, `entity-killed`,
  `sendMessage` reaching a player, `giveItem`, `teleportPlayer`, `getPlayerLocation`,
  `kickPlayer`, `banPlayer`/`unbanPlayer`/`listBans` with a player, the map, and the optional
  inventory companion in a graphical client (`getPlayerInventory`, `getPlayerProgression` and
  its kill verdicts).

## Architecture

Valheim has no RCON and no remote admin API, so the connector is a BepInEx plugin that
runs **inside the dedicated server process** and dials out to `wss://connect.takaro.io/`.
Players use plain vanilla Valheim; the only client mod is the optional inventory companion
below, and nothing depends on it except `getPlayerInventory` and `getPlayerProgression`.

- `mod/src/Takaro.Valheim.Core` — the game-independent protocol, configuration, models,
  policies and request dispatcher, plus the server-side companion session, inventory cache
  and kill-verdict store.
- `mod/src/Takaro.Valheim.Plugin` — the dedicated-server BepInEx adapter
  (`com.takaro.valheim`, plugin name `Takaro Valheim`).
- `mod/src/Takaro.Valheim.Companion.Protocol` — the wire contract shared by both roles.
- `mod/src/Takaro.Valheim.Companion` — the optional graphical-client inventory companion
  (`com.takaro.valheim.companion`, plugin name `Takaro Valheim Inventory Companion`).
- `tests/Takaro.Valheim.Core.Tests` — protocol, behavior, packaging and capability-registry
  tests.
- `capabilities.json` — the machine-readable support registry.

The plugin disables itself before Harmony patching or connector startup when it is not
running in a dedicated-server process; the server plugin still refuses graphical-client
processes. Never copy `TakaroValheim.dll` into a game client. The companion likewise disables
itself in a dedicated-server process.

### Optional inventory companion

A client mod a player may install so Takaro can read their inventory. It holds no Takaro
credentials and talks only to the Valheim server it is connected to, over one routed RPC
channel (`TakaroCompanionV1`). Everything it sends is client-reported and untrusted.

- **Negotiation.** When a peer is ready, the server sends a `hello` (protocol 3, in a
  protocol-2 envelope so an old companion can still read it and answer). A protocol-3
  companion answers `hello-ack`; a companion on another version answers `hello-nack` with
  its range. The server logs the mismatch and ignores that companion until the player
  reconnects — it never kicks, warns the player, or waits. A vanilla client never answers;
  the server re-offers with backoff (30 s doubling to 5 min), so it costs one small RPC
  every few minutes. There is no `companionMode` setting and no required mode.
- **Peer binding.** The server accepts an envelope only from the ready peer it offered the
  session to, on the connection the RPC physically arrived on (an `RPC_RoutedRPC` arrival
  patch), with that session's nonce and a strictly rising sequence. Payloads carry no
  identity.
- **Inventory.** The companion reads `Player.m_localPlayer`'s inventory every 2 s and sends
  a snapshot when it changes, or every 20 s anyway. The server keeps the latest snapshot per
  session for 30 s. `getPlayerInventory` returns those items (names localized to English on
  the server); without a fresh snapshot it returns `server_only_unsupported` (or
  `inventory_snapshot_stale`), which the runner suppresses for array actions — never `[]`.
- **Skills.** With the `Skills` capability bit (4), negotiated so old companions and old
  servers keep working, the companion reads `Player.GetSkills().GetSkillList()` every 2 s and
  sends a `skills-snapshot` when it changes, or every 20 s anyway. The server maps each
  `Skills.SkillType` name to a track through its own table (`ValheimSkillTracks`), so a client
  cannot invent a key, and keeps the last reading until the companion session or the peer ends. `getPlayerProgression`
  answers from that cache off the main thread: tracks, `[]` for a connected player without a
  reading, `null` for anyone else. `level` is the floor of `m_level`, `progress` is
  `GetLevelPercentage()` (the bar on the skills screen) and `experience` is `m_accumulator`. The
  fractional part of `m_level` is not progress: only a death leaves one, and level-ups come from
  the accumulator alone. Skills never leave the client in vanilla: they are not on the player
  ZDO and no RPC carries them, so without the mod Takaro simply gets no tracks.
- **Characters.** Not a mod feature: the game writes the character's id (generated once and saved
  in the character file) and name onto the player ZDO, so the server reads both for vanilla clients.
  Version 1 declares `players.characters` with `held: client`, and every player payload carries
  `character { id, name }` once the ZDO has arrived. It needs a Takaro version with Characters
  support. Takaro takes a switch from `player-connected`, so that event waits until the character
  is readable. `getPlayerProgression` holds tracks back until the player list names the character,
  so a reading can never land on the previous one. No `ends`: a death never ends a character.
- **Kill verdicts.** When a non-player creature the local client owns dies and the local
  player's name is marked on it (`ZDOVars.s_attackers + name`), the companion sends one
  `kill-verdict` {`creatureZdo`, `prefab`, `enemyToken`, `lastHitByLocalPlayer`,
  `lastHitAttackerKind`}, at most 4 in a burst and 2/s. The server keeps them per peer for
  30 s (32 max) and exposes them through `CompanionKillVerdicts.HasSession` /
  `TryTake`, used only to veto or confirm a kill the server detected itself.
- **Game thread.** The client hook reads a few fields in a `Character.OnDeath` prefix and
  sends in the postfix; nothing awaits the server. Server work is per-message, bounded (64
  KiB envelopes, 256 stacks) and rate-limited per peer and message type.

Server log lines to grep in `BepInEx/LogOutput.log`:

```
Takaro Valheim inventory companion RPC registered (optional client mod, protocol 3).
Takaro Valheim inventory companion hello sent to peer <uid> (protocol 3; a vanilla client ignores it).
Takaro Valheim inventory companion negotiated with peer <uid> (<name>): protocol 3, companion <version>. ...
Takaro Valheim inventory companion snapshot accepted from peer <uid> (<name>): <n> stack(s), client-reported.
Takaro Valheim inventory companion kill verdict from peer <uid> (<name>): creature=... (client-reported).
Takaro Valheim inventory companion on peer <uid> (<name>) speaks protocol <x>; this server needs protocol 3. Ignoring it: ...
```

### Server-side chat relay

The server adds one `Takaro` entry to the player list it sends to clients. The entry exists
only in the outgoing packet; the server's own player list and history never contain it.
Vanilla clients send each chat line once per player-list entry and only render chat from
senders on that list, so this entry makes:

- player chat reach the server even when a player is alone on it, and
- server messages render as normal chat with the sender name.

Players therefore see a `Takaro` entry in the in-game player list. The startup log line
`Takaro Valheim chat participant 'Takaro' active (server-side chat relay).` confirms the
relay is running.

### Event sources and trust

- `chat-message` and `player-death` come from routed `Say`, `ChatMessage` and `OnDeath`
  RPCs. A packet is accepted only when its claimed sender equals the authenticated peer it
  arrived on and, for `Say` and `OnDeath`, it targets that peer's own character. Spoofed
  senders are rejected (unit-tested). The copies of one chat line a client sends (one per
  player-list entry) are collapsed within 3 seconds.
- `entity-killed` uses Valheim's own kill credit. When a creature dies, `Character.OnDeath` on
  the game that simulated it calls `Game.RegisterKill` for every player marked
  `Attackers<playerName>` on the creature. Reports for other players travel through the server;
  the report for that game's own player stays local. The server therefore sends each player a
  per-peer `PlayerList` that also lists that player a second time (same name and platform id,
  a server-owned character id, the "kill witness"), so the own-player report is routed to the
  server too (`Game.RPC_RegisterKill` is disabled on the dedicated server). Reports are
  accepted only from the authenticated peer they arrive on. The weapon is the killer's equipped
  item display name (bow for ranged kills) or `Unarmed`.
- Limit: Valheim credits every player who hit the creature, and the last hit
  (`Character.m_lastHit`) never leaves the simulating game, so without the optional mod a
  creature the player hit but something else finished still counts as the player's kill. With
  the mod, its client-reported last-hit verdict vetoes such kills; the server waits at most 3 s
  for it and otherwise uses its own credit. The mod never creates a kill.
- Game events are queued until Takaro accepts identify and flushed afterwards, so events
  raised while identifying are not lost.

### Main-thread constraint

Hook bodies stay on the Unity game thread only long enough to read the packet; sending and
serialisation run on pool threads. Valheim adapter calls are marshalled to the main thread
through a bounded `Update()`-drained action scheduler (`QueuedMainThreadActionScheduler`).

### Takaro protocol versions

`identify` offers Generic Game Protocol versions `[0, 1]` with a Capability Manifest
(`ProtocolHandshake`), and the connector speaks whatever `identifyResponse.protocolVersion`
names, per connection (missing means 0, so an older Takaro keeps working unchanged).

- The manifest declares exactly the `live-supported` actions of `capabilities.json`
  (testReachability is always allowed) and an `events.<type>` entry per event. listLocations is declared as `locations.list`
  although the registry keeps it `schema-fallback` until hosted takaro.io is checked, like the map.
- The world map is declared as the `map` capability (`WorldMapFrame`): one tiled Dimension
  `valheim` (the `dimension` every position reports), bounds = the world square ±10,500 m, +X
  right and +Z (north) up, 256 px tiles, zoom 0 to 4 (about 5 m per pixel at zoom 4). Version 1
  refuses `getMapInfo` and sends `getMapTile { dimension, zoom, x, y }` in the standard XYZ
  layout; those tiles are rendered from the same raster as the version 0 ones, off the main
  thread, and answer `not_found` until the raster is ready (Takaro retries). Version 0 keeps
  `getMapInfo`/`getMapTile { x, y, z }` unchanged.
- Version 1 failures use the standard error shape
  `{ "type": "response", "requestId", "error": { "code", "message" } }`; the connector's own
  codes map onto `invalid_args`, `not_found`, `unsupported`, `game_error` and `internal`. Array
  actions can now report a failure instead of letting the request expire. An undeclared
  action is answered `unsupported` without reaching the game.
- Version 1 events carry `streamId` (one per server process) and `seq` (assigned when the event
  is queued, so a resent event keeps it). Only `eventAck` releases them from the 1000-event
  buffer; after every reconnect the unacknowledged ones are resent in `seq` order. On version 0
  the ping/pong confirmation above is unchanged.
- A version 1 identify rejection closes the socket; the connector backs off (2 s doubling to
  60 s) instead of reconnecting at once. Identify goes out once per connection, when the socket
  opens; Takaro's `connected` message is only logged.
- On version 1, `getPlayerLocation` for a player who is not online answers `payload: null`.

### Game Profile

`identify` sends `game: "valheim"` and `connector: { "name": "takaro-valheim", "version" }`, and the
manifest declares `game.profile` (`GameProfile`):

- `connector.version` is the release version: `TakaroValheimReleaseVersion`, which
  `build-release.sh` passes and which otherwise defaults to `version.txt` (a test keeps them equal).
- `name` is `Valheim`; `version` is the running game build from `Version.CurrentVersion` (for
  example `1.0.17`; `GetVersionString()` would prefix the platform, `l-1.0.17` on Linux), omitted
  when it is empty or not 1 to 32 printable ASCII characters.
- `icon` is `assets/icon-256.png` (Steam library capsule art of app 892970, 256 × 256 PNG, at
  most 128 KiB), embedded in `Takaro.Valheim.Core`; `revision` is the first 12 hex characters of
  its sha256 and `size` its byte length, both computed from the shipped bytes at startup. A
  changed icon therefore always gets a new revision. Takaro fetches it with `getGameIcon` only
  on version 1 and only for a revision it has not stored or rejected.
- The icon is declared in every identify: a manifest without it makes Takaro drop the stored
  icon.
- The connector dials Takaro only once the world has loaded. Takaro starts its sync jobs on
  identify, and each one that finds the server not ready counts as a failed reachability probe:
  a burst of them backs its polling off for up to half an hour.
- If the profile cannot be built, the connector still connects without it (Takaro then shows
  the `game` identifier).

## Configuration

One file, `BepInEx/config/com.takaro.valheim.cfg`, a BepInEx-style INI with a `[Takaro]` section,
outside the plugin folder an upgrade replaces. Nothing ships in the zip. `ConnectorConfigStore`
reads it; the plugin does not bind settings through `Config.Bind`, so BepInEx never rewrites it.

- Missing at load (plugin `Awake`, before the world loads): the connector creates it
  (`ConnectorConfigFiles.NewFile`) with every key, short comments, an empty token, a new UUID
  `identityToken` and `serverName = <-name launch argument, else Valheim Server> (<first 8
  identity characters>)`.
- Present with an empty `identityToken`: a new UUID is written into that one line (other lines,
  comments and unknown keys stay). Nothing else is ever written. Writes go through a temp file
  that starts as a copy of the file, so the mode is kept.
- An empty `serverName` is announced as the unique name above (not written): Takaro answers 409
  to a second game server with a name the domain already has. A 409 rejection gets its own banner.
- A file that cannot be written: the identity stays in memory for this run and the write is
  retried on the next check.
- Upgrade from an older version (`LegacyConfigMigration`): a file that starts with the 4.2.x
  header (`## Written by the Takaro Valheim connector: ...`) or BepInEx's 4.1 header is rewritten
  once into the current format with the settings that version used. For 4.2.x that is
  `BepInEx/plugins/TakaroValheim/takaro.cfg` over the saved file over the default, as 4.2.x
  resolved them (the saved file holds only the two tokens; its other keys are written-out
  defaults); `takaro.cfg` is then renamed to `takaro.cfg.migrated`. `serverName = Valheim Server`
  becomes the unique name 4.2.x announced. A 4.1 file with a token but no `identityToken` keeps
  `serverName` as its identity, as 4.1 identified. A file in the current format is never migrated.

Keys and defaults: `registrationToken`, `serverName` (see above), `identityToken`,
`takaroWsUrl` (`wss://connect.takaro.io/`), `logLevel` (`Information`), `enableLogEvents`
(`true`), `commandAllowlistExact` (`help`), `commandAllowlistPrefixes` (empty), `chatSenderName`
(`Takaro`, at most 128 characters). Lists split on `;` or `,`. Unknown keys are ignored. There are
no environment variables.

Runtime: a 5 s timer compares the whole text of the file (not mtime); a changed text is applied
only when a re-read 1 s later is identical, so an in-place save caught half-way is not taken. A
change to `takaroWsUrl`, `registrationToken`, `identityToken` or `serverName` calls
`TakaroWebSocketRunner.UpdateSettings`, which cancels the current attempt (connect, receive or
backoff wait), aborts the socket and connects at once with a fresh backoff; an emptied token
disconnects and shows the banner. Other keys log that a restart applies them. A file without a
`[Takaro]` section (empty, half-saved), a deleted one or one that cannot be read keeps the current
settings and is retried on the next tick; it is never overwritten. With no token the runner does
not connect and logs a banner naming the file; a rejected identify logs a banner (name, message
and HTTP status only) and retries with backoff (2 s doubling to 60 s) until the settings change.

BepInEx 5 has no config file watcher of its own (`ConfigFile.ConfigReloaded` only fires after an
explicit `Reload()`), hence the polling.

Never commit registration or identity tokens.

## Capability registry

`capabilities.json` uses three statuses, independently of its ownership/source metadata:

- `live-supported` — the path has valid historical live evidence.
- `schema-fallback` — the connector action/schema is available or live-proven, but Takaro's
  standard route cannot yet expose it end to end.
- `unsupported` — the path is unavailable or still lacks exact live proof.

Ownership values are `server-owned`, `upstream-blocked` or `unsupported`.

### Actions

| Action | Status | Source and behavior |
| --- | --- | --- |
| `testReachability` | `live-supported` | Reports connector reachability. |
| `getPlayers` | `live-supported` | Reads the Valheim dedicated-server player list. The `Takaro` chat entry is never included. |
| `getPlayer` | `live-supported` | Filters the server player list; `null` for a player who is not online. Takaro uses it for whisper recipients and for triggering a command by API. |
| `getPlayerLocation` | `live-supported` | Uses only a real peer/public position or a fresh 30-second server-observed last-known position; an unavailable lookup is rejected through a schema-valid payload error. |
| `getPlayerInventory` | `live-supported` | Ownership `client-reported`: needs the optional inventory companion on that player's game (live-proven 2026-10-02). Valheim keeps inventories in the client profile and the server only sees equipped visuals, so without a fresh companion snapshot it returns an error instead of a fabricated `[]`. |
| `giveItem` | `live-supported` | Drops the items at the player's server-known position; the vanilla client's auto-pickup puts them in the bag (2026-10-01: 5 Raspberries and a Club landed in the inventory). |
| `sendMessage` | `live-supported` | Sent as normal chat from the `Takaro` player-list entry, globally or to one recipient. The trimmed `opts.senderNameOverride` is used for that message; a missing or blank value displays as `chatSenderName` (default `Takaro`). |
| `executeConsoleCommand` | `live-supported` | Runs only exact or prefix-allowlisted commands. |
| `listItems` | `live-supported` | Lists item prefabs a player can hold, with English display names. Creature attacks and creature-only gear (no inventory icon, no recipe, never dropped) are left out. |
| `listEntities` | `live-supported` | Lists non-player character prefabs visible to the server, with English display names. |
| `getPlayerProgression` | `live-supported` | Ownership `client-reported`: needs the optional inventory companion on that player's game. Protocol version 1 only, declared as `players.progression` with source `client-reported`. One track per skill, no `character` track because Valheim has no character level. |
| `listLocations` | `schema-fallback` | The notable places only (`NotableLocations`): Sacrificial Stones, the boss altars and The Queen's Infested Citadel, Haldor, Hildir's Camp and the Bog Witch's Camp, one entry per placed `ZoneSystem` instance with its English name, ground position, dimension `valheim` and code `<prefab>@<x>_<z>`; the other ~11,000 instances (runestones, camps, ruins) are left out. `[]` only after `LocationsGenerated`. Declared on protocol version 1 as `locations.list` and proven there on Takaro staging (dashboard Resync Locations); version 0 Takaro throws `NotImplementedError` before asking, and hosted takaro.io is not yet verified. |
| `getMapInfo` | `schema-fallback` | `enabled:true` once the world-map raster is ready, with `maxZoom` 4, `mapBlockSize` 128 (metres per tile at `maxZoom`) and a 21,000 m extent on every `mapSize*` axis. Answered off the Unity main thread. |
| `getMapTile` | `schema-fallback` | Base64 128 px PNG for `{x, y, z}` (`zoom` accepted), rendered off the main thread from the raster that `ValheimWorldMap` samples from `WorldGenerator` on the main thread (4 ms per frame, cached in `BepInEx/cache` per seed). Tiles outside the world answer `tile_out_of_range`; before the raster is ready, `map_not_ready`. |
| `teleportPlayer` | `live-supported` | Routes Valheim's built-in `RPC_TeleportTo` to the server-known character ZDO, and returns `character_unavailable` when that identity is missing. |
| `kickPlayer` | `live-supported` | Sends Valheim's built-in `Kicked` RPC and logs the supplied reason. It never calls `ZNet.Disconnect(peer)` directly, which is what previously crashed the headless server. |
| `banPlayer` | `live-supported` | Writes the player identifier into Valheim's official ban list and disconnects them with the built-in `Kicked` RPC. Valheim's ban list stores only one identifier per line, so the connector keeps the reason and `expiresAt` in `com.takaro.valheim.ban-terms.json` next to the config, reports them in `listBans`, and lifts a timed ban itself within 5 seconds of its end. |
| `unbanPlayer` | `live-supported` | Removes the identifier from Valheim's official ban list; `listBans` then returns an empty array. |
| `listBans` | `live-supported` | Reads Valheim's official ban entries, with the reason and `expiresAt` the connector stored for bans issued from Takaro. |
| `shutdown` | `live-supported` | Writes its success response before quitting, then shuts down on Unity's main thread. Valheim performs a clean `ZNet` shutdown and the server process exits. |
| `getGameIcon` | `live-supported` | Protocol version 1 only. Serves the shipped `assets/icon-256.png` (embedded in `Takaro.Valheim.Core`) as base64 under the revision declared in `game.profile`, off the main thread. See "Game Profile". |

### Events

| Event | Status | Source and behavior |
| --- | --- | --- |
| `log` | `live-supported` | Emits connector log events. |
| `player-connected` | `live-supported` | Derived from dedicated-server player snapshots after a real server position is observed. |
| `player-disconnected` | `live-supported` | Derived from the same snapshot tracker. |
| `chat-message` | `live-supported` | Routed `Say`/`ChatMessage` RPCs from the authenticated peer, collapsed within 3 seconds; works when a player is alone. |
| `player-death` | `live-supported` | Routed `OnDeath` RPC targeting the authenticated peer's own character, with player, position and timestamp. |
| `entity-killed` | `live-supported` | Valheim's own kill credit (`Game.RegisterKill`) via the kill-witness player-list entry; every player kill counted; assists vetoed only with the optional mod (see *Event sources and trust*). |
| `player-positions` | `live-supported` | On protocol v1, at least three seconds after the previous acknowledgement, a single Unity-thread snapshot of all online players is pushed when each has a current server-observed position. The 30-second `getPlayerLocation` cache is never used for this batch. Live-verified on Valheim 1.0.32 through Takaro staging, including movement, current-position chat commands, a quiet online connection and fresh-stream reconnect. |

## Server-owned action semantics

`giveItem` creates world drops at the player's server-known position, and the vanilla
client's auto-pickup collects them into the bag. A world drop is not a private mutation:
another player standing on the same spot could pick it up first. **This applies to shop
deliveries too**, since a shop claim delivers through `giveItem`. Takaro returns the empty
success payload, so the API cannot tell whether the player has picked the items up yet.

The adapter accepts at most 1,000 items and 100 world-drop stacks per request, validates
quality, resolves prefab codes or display/name tokens, splits oversized stacks, and returns
an error when no server-owned player position is known.

Player location never returns a fabricated origin. A live peer/public observation is cached
for 30 seconds so Takaro can enrich a disconnect with the player's real last-known
position; the cache is player-keyed, expires, and clears when Valheim replaces its
network/world instance. `player-connected` emission waits until such a real observation
exists. If no current or fresh observation exists, the connector sends the position DTO's
required numeric fields plus `payload.error`. At Takaro source commit `0c63cf1c`, the app
connector validates that payload and `Generic.requestFromServer` rejects `payload.error`
before returning a position. Root-level response metadata is not used by that consumer.

The dedicated server cannot read inventories itself; `getPlayerInventory` answers only from
a fresh inventory-companion snapshot and otherwise never becomes a fabricated empty array.

Other failure-capable actions return immediately. At Takaro source commit `0c63cf1c`,
validation-free actions such as `giveItem`, messaging, teleport, moderation and shutdown
accept `{ error: "code: message" }`, which `Generic.requestFromServer` rejects without
waiting for a timeout. Validated object actions add only their required DTO fields before
the same payload error; `testReachability` instead returns `connectable:false` with an
actionable reason because that route bypasses the Generic error check. Array-validated
actions cannot carry a top-level JSON error; their ordinary server-owned paths return
arrays, and any actual failed array path is suppressed rather than fabricating an empty
result.

The connector distinguishes a confirmed empty collection from an unavailable Valheim
runtime source. `getPlayers`, `listItems`, `listEntities`, `listLocations` and `listBans`
return `[]` only when their required server singleton and collection exist. During world
startup or reload, `runtime_unavailable` is suppressed for these array DTOs and lifecycle
polling preserves its prior snapshot instead of fabricating an empty server or a false
disconnect. A missing `getPlayer` match returns `null` on version 1 and an immediate
`player_not_found` payload error on version 0.

## Evidence boundary

Historical dedicated-server evidence from 2026-06-21/22 and the 2026-07-10 turn runs covers
vanilla-client player location, built-in teleport, moderation, delayed shutdown, player
connect/disconnect persistence, and an official raw `listLocations` response containing
11,293 nested locations (since narrowed to the notable places). The standard Takaro route works
only on protocol version 1, proven on Takaro staging, so that action is `schema-fallback`, not
`live-supported`. `getMapInfo` and `getMapTile` were
live-proven on 2026-10-11 on Takaro staging only; hosted takaro.io has not been checked and has
shown no map tiles for Generic servers, so both are `schema-fallback` too.

On 2026-09-02 the deployed `2.0.1` artifact was run against the reusable Takaro connector
acceptance checklist with a real game client attached. That run moved `kickPlayer`,
`banPlayer`, `unbanPlayer` and `shutdown` from `unsupported` to `live-supported`, re-proved
the module command loop and the shop purchase path end to end, and found that `banPlayer`
discards the ban reason.

The 2026-10-01 server-only run (Valheim 1.0.16, vanilla client) proved `chat-message`,
`sendMessage` (global, whisper and `opts.senderNameOverride`, rendered in normal chat),
`player-death`, `giveItem` with auto-pickup, `teleportPlayer`, catalogue display names and
the identify-gated event queue. Ledgers and handoffs for these runs are kept in the private
workspace repo.

## Release build

CI builds and publishes through `.github/workflows/valheim.yml`, which hands off to the
shared `connector-release.yml`: one build job per target, a second build of the same commit
compared byte for byte, then aggregate publication with `SHA256SUMS`, the legacy asset
alias and a compatibility record naming the exact inputs.

Locally, from `games/valheim/`:

```bash
./scripts/setup-environment.sh --target linux-1.0.32
./scripts/build-release.sh 0.1.0 dist --target linux-1.0.32
```

`setup-environment.sh` writes game compile references only to
`VALHEIM_REFERENCE_CACHE_DIR`, which defaults to `_data/references/<fp16>`. A valid Managed
directory can be reused read-only from any configured location. An invalid non-empty
directory is writable only when it carries the setup script's completed ownership marker;
otherwise setup refuses and directs the caller to a separate cache. The legacy
`VALHEIM_SERVER_DIR` variable remains a safe fallback for read-only valid references or
explicitly owned/empty caches, but it must not point setup at a live dedicated-server
installation. BepInEx comes from the pinned Thunderstore
`denikson/BepInExPack_Valheim` version, verified by sha256 and by the version its own
`manifest.json` declares, and published atomically into `_data/deps/bepinex/<fp16>`: a
failed download or a hash mismatch leaves the previous pack exactly as it was.

The release produces two zips per target, named after the target
(`takaro-valheim-plugin-linux-1.0.32-<version>.zip` and
`takaro-valheim-inventory-companion-linux-1.0.32-<version>.zip`), each with a `.meta.json`
sidecar recording the target, the fingerprint and the role (`server-plugin` or
`client-companion`). The unsuffixed names `takaro-valheim-plugin.zip` and
`takaro-valheim-inventory-companion.zip` are published alongside as byte-identical aliases of
the default target. The plugin zip contains the dedicated-server plugin, Core, the shared
protocol and required runtime dependencies; the companion zip contains only the companion,
the shared protocol and its runtime dependencies. Neither carries the other's assemblies,
the companion carries nothing that talks to Takaro, and both exclude host-provided game,
Unity, BepInEx, Harmony, Jotunn, debug and host files. `takaro-maint deploy` unpacks the
plugin and only parks the companion zip in `takaro-companion/`.

## Versioning

The release version argument must be valid SemVer with major, minor and patch values no
greater than 65534. The exact full SemVer remains in assembly informational/package
metadata, the packaged README and `manifest.json`. BepInEx 5 parses its loader-facing
attribute with `System.Version`, so that one value is deliberately normalized to numeric
`major.minor.patch`; stable versions such as `1.0.0` therefore match exactly, while a
version such as `1.0.0-rc.1+build.2` loads as `1.0.0`. Numeric assembly/file metadata uses
`major.minor.patch.0`. The build generates both compile-time values under the intermediate
output directory and does not edit tracked source files.

Environment setup requires the host `file` utility to identify every required Valheim and
BepInEx DLL as a real `PE32 ... Mono/.Net assembly`. Compile references and the BepInEx
pack are each built in a sibling staging directory, validated there, marked as an owned
cache only after validation, and published by directory rename with rollback, so a failed
or interrupted run leaves whatever was there before byte-identical and never injects or
replaces files inside an unowned live server tree.
