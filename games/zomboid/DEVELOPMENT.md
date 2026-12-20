# Project Zomboid connector — development

Developer and architecture notes for the Takaro Project Zomboid connector. Operator-facing
install instructions live in [README.md](README.md).

## Overview

A server-side-only Java agent for Project Zomboid Build 42 dedicated servers that connects to
Takaro through the Generic Connector Protocol over WebSocket. It loads into the server JVM with
`-javaagent`, hooks game methods for events, and runs Takaro actions on the game main thread. No
client-side mod and no Workshop item are required.

## The target

This connector is built for one exactly pinned server build, declared in
`catalog/zomboid/targets/linux-42.20.4.json`: Steam app 380870, branch `public`, build
24909836, the three depot manifests that make up a Linux install, the sha256 of
`java/projectzomboid.jar`, the bundled Zulu JDK 25, the server image by digest, the JDK
toolchain image by digest and every build dependency by sha256.

Everything that needs to know which build this is asks the catalog for it:

```sh
maintenance/bin/takaro-maint targets resolve --game zomboid --format env --prefix ZOMBOID
```

The scripts, the rig (`dev-servers/lib/games/zomboid.sh`, `dev-servers/compose/zomboid.yml`)
and `.github/workflows/zomboid.yml` all consume those `ZOMBOID_*` keys. No script, compose
file or workflow carries a game build, an image tag, a jar hash or an artifact name of its own.

**There is no implicit source of compile references.** The only source of
`projectzomboid.jar` is `takaro-maint steam references`, which downloads it from the pinned
depot manifests. A bind mount, a running container and a SteamCMD branch head are not sources:
none of them can say which build it just handed over. A reference jar whose sha256 is not the
target's exits 5, with no override and no warning-only path.

## Quick start

From the monorepo root:

```sh
just zomboid-setup      # stage the pinned projectzomboid.jar as a compile reference
just zomboid-build      # unit tests + shaded -javaagent jar
just zomboid-deploy     # build and deploy the agent into dev-servers/_data
just zomboid-up         # start the dev server with the agent attached
```

Or from inside `games/zomboid/`, per catalog target:

```sh
./scripts/setup-environment.sh --target linux-42.20.4            # the pinned game jar
./scripts/test.sh --target linux-42.20.4                         # core + agent JUnit suites
./scripts/build-release.sh 1.0.2 /tmp/dist --target linux-42.20.4 # the release jar
```

Gradle always runs inside the target's pinned JDK image (`build.toolchain`), so there is no
host JDK to install and no host-JDK branch to keep in step. PZ B42 ships Zulu OpenJDK 25 and
`projectzomboid.jar` is class-file v69, which a JDK 21 `javac` cannot read; `core` targets
bytecode 21, `agent` targets 25.

### What lands where

| Path | What |
|---|---|
| `games/zomboid/_data/references/<fp16>/` | the pinned `projectzomboid.jar`, scoped by target fingerprint |
| `games/zomboid/_data/dist/<fp16>/` | the built agent jar for that fingerprint |
| `games/zomboid/_deps/projectzomboid.jar` | a symlink into the reference directory, for a bare `./gradlew build` |
| `<dest>/.takaro/installed-target.json` | the ledger: which target a server directory holds |
| `<dest>/.takaro/steamcmd-stub/` | the SteamCMD stub (see below) |

All of it is ignored by git.

## Verifying a target

```sh
maintenance/bin/takaro-maint build  --game zomboid --target linux-42.23.0 \
    --version <v> --out /tmp/dist --toolchain container
maintenance/bin/takaro-maint verify --game zomboid --target linux-42.23.0 \
    --artifacts /tmp/dist --out /tmp/reports --run-id local --startup-timeout 900 \
    --checks build,startup,identify,heartbeat,players,agent-load,pinned-install,hooks-bound,catalog,rcon,action,reconnect,stop
```

The run installs the pinned build into a temporary directory, deploys the jar, boots the
server image and drives it from a fake Takaro. It reaches report level `startup`, which is
what the target's `verification.required` asks for: `release assemble` refuses a release of
`linux-42.23.0` that carries no passing report. Without `--checks` the same run selects
the same checks, because the base checks this game cannot pass are excluded by its hooks.

### In CI

`.github/workflows/zomboid.yml` hands the release to `connector-release.yml` with
`runtime: true`, so every candidate and maintained target gets a
`release / verify (zomboid, <target>, …)` job that runs the command above (no `--checks`,
`--startup-timeout 900`, run id `gha-<run>-<attempt>`) and uploads
`verify-zomboid-<target>` with `report.json` and every log, even when a check failed.
`publish` waits for it, so neither the rolling `zomboid-dev` build, a PR build nor a stable
release is published from a run whose verification failed.

| | |
|---|---|
| Trigger | push to `main` and pull requests touching `games/zomboid/**`, `catalog/zomboid/**`, `maintenance/**`, `scripts/**` or the two workflows; release-please's `workflow_call`. A pull request that changes none of the connector's build inputs (`scripts/pr-build-scope.sh`) skips the build and so the verify leg. |
| Runner | `ubuntu-24.04` (x86_64, 4 vCPU, 16 GB RAM), Docker from the image. No secrets, no Steam account: the depots are anonymous. |
| Disk | ~15 GB: the depot cache (7.2 GB) and its installed copy (7.2 GB), plus the server image. |
| Memory | the server container is capped at 3 GB (`MAX_RAM=2048m` heap). |
| Time | 40 min job budget; the leg took 5 min with a cold cache and 3½ min with the depot cache warm, of which the boot to `*** SERVER STARTED ***` is about 100 s. `runtime_depot_cache: true` keeps the three depots under the `zomboid-depots-<fp16>` cache key (2.1 GB compressed), saved even when a check failed, so only a re-pinned target downloads again. |
| Isolation | a `mktemp -d` install and data directory, world `takaro-verify`, no published host port, containers labelled `tm.run=gha-<run>-<attempt>` and removed in `finally` and again by an `always()` step. Logs are written by the harness with the run's own throwaway passwords only. |

A run fails, and the release with it, when the agent is not picked up, a hook binds no
method (`premain: hooks installed; unbound: [...]` or `matcher bound nothing`), a hooked
class is never transformed, the tick hook never confirms, the agent's `target-check` reports
a jar, target or fingerprint other than the catalog's (with `TAKARO_TARGET_POLICY=enforce`
it then installs no hooks at all), or an action, the reconnect or the stop does not answer.

Two things the run does that a reader would otherwise have to guess at:

- **The depots deliver every file 0644.** Steam records which files are executable, but a
  tree taken straight from the manifests has no executable bit anywhere, and the image's
  entrypoint cannot then run `start-server.sh`. The install restores the bit on what the
  files are — ELF images and shebang scripts — rather than on a list of names.
- **A verification run sets `USE_STEAM=false`.** The rig runs a Steam-visible server; a
  verification run is not one, and a server that cannot reach the Steam master servers
  shuts itself down ("Failed to connect to Steam servers"). `-nosteam` touches nothing the
  checks look at: RCON, the hooks and the WebSocket are all inside the JVM.

Four base checks are deliberately not in that list, because each reads something this game
does not write:

| Base check | Why it is excluded | Replaced by |
|---|---|---|
| `connector-load` | reads `inputs.loader.loaderVersion`, a Fabric-shaped field | `agent-load` (the agent's own `target-check` line) |
| `catalog-items`, `catalog-entities` | spot-check Minecraft registry ids | `catalog` (`Base.Axe` → "Axe", `Zombie` → "Zombie") |
| `console` | sends `say`, which is not a Project Zomboid console command | `rcon` (`players` → `Players connected (0)`) |
| `shutdown` | waits for the container to exit; this image's entrypoint owns the exit | `stop` (quit lines, then `docker stop`) |

Two checks exist only for this game: `pinned-install` (the SteamCMD stub spoke and SteamCMD
never ran) and `hooks-bound` (every hooked class is instrumented and the tick hook fires).
Four classes are transformed as they load and the listener says so; `IsoZombie` and
`ZLogger` are already loaded when `premain` runs, so they prove themselves differently —
the watchdog retransforms `IsoZombie` and announces it, and `ZLogger`'s advice announces
itself the first time the server writes a log line.

`catalog` asks for human display names (`Base.Axe` → "Firefighter Axe"). The agent leaves out
the ~200 item scripts marked `hidden`: the game uses them to draw wounds, worn bandages,
make-up and zombie damage on a body. A dedicated server loads its translations before its
mods, so the agent reads the mods' `ItemName.json` itself, with the game's own loader. The few
items that still have no name get their code spelled out (`Base.FruitSaladClay` → "Fruit Salad
Clay"). The check fails when more than 10% of the rows show a script id, or more than half of
the item names are only the code spelled out: that is what a broken lookup looks like.

### Coverage limits

`hooks-bound` proves the player-lifecycle hooks — connect, disconnect, chat, death,
zombie-killed — are **bound, not fired**. Firing them needs a connected game client, which an
unattended run does not have, so the check says so in its own detail and the report carries the
same sentence.

What stays manual coverage, proven with a real client on the rig: the `player-connected`,
`player-disconnected`, `chat-message`, `player-death` and `entity-killed` events, and every
player-scoped action (`getPlayerLocation`, `getPlayerInventory`, `giveItem`, whisper
`sendMessage`, `teleportPlayer`, `kickPlayer`, `banPlayer`/`unbanPlayer`). Each needs a
spawned `IsoPlayer`, which only a connected client creates. The client run of 2026-12-14 on
`linux-42.23.0` proved all of them.

## The runtime target guard

`TargetGuard` runs first in `premain`. It reads `META-INF/takaro-target.json` out of its own
jar, finds `projectzomboid.jar` on the JVM's class path, hashes it, and logs exactly one line:

```
[Takaro] target-check: {"result":"ok","policy":"enforce","target":"linux-42.20.4",...}
```

`TAKARO_TARGET_POLICY` decides what a mismatch means: `enforce` (default) installs no hooks at
all, `warn` continues after saying so, `off` does not hash. Two results are never a refusal:
`unpinned` (a jar built without a target — a developer's own build) and `no-game-jar`
(`premain` runs three times per boot and only the last JVM loads the game).

## The rig

`dev-servers/scripts/install.sh zomboid` installs the pinned build into
`dev-servers/_data/zomboid/server` — no first boot, no SteamCMD, no branch head — and
`start.sh` refuses to start a directory that does not hold that target.

The server image runs `steamcmd.sh +runscript install_server.scmd`
(`app_update 380870 … validate`) on every start and exposes **no** environment knob to turn it
off. So the install writes a stub `steamcmd.sh` under `<dest>/.takaro/steamcmd-stub/`, and the
compose file mounts that directory read-only over the image's own steamcmd directory: the
update step then runs the stub, prints one line and exits 0. Because the install directory is
no longer reverted, the agent lives in it (`Takaro/TakaroConnector.jar`) rather than in the
cache directory.

To migrate an existing development server installation:

```sh
dev-servers/scripts/stop.sh zomboid \
  && mv dev-servers/_data/zomboid/server dev-servers/_data/zomboid/server.pre-catalog \
  && dev-servers/scripts/install.sh zomboid
```

The old agent jar in `dev-servers/_data/zomboid/config/Takaro/` is simply ignored once
`JAVA_TOOL_OPTIONS` points at the install directory.

## Re-pinning after a Project Zomboid update

```sh
maintenance/bin/takaro-maint steam pin --game zomboid --target linux-42.20.4 --metadata
```

reports which depot manifests moved. Do not re-pin this target to the new head: the ByteBuddy
hooks are pinned to 42.20.4 signatures. Re-pin the hooks with `scripts/dump-signatures.py`
first, then add a new target file for the new build.

## Architecture

Project Zomboid's Lua (Kahlua) sandbox exposes no networking and fires no server-side
connect/disconnect/chat/death events, so the connector is a **Java agent inside the dedicated
server JVM**, not a Lua mod:

- A `premain` agent installs [ByteBuddy](https://bytebuddy.net/) `Advice` hooks on the server
  classes and opens the outbound WebSocket to Takaro.
- **Events** are method hooks: `GameServer.receivePlayerConnect` / `disconnectPlayer` (with a
  `GameServer.Players` reconciler as the source of truth), `ChatServer.sendMessage`,
  `IsoPlayer.onKilled` (death), `IsoZombie.onKilled` (entity-killed), and a `ZLogger` /
  `EventManager` `log` source.
- **Actions** (`getPlayers`, `giveItem`, `teleportPlayer`, `banPlayer`, …) are marshalled onto
  the game main thread via a queue drained from a per-tick hook, then answered/executed; console
  commands go through `GameServer.rcon`.
- The agent shades and relocates its dependencies (ByteBuddy, Java-WebSocket, Gson) so it is
  safe to load alongside the game and other agents.
- `IsoZombie` loads at server boot and slips past the on-load transformer, so a watchdog
  explicitly `retransformClasses()` the late types.

Because it runs on the JVM, this connector requires editing how the server starts (a JVM
argument), the same install tier as Rust's Carbon preload or Valheim's BepInEx.

## Injection paths

Drop `TakaroConnector.jar` in the server cache dir (`<cachedir>/Takaro/`) and inject it into the
server JVM. In order of preference:

1. **`JAVA_TOOL_OPTIONS`** env var (Docker / self-hosted):
   `-javaagent:<jar>`. Zero file edits. Putting the jar in the cache dir
   (`<cachedir>/Takaro/`) survives a SteamCMD `validate`, which is what an unpinned server
   needs; the dev rig instead pins the install and stubs the updater, and keeps the jar in
   `<installdir>/Takaro/`. This is the path the dev server and the live proofs use.
2. `vmArgs` in `ProjectZomboid64.json` — works, but SteamCMD `validate` reverts it; re-apply
   after game updates.
3. `-javaagent:<jar> --` as a launch option before the `--` separator.

## Configuration

One file, `TakaroConfig.txt`, in the folder that holds the agent jar (`<Zomboid>/Takaro/`,
resolved by `TakaroPaths` from the jar's own location, so Linux and Windows alike). The README
upgrade replaces only the jar, so the file is never overwritten. `-Dtakaro.configFile`,
`-Dtakaro.logFile` and `-Dtakaro.bansFile` override each file. The release ships no config.

- Every key: `TAKARO_*` env, else the file (`ConfigFiles.resolve`). The env is never written.
- The connector writes the file in exactly two cases, on the first tick: it is missing (the
  template in `agent/src/main/resources/io/takaro/zomboid/agent/TakaroConfig.txt` with a new
  UUID `identityToken`), or its `identityToken` is empty (a new UUID, or the one in use when it
  was emptied while running). Takaro refuses an empty identity, so a new UUID orphans nothing.
- Phases, because `premain` runs in all three JVMs of the launch chain: `load()` in premain only
  reads; `prepareForStart()` on the first tick (real server JVM) does those writes; then a
  daemon thread polls the file every 5 s (`poll()`), compares the text, and applies a change
  only when a second read 300 ms later sees the same text. A missing file keeps the current
  settings; an emptied token disconnects.
- Rewrites are atomic (tmp + move) and keep the file's owner and mode (a new file takes its
  folder's owner), so a server running as root does not lock the owner out of the file.
- `TakaroConnector` serialises connect, `applyConfig` and shutdown on one lock. A changed URL,
  token or identity retires the current socket (`TakaroWebSocketClient.retire()`: no reconnect,
  no identify, no events) and connects at once, skipping backoff. No registration token: a `*`
  banner naming the file, no socket. A rejected identify: a banner (409 has its own), only the
  error's name, message and HTTP status are logged, the socket is closed and retried with
  backoff (Takaro keeps an unidentified socket open). Close codes 1008/4001/4003 stop retrying
  until the file changes.
- Reconnect timing (`ReconnectPolicy`): a connection that was identified and stayed up 10 s
  reconnects after 0.2-0.9 s, so Takaro sees it back within about 2 s. Only consecutive failures
  back off: 2 s doubling, jittered to [d/2, d], capped at 60 s; the streak resets only after the
  next stable identify. Java-WebSocket's ping check (10 s) drops a silent dead link after 15-25 s,
  which then takes the fast retry. Unacknowledged events stay in the `EventOutbox` and are resent
  after the next identify.

Env overrides: `TAKARO_WS_URL`, `TAKARO_IDENTITY_TOKEN`, `TAKARO_REGISTRATION_TOKEN`,
`TAKARO_DEBUG`, `TAKARO_LOG_EVENTS`, `TAKARO_SERVER_CHAT_NAME`, `TAKARO_DEBUG_CATALOG`,
`TAKARO_PROTOCOL` (`0` = file key `protocol=0`: offer protocol 0 only, no map).

`debugCatalog` logs the `listItems`/`listEntities`/`listLocations` sizes once at start — a
server-side way to prove the catalogue when no Takaro REST driver is available.

## Protocol v1 and the map

`identify` offers `protocolVersions: [0, 1]` with a Capability Manifest (`core/Capabilities`:
the 16 action capabilities, `server.shutdown`, seven `events.*`, `game.profile`, and `map`
once ready). The version Takaro returns in `identifyResponse` holds for that connection; a
missing value is 0.

- **Item icons** (`items.icons`, `agent/ItemIconCatalog`): on the first tick the game's own
  file map (`ZomboidFileSystem.activeFileMap`) resolves each item's `media/textures/Item_<Icon>.png`,
  so mod load order decides as it does in the client. A daemon thread hashes those files
  before the connector connects, so every Item sync reports `iconHash`. `getItemIcons` runs
  off both the game and socket threads and re-hashes each file before serving it, skipping
  one that changed. Dedicated servers ship no vanilla item art, and `.pack` art is not read.
- **Game profile** (`core/GameProfile`): every identify, on both versions, sends
  `game: "zomboid"` and `connector: {name: "takaro-zomboid", version}`. The version is
  `games/zomboid/version.txt` (or `-Pversion`), written into the jar as a resource by
  `core/build.gradle.kts`, never typed by hand. `game.profile` declares the name
  `Project Zomboid`, the running build from `Core.getGameVersion()` plus `buildVersion`
  (`42.21.0`), and the icon: `games/zomboid/assets/icon-256.png` (256 x 256 PNG, at most
  128 KiB) embedded in the jar, with `revision` = the first 12 hex of its sha256 and `size` =
  its byte length. Takaro fetches it with `getGameIcon` (protocol 1 only), answered in one
  response with the whole file base64 encoded. A changed PNG gets a new revision by itself.

- **Errors** on protocol 1 are `{error: {code, message}}` (`ProtocolException` codes;
  `IllegalArgumentException` → `invalid_args`, `UnsupportedOperationException` → `unsupported`,
  anything else → `game_error`). Void actions and an unknown player's `getPlayer` /
  `getPlayerLocation` answer `payload: null`. Protocol 0 keeps the old string error and `{}`.
- **Events** go through `core/EventOutbox` (one `streamId` per process, `seq` from 1, 1000
  events, drop-oldest). They wait there until an `eventAck` covers them, and every identify
  resends the rest in order, so events produced during an outage are no longer lost. Nothing
  is sent before `identifyResponse`; if Takaro picks protocol 0 the buffer is flushed in the
  old shape.
- **Player positions:** protocol 1 declares `events.player-positions` with a 3-second receipt-paced interval.
  The game-thread bridge reads every connected player's current `IsoPlayer` location and emits
  one timestamped batch. If a connected player has no live character while loading or dead,
  it withdraws the push capability so Takaro can poll, and retries a complete roster every
  three seconds. It restores push when all players are readable and never substitutes cached
  coordinates or sends a partial roster. The ACK watchdog closes once per connection, outside
  the position lock, avoiding inversion with Java-WebSocket teardown. Chat events carry the
  author's live position when available. Position snapshots are discarded on disconnect
  and kept outside the gameplay outbox. A new snapshot is captured only after the matching receipt ACK plus the interval; reconnect starts a fresh stream and rejects captures from the old connection.
- **Map:** `agent/MapService` reads the server's `Map=` option, finds
  `<install>/media/maps/<map>/pyramid.zip` (the world-map raster the in-game map draws: 256 px
  PNG tiles per level plus `pyramid.txt` with the world bounds), and on a low-priority thread
  joins the most detailed level that fits Takaro's 8192 px limit into one JPEG (`PyramidMap`;
  vanilla: level 2, 4992 x 4032, about 2.4 MB, about 17 s). It is cached as
  `Takaro/map/<revision>.jpg` (revision = sha256 of the zip). Once it is ready, a `capabilities`
  replacement declares one `image` Dimension, `knox-county` (x right, y down, bounds = the
  pyramid bounds, 0..19968 x 0..16128), and Takaro pulls it with `getMapImage` chunks and cuts
  its own tile pyramid. On protocol 1, positions (`getPlayerLocation`, `listLocations`,
  `player-death`) name that Dimension in `dimension`, so Takaro stores players and locations
  under it; before the map is ready, and on protocol 0, they carry none.
  The floor `z` is not part of the plane. Map mods are only drawn if their folder ships a
  `pyramid.zip`. Grey areas of the image (the vanilla map's north-west, across the river) are
  squares with no map cells (no `.lotheader`), filled with `PyramidMap.BACKGROUND_RGB`.

## Takaro coverage

**23 of 24** capabilities (17 actions + 7 events) are live-supported, verified end to end
through the Takaro API against a real dedicated server with a live client (game build
42.20.4 b0bbce05d5; `events.player-positions` on 42.22.2). `listLocations` is `partial`: Build 42 exposes no named-location registry,
so the connector reads `SafeHouse.safehouseList` reflectively and returns `[]` until players
claim safehouses. The capability registry records the supported protocol surface.

## Chat sender name

`ServerChatName` (core) resolves the sender for `sendMessage`: Takaro's `opts.senderNameOverride`
(newer Takaro fills it from the server's **Server Chat Name** setting), else the connector's
`serverChatName` config (`TAKARO_SERVER_CHAT_NAME`); both trimmed, empty or whitespace counts as
unset. The config value is re-read on every message, so a hot-reloaded file applies at once.

- **A name resolves:** `Pz.sendGeneralChat` sends a General chat message whose author field is the
  name, so the client prints it as the sender (`[<name>]: <message>`; `[General]` in front when the
  player shows chat titles), globally or to the one recipient's connection. Server chat cannot do
  this: its client-side settings hide the author. It goes to each member's connection with
  `GeneralChat.sendMessageToPlayer`: `sendMessageToChatMembers` drops a message whose author is not
  an online player, and `ChatServer.sendMessage` would run the chat-message hook (an echo) and,
  with the game's own Discord bot on, post it there too.
- **General chat turned off on the server, or no name:** server chat as before, with the text
  `<name>: <message>` from `ServerChatName.render`; without a name the PZ server name
  (`GameServer.serverName`), else `"Server"`, stands in, exactly as earlier releases did.

## Tooling

- `scripts/lib-target.sh` — resolves the catalog target into `ZOMBOID_*` keys; sourced by
  every script here.
- `scripts/lib-gradle.sh` — runs Gradle inside the target's pinned JDK image and builds the
  `-P` properties that carry the target's identity into the jar.
- `scripts/setup-environment.sh` — fetches the pinned `projectzomboid.jar` from the pinned
  depot manifests and refuses anything whose sha256 is not the target's (exit 5).
- `scripts/test.sh` — the `core` and `agent` JUnit suites against that jar.
- `scripts/dump-signatures.py` — self-contained class-file parser for re-pinning the ByteBuddy
  hooks after a PZ update, including a `--code` disassembler for copying a command class's exact
  call sequence.
- `scripts/takaro-oracle.py` — drives the Takaro REST API to inspect/prove connector actions.
- `scripts/build-release.sh` — builds the shaded `-javaagent` jar at a given version.
- `scripts/live-proof.md` — the client-dependent live-proof checklist.
