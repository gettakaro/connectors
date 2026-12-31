# Rust Connector — Development

Developer notes for the Takaro Rust connector. Operators want [README.md](README.md) instead.

## Architecture

The plugin implements the [Takaro Generic Connector Protocol](https://docs.takaro.io/advanced/adding-support-for-a-new-game).
It runs inside the Rust server via the [Carbon](https://carbonmod.gg/) mod framework (it is written
against the Oxide/uMod plugin API, so Oxide loads it too) and connects outbound to Takaro over a
WebSocket. No port forwarding required.

```
[Takaro Backend]  <->  [TakaroConnector.cs]  <->  [Rust Server + Carbon]
                 WebSocket (outbound)         Direct C# game API access
```

Everything lives in one file: `mod/TakaroConnector.cs`.

## Features

- All 17 Takaro actions: `testReachability`, `getPlayer`, `getPlayers`, `getPlayerLocation`,
  `getPlayerInventory`, `listItems`, `listEntities`, `listLocations`, `executeConsoleCommand`,
  `sendMessage`, `giveItem`, `teleportPlayer`, `kickPlayer`, `banPlayer`, `unbanPlayer`,
  `listBans`, `shutdown`.
- 7 game events on protocol v1: `player-connected`, `player-disconnected`, `chat-message`, `player-death`,
  `entity-killed`, `log`, and `player-positions`. The game thread reads all online players' positions at least
  3 seconds apart; the batch is built and serialized on the thread pool. Chat carries the sender's live position on v1.
- WebSocket reconnection (`ReconnectPolicy`, region `takaro:reconnect`): a connection that was
  identified and stayed up for 10 s is retried 0.05-0.35 s after it drops, so it is identified
  again within about 2 s. Only consecutive failures back off: 1-2 s, 2-4 s, 4-8 s, ... with jitter,
  capped at 60 s, and the streak resets after the next stable connection. The plugin pings Takaro
  every 10 s; 30 s without any inbound frame closes the socket as dead (a blackholed link never
  sends a reset), and connect plus identify must finish within 20 s. Unacked v1 events are resent
  after every reconnect. `tests/protocol` covers the policy.
- Hot-reload support via Carbon (no server restart needed).

## Target and build

This connector is built and verified against one **catalog target**, not against "whatever Steam
and Carbon serve today". The record is `catalog/rust/targets/carbon-25454815.json`, and it pins:

| Half | Pinned by |
|---|---|
| The server | Steam app 258550, branch `public`, build id 25454815, os `linux`, and the **manifest id of each of the two depots** (258552 linux binaries, 258554 shared content) — plus a self-recorded sha256 for seven declared files |
| Carbon | The GitHub release asset `Carbon.Linux.Release.tar.gz` by **asset id**, sha256 and size, fetched from `https://api.github.com/repos/CarbonCommunity/Carbon/releases/assets/<assetId>` with `Accept: application/octet-stream`. Carbon's `production_build` tag is re-uploaded in place; GitHub never re-points an asset id, so a re-upload makes the pin unresolvable instead of serving other bytes. `catalog validate` refuses a non-retired target that pins a re-uploaded tag without `assetId` (`release-asset-by-id`). The API rate-limits anonymous callers, so `GH_TOKEN` (CI: the job token) is sent with that request only, never across the redirect |
| The runtime | `mcr.microsoft.com/dotnet/runtime-deps:8.0.31-noble` by index digest |
| The toolchain | `mcr.microsoft.com/dotnet/sdk:8.0.425-noble` by index digest |
| The build dependency | `BepInEx.AssemblyPublicizer.MSBuild` 0.4.2 by nupkg sha256, restored with `--locked-mode` against a committed `packages.lock.json` |

Everything tracked reads that record through `takaro-maint targets resolve`:

```bash
maintenance/bin/takaro-maint targets resolve --game rust --format env --prefix RUST
```

`scripts/lib-target.sh` is the shell side of that: every script here sources it, so no script,
compose file or workflow holds a game build, a Carbon release, an image digest or an artifact name.

### The caches

Each is keyed by the target's **fingerprint** (`<fp16>`), so a re-pinned target never compiles
against the previous target's bytes, and a directory left over from another fingerprint is refused
rather than reused (exit 7; `--force` replaces it).

| Directory | Holds |
|---|---|
| `_data/rust-binaries/<references key>` | the `RustDedicated_Data/Managed/*.dll` reference assemblies, fetched from the pinned depot manifests by `takaro-maint steam references` — a filelist, never the whole 5.9 GB depot set. Keyed on the depot manifests and the file selection rather than the fingerprint, so a Carbon-only target change keeps them |
| `_data/carbon-refs/<fp16>` | `carbon/managed/*.dll` out of the verified Carbon archive |
| `_data/nuget` | the restored publicizer package, hash-checked after the restore |
| `_data/compile/<fp16>` | the generated compile project |
| `_data/dist/<fp16>` | the staged artifact |

CI caches those assemblies as `rust-refs-<references key>`, and the rest as `rust-build-<fp16>`.

### When Steam has moved past the pinned build

Steam serves only the current `public` manifest to anonymous accounts, so a Rust update makes the
pinned manifest answer 401 until a new target lands. `scripts/ci-fetch-references.sh` decides what
that means for a pull request:

| Reference cache | Pull request | Result |
|---|---|---|
| Hit | Any | Every check runs against the cached assemblies, exactly as before. Steam is never asked. |
| Miss, pin no longer served | Changes no Rust file (`games/rust/**`, `catalog/rust/**`, `maintenance/src/takaro_maint/games/rust/**`, `.github/workflows/rust.yml`) | A warning names the stale target and the newer public build. The steps that need the assemblies (compile, config, map, protocol, state) are skipped, the name catalogue still runs, and the job passes. |
| Miss, pin no longer served | Changes any of those Rust files | Fails, so a real Rust change is never merged untested. |
| Miss, any other download failure | Any | Fails. Only the 401 / no-manifest-request-code answer is tolerated. |

A push to `main`, a release and a manual run never reach this logic and fail as they always did, so
`main` keeps catching a stale pin. The push-to-`main` run is also what saves `rust-refs-*` where pull
requests can restore it.

While the public build is newer than the pin, a pull request that changes no Rust file also skips
the release `build` and `verify` legs. `verify` needs the 6 GB depot set, which is either in a cache
that is evicted under pressure or no longer downloadable, so the result would depend on cache luck.

### The scripts

```bash
./scripts/setup-environment.sh [--target ID] [--force]   # pinned game + Carbon reference assemblies
./scripts/compile-check.sh     [--target ID]             # compile the plugin in the pinned SDK image
./scripts/build-release.sh <version> <out-dir> [--target ID]
```

`compile-check.sh` is **the authoritative build for the fingerprint**. The released artifact is
source — Carbon compiles it when it loads it — so nothing else proves it compiles at all. It
generates one `<Reference>` per pinned assembly (the game's are publicized, because most of Rust's
plugin API is `internal`) and runs `dotnet build -c Release` inside the pinned SDK container.

`build-release.sh` runs both of the above, then stamps the version into the `[Info(...)]` attribute,
prepends a two-line identity header (target, fingerprint, source revision, Carbon digest, Rust build
and depot manifests, `Assembly-CSharp.dll` sha256 — no timestamps, so two builds of one commit are
byte-identical) and writes `takaro-rust-plugin-carbon-25454815-<version>.cs` plus a `.meta.json`
(which target these bytes belong to, for `artifact validate`) and a `.provenance.json` (the
Carbon pin, the depot manifests, the `Assembly-CSharp.dll` sha256 and the toolchain digest this
build used). They are two documents because `takaro-maint build --out DIR` writes its own
generic sidecar under the `.meta.json` name when it copies the artifact into a release
directory; the adapter carries the `.provenance.json` there alongside it.

**`[Info]` only takes three integers.** Oxide's `VersionNumber`, which Carbon uses to read the
attribute, parses the version as `int.int.int`, and it throws inside the attribute's constructor on
anything else — which Carbon reports as `Invalid plugin format in 'TakaroConnector.cs'. Namespace
must be Carbon|Oxide.Plugins …`, a message about something that is not wrong. So a dev or PR version
(`0.0.5-dev.abc1234`) is reduced to its numeric head (`0.0.5`) for the attribute, and the exact build
is carried by the artifact's file name, its identity header and its `.provenance.json` — none of which any
framework parses. `verify`'s `carbon-compile` check reduces the recorded connector version the same
way before comparing it with the version the server logged.

### Install, deploy, verify

```bash
maintenance/bin/takaro-maint install --game rust --dest <dir>     # the two depots + Carbon
maintenance/bin/takaro-maint build   --game rust --version V --out dist
maintenance/bin/takaro-maint deploy  --game rust --dest <dir> --from dist/build-manifest.json
maintenance/bin/takaro-maint verify  --game rust --artifacts dist --out reports
```

`install` is the adapter's own, because this game's installation has two halves. The Steam depots go
through the shared exact-install path; Carbon is fetched into the **staging** directory and verified
there, so a missing asset (exit 4) or altered bytes (exit 5) leave an existing install
byte-identical and leave no staging directory behind. Afterwards the ledger records the Carbon
archive and four witnesses (`carbon/managed/Carbon.dll`, `carbon/managed/Carbon.Common.dll`,
`libdoorstop.so`, `carbon/tools/environment.sh`), so `ledger check` guards the framework half too,
and `already-installed` is only answered once those rows still hash as recorded.

`server/`, `carbon/plugins/`, `carbon/configs/`, `carbon/data/`, `carbon/logs/`, `carbon/config.json`,
`takaro/` and `.takaro/` are preserved across a reinstall; the previous install is kept beside the
new one and `install --rollback` puts it back.

`deploy` copies the versioned artifact to `carbon/plugins/TakaroConnector.cs`, because Carbon and
Oxide both load a plugin by its class-named file. The versioned file in `takaro/` stays as the
ledger's record of what was deployed.

### Pinned hook assemblies

With hook updates off, Carbon loads its hook assemblies from `carbon/managed/hooks/` as the
archive left them. A target can pin replacements as `http-file` inputs whose `installPath` is
under that directory (source `carbon-hooks`, Carbon's hook CDN, one folder per Carbon protocol);
`install` puts them over the archive's in the staged tree and records them in the ledger, so
`ledger check` guards them too.

Targets from `carbon-27387971` on pin both from the CDN: the Carbon 2.0.270 archive shipped
`Carbon.Hooks.Community.dll` and `Carbon.Hooks.Oxide.dll` that Carbon's own loader refused
(`Error while loading hooks from …`), and the 2.0.271 archive's Community hooks still differ from
the CDN's. With refused hooks the server still boots, the plugin compiles and identifies, and not
one game hook fires: no player-connected, chat or death event, and no unload on shutdown. `verify`'s `carbon-compile`
check fails on that log line. Record a pinned hook's sha256 with `catalog record-hash` (the CDN
publishes no checksum).

The CDN folder is keyed by Carbon protocol, not by Rust build, and Carbon replaces the files in it
when Rust updates: for Rust 27466794 both hooks in `2026.12.03.1/` changed bytes (same sizes)
while Carbon's archive stayed at 2.0.271. So a new Rust target re-records both hashes rather than
copying the previous target's, and `catalog validate --online` failing `online-hash` on the
current target's hooks is the first sign that a newer Rust build is out.

### Carbon's self-updater

Carbon replaces its own `carbon/managed/*.dll` on boot as soon as a newer production build exists,
which would silently unpin the framework half of the target. The install seeds `carbon/config.json`
with self-updating disabled — only when Carbon has not written that file yet, never over an
operator's own — and a good boot answers `Skipped self-updating process as it's disabled in the
config.`

The seed has to be in **Carbon's own shape**: `SelfUpdating` is an object
(`{"Enabled": false, "HookUpdates": false, "RedirectUri": null}`), not a flag. This is worth knowing
because of how it fails: Carbon's preloader reads this file before it logs anything, so a document it
cannot deserialise takes the entire framework down without a word — the server then boots perfectly,
answers RCON, and is simply unmodded.

The hard guard is the ledger: `verify`'s `startup` check re-hashes the declared
game files and the four Carbon witnesses after the boot and fails if anything moved
(`startup.detail.inputsIntact`).

## The runtime container

There is **no Dockerfile**. No public Rust-server image carries an immutable tag and every one of
them runs a Steam update on start, so the runtime container is the digest-pinned base image from the
record plus two mounts: the installed tree at `/rust` and the tracked launcher `start.sh` at
`/takaro/start.sh`, which is also the container's command. The launcher sources
`/rust/carbon/tools/environment.sh` (Carbon's Doorstop loader), makes `$HOME`, builds the argv from
the `RUST_SERVER_*` / `RUST_RCON_PORT` / `RCON_PASSWORD` environment and `exec`s `RustDedicated`. It
never installs, updates or downloads anything; if `/rust` is empty it says so and exits.

`dev-servers/compose/rust.yml` uses the same image (`${RUST_IMAGE}`, resolved into
`dev-servers/_data/.targets/rust.env` by `install.sh`) and the same two mounts.

**Memory.** The `verify` runner boots every game with 3 GB; the adapter's `container_options` raises
Rust's to 8 GB. A verification world (size 1000, ten slots) sat *at* the 3 GB ceiling through world
generation (2.97-2.999 GiB sampled), living off page-cache reclaim, and on a busy host docker
OOM-killed it (exit 137) during `Processing World`, before the server came up. A server anybody
plays on wants considerably more, which is why the rig's compose file sets no limit at all.

## Dev environment

### Prerequisites

- Docker
- Node.js v22+ (for the RCON reload script)
- A Takaro account with a registration token ([get one from your Takaro dashboard](https://docs.takaro.io/advanced/adding-support-for-a-new-game))

### Quick start

The Rust test server runs in the shared dev rig under `dev-servers/`.

```bash
# Configure (from repo root), one time
cp dev-servers/.env.example dev-servers/.env
# Edit dev-servers/.env: set TAKARO_WS_URL, TAKARO_REGISTRATION_TOKEN and RCON_PASSWORD

# Install the pinned target (first install downloads ~5.9 GB) and start it
just dev-install rust
just dev-start rust

# Wait for the server to finish booting (first boot generates the world; several minutes)
# Check with: just dev-logs rust | grep "Server startup complete"

# Build, compile-check and deploy the plugin
just dev-deploy rust

# Hot-reload without a restart
cd games/rust && ./scripts/reload.sh        # honours RCON_PORT / RCON_PASSWORD
```

`install.sh rust` installs into `dev-servers/_data/rust/rust_dedicated`, which the container mounts
at `/rust`. A rig that predates the catalog target has the old three-mount layout
(`_data/rust/{plugins,server,carbon-logs}`); it is not migrated automatically. To keep an existing
world:

```bash
dev-servers/scripts/install.sh rust --force
mv dev-servers/_data/rust/server/takaro dev-servers/_data/rust/rust_dedicated/server/takaro
```

Starting a target-driven game whose data directory does not hold that exact target is refused before
anything boots (`ds_preflight_target`), with the install command to run.

### Config model

The plugin owns `<framework config dir>/TakaroConnector.json` (`Interface.Oxide.ConfigDirectory`:
`carbon/configs/` on Carbon, `oxide/config/` on Oxide) and does its own reads and writes instead of
the framework's `Config` object, because it needs the file's text to watch it:

- **First load** (file absent, empty, or a JSON object with none of the five keys, e.g. `{}`; a file
  that exists but cannot be read is never recreated): the plugin writes it with an empty
  `RegistrationToken` and a new UUID `IdentityToken`. A file whose `IdentityToken` is empty or
  absent gets a UUID written into it (other keys untouched); an identity removed while running is
  put back, not replaced.
- **Precedence**: a non-empty environment variable wins over the file field, per field, and is never
  written to the file. An empty one counts as unset.
- **While running**: a 0.1 s main-thread tick re-reads the file every 5 s and compares the whole text.
  A change to the URL, the registration token or the identity drops the socket and connects at once
  (backoff reset, auth-close `_shouldReconnect = false` cleared). `Debug` applies without a
  reconnect, and so does `ServerChatName`. A missing, empty or unparseable file keeps the current
  settings; an absent token key keeps the token in use, an absent `WebSocketUrl` / `Debug` /
  `ServerChatName` falls back to the default.
- **Server chat name**: `sendMessage` takes the sender from `opts.senderNameOverride`, else
  `ServerChatName` (`TAKARO_SERVER_CHAT_NAME` wins over the file), else none; blank counts as unset.
  `ResolveServerChatName` and `ServerChatCommand` in the config region do both, for broadcast and
  whisper alike; `tests/config` covers them. With a name it sends the client command
  `chat.add2 2 0 <text> <name> #eee 1`, which the client draws as `Name: text` on the Server channel
  (the name escaped like Rust's own `EscapeRichText`); without one it sends `chat.add 2 0 <text>`
  exactly as before. On the Global channel the client colours the name like a player's, so the
  plugin does not use it. Neither command runs `OnPlayerChat`, so a sent message never comes back
  as a `chat-message` event.
- **Threads**: connections are only started on the main thread. Each connection carries a generation;
  a stale socket task, auth close or reconnect request (reconnects are queued for the tick, not started
  from the socket task) changes nothing. Identify and responses go out on the socket the request came
  in on, and a queued action from a replaced connection is dropped before it runs. `Unload` bumps the generation and destroys the tick.
- **Banner**: an empty token, an identify rejection and an auth close print a `***` banner with the
  exact config path (or the environment variable that overrides it) through `PrintWarning`, which is
  the server console.

The pure part lives between `takaro:config-begin` / `takaro:config-end`; `tests/config/run.sh`
compiles that region on its own against the pinned `Newtonsoft.Json.dll` and runs the fresh, upgrade,
env-precedence, half-saved-file and identity cases (CI runs it in the `test` job).

### World map (getMapInfo / getMapTile)

The map is the game's own render (`MapImageRenderer.Render`, the code behind `world.rendermap`),
drawn once per world on the main thread a moment after `OnServerInitialized` (3.6 s to 12 s for a
1000 m world in our runs, not measured on big worlds; the console logs the real time) and kept as
`carbon/data/TakaroConnector_map_<size>_<seed>_<hash>.png`. The hash covers
`World.MapFileName` and `World.Checksum`, so a new seed, size, game protocol or custom map gets a new
render and older renders are deleted; later starts and reloads only decode the PNG. Tiles use the
7 Days to Die web-map layout the Takaro player map draws: 128 px tiles, signed indices centred on the
world origin, x east, y north, one metre per pixel at `maxZoom` 4, served out to 512 m of ocean past
the world edge. Errors start with `invalid_args`, `map_not_ready` or `tile_out_of_range`.
Once the raster exists, `getMapTile` never touches the game thread: tiles are cut from the
immutable raster and PNG-encoded in managed code (`EncodePngRgb`) on at most two worker threads,
and cached (1024 tiles) under a lock. Only a request that arrives before the raster is built goes to
the main thread, where it builds the raster first. A dashboard opening the map sends dozens of tile
requests at once; queued on the game thread they stalled frames and every other action behind them.
The pure
part lives between `takaro:map-begin` / `takaro:map-end`; `tests/map/run.sh` runs it the same way
as the config harness.

On protocol v1 the same raster is declared as the `map` capability: one Dimension `world`, x to the
right and z up, bounds = the world square plus the 512 m ocean pad, a `tiled` source of 128 px tiles
from zoom 0 (the whole square) to the first zoom with at most one metre per pixel. `getMapTile`
takes `{dimension, zoom, x, y}` and answers `{mimeType: "image/png", data}`; a map that is not
rendered yet answers `not_found`. `getPlayerLocation` names the same Dimension
(`dimension: "world"`), so Takaro files player positions under the id the map and the locations use.
A player who is not on the server and has no cached position answers `null` on v1, so Takaro keeps
the last real position; v0 keeps answering `0, 0, 0`.
The capability goes out in a `capabilities` replacement as soon as
the raster is ready, so a boot or reload declares it a few seconds after identify.

### Protocol (v0 and v1)

Identify offers `protocolVersions: [0, 1]` with a Capability Manifest (the 16 actions, the six
`events.*` and, once the map is ready, `map`) and speaks whatever `identifyResponse` picks, per
connection; a Takaro that names no version is v0. On v1, failures are
`{ "type": "response", "error": { "code", "message" } }` (`not_found` for an unknown player or item,
`invalid_args` for bad arguments, `game_error` for anything the game threw, `unsupported` for an
unknown action and for `getMapInfo`), void actions answer `payload: null`, and every `gameEvent` carries
the process's `streamId` and a `seq` from 1. Events wait in a buffer of 2000 (oldest dropped) until an
`eventAck` covers them and are resent in order after every v1 identify; on v0 they are sent once
without `streamId`/`seq`, as before, and what was raised while disconnected goes out after identify.
Every frame leaves through one queue in order, so events never overtake each other. The pure part
lives between `takaro:protocol-begin` / `takaro:protocol-end`; `tests/protocol/run.sh` runs it.

Nothing is collected without a registration token: no event, no last known position. When the token,
the identity or the URL changes, the buffer and the positions are dropped and a new `streamId`
starts, because the plugin cannot tell whether the new values belong to the same Takaro account. A
dropped connection changes none of the three and keeps everything. `tests/state/run.sh` covers it.

### Bans

- **Where a ban lives.** Rust's own list (`ServerUsers`) holds one entry per player, whatever the
  group, so banning someone there deletes their Owner, Moderator or SkipQueue entry. A permanent ban
  goes there only when the player has no such entry. Permanent bans of those players and all timed
  bans go in `<data dir>/TakaroConnector_bans.json` and are refused at `CanUserLogin`, so they only
  hold while the plugin is loaded. Ban and unban remove a `ServerUsers` entry only when its group is
  `Banned`. Takaro sends its permanent bans with the year 3021, so they are stored as timed bans.
- **`expiresAt`.** Absent or null is permanent. Anything that is not an ISO 8601 date is
  `invalid_args`. A moment that has passed is a success that bans and kicks nobody and leaves an
  existing ban alone.
- **The file.** A ban or unban that cannot be saved is undone and answered with `game_error`. A file
  that cannot be parsed, wholly or for some bans, is copied to
  `TakaroConnector_bans.unreadable-<hash>.json` before anything is written. As long as that copy
  exists `listBans` answers `game_error`, because Takaro deletes its own record of a ban the list
  leaves out: move its bans back into the file with the plugin unloaded, or give them up, and delete
  the copy. While the file cannot be read, or the copy cannot be made, `banPlayer` and
  `unbanPlayer` answer `game_error` too.

`tests/state/run.sh` runs all of this against real files and a stand-in for `ServerUsers`.

### Game profile

Identify also sends `game: "rust"`, `connector: { name: "takaro-rust", version }` and the server's
hostname as `name` (Takaro follows it until an operator renames the server). `version` is the
plugin's own `[Info]` version (Oxide's `Version`), which release-please keeps equal to `version.txt`;
it is left out if it is ever not strict semver, because Takaro refuses the whole identify over it.
The manifest declares `game.profile` with `name: "Rust"`, `version` = `Rust.Protocol.printable`
(the build the server's `version` command prints, for example `2634.289.1`) and the icon's
`revision` and `size`. `getGameIcon` is answered off the game thread with the whole PNG as base64.

The icon is `assets/icon-256.png` (Steam library art of app 252490, 256 x 256). The plugin ships as
one `.cs`, so `scripts/embed-icon.sh` writes the PNG into it as the base64 constant between
`takaro:icon-begin` / `takaro:icon-end`; the plugin computes the revision (first 12 hex of the
sha256) and size from those bytes when it loads. Changing the icon is: replace the PNG, run
`scripts/embed-icon.sh`. `tests/protocol/run.sh` fails when the constant and the PNG differ, when
the PNG is not 256 x 256 or over 128 KiB, and when the `[Info]` version is not `version.txt`.

### Environment variables

| Variable | Description | Default |
|----------|-------------|---------|
| `TAKARO_WS_URL` | Takaro WebSocket endpoint | `wss://connect.takaro.io/` |
| `TAKARO_REGISTRATION_TOKEN` | Server registration token | (required) |
| `TAKARO_IDENTITY_TOKEN` | Unique server identity | `takaro-dev-rust` |
| `TAKARO_DEBUG` | Enable debug logging | `false` |
| `TAKARO_SERVER_CHAT_NAME` | Sender shown on messages from Takaro when Takaro sends none | (none) |
| `RCON_PASSWORD` | RCON password (dev only) | (required, set in `dev-servers/.env`) |

### Edit loop

```bash
vim mod/TakaroConnector.cs
just dev-deploy rust      # compile-check against the pinned assemblies, then deploy
./scripts/reload.sh       # requires Node.js v22+
just dev-logs rust
```

## Verification coverage

`takaro-maint verify --game rust` boots the pinned target in the pinned container against a local
protocol harness — **no Rust client is involved**. What it proves:

compile/load (`carbon-compile`: Carbon compiled the deployed source, loaded the version the build
manifest names, wrote no compile error and did not self-update), `startup` (including input
integrity across the boot), `identify`, `heartbeat` (`testReachability`), `players` on an empty
server, `items` and `entities` (both catalogues, human display names spot-checked), `console-command`,
`action` (a broadcast), `reconnect` and `stop`. With `--negative` it also runs
`negative-broken-compile`: the same data directory boots again with `#error` prepended to the
deployed plugin, and the row passes only when Carbon logs the failed compile, never logs the plugin as
loaded, and no identify frame arrives. The real plugin is put back byte-for-byte afterwards. Rust has
no sibling target whose artifact a server would refuse, so a compile failure is this game's
"wrong artifact".

`stop` replaces the base `shutdown` check, which gates on the container's exit code. **Rust's exit
code is not a shutdown signal**: the Unity player segfaults inside its own teardown on some runs
(139) *after* it has saved the world, unloaded the plugins and printed `Quitting`, and exits 0 on
others with the same lines in the same order. So `stop` asserts the sequence the server really
writes — saved, connector unloaded, quit — and that the process is gone afterwards, and records the
exit code without judging it.

Rust's console echoes neither a command it was handed nor a chat broadcast, and the connector logs a
console command by verb and argument count only (`console: say (1 args)`), never its text, because an
operator can type a password or a player's details into one. So the base `console` check, which greps
the server log for the command text, is replaced by `console-command`: the request succeeded, the
connector logged `console: say (1 args)`, and the server's own output of that `say` (the marker) came
back to Takaro as a `log` game event. Only a command the server really ran prints it. `action` is
observable because the connector logs the broadcast (`broadcast: <message>`). What they prove is
that the instruction reached the server and the connector carried it out, not that a player saw it.

What it does **not** prove, and what therefore stays ⚠️ in the README: every player hook
(connect/disconnect/chat/death/kill), `giveItem`, `teleportPlayer`, `kickPlayer`, `banPlayer`,
`unbanPlayer`, `listBans`, `getPlayer*`, `listLocations`, Oxide (the file is Oxide-API compatible
but only Carbon is booted), and hosted Takaro over TLS. Those need a client session.

`connector-load`, `catalog-items` and `catalog-entities` are Minecraft-specific check ids — they
look for lines and spot values only that connector writes — and, with the base `shutdown` that
`stop` replaces and the base `console` that `console-command` replaces, are never selected for Rust. A bare `verify --game rust` runs exactly the set
the target record's `verification.separate` names (plus `build`); an explicit `--checks` is left
as written, including one that names a check this game cannot pass.

## Discovery and readiness

`takaro-maint scan --game rust` watches two upstreams:

- **Steam** (`sources.steam`): the `public` branch of app 258550 is observed; `release` and
  `staging` are declared but disabled (they are what operators watch on purpose, and enabling them
  would file issues nobody is acting on); `aux02`, `debug`, `last-month` and anything matching
  `^aux[0-9]+$` are known branches, which produce nothing; any other branch Steam grows becomes a
  branch-review candidate.
- **Carbon** (`sources.carbon-api`): the GitHub release listing. The channel is declared
  `mutable: true`, so the asset's published digest is folded into the revision and re-uploading the
  same tag is a new revision (`2.0.259.<digest8>`) rather than a silent replacement. History is
  reported `heads-only`, because uploads replaced between two scans were never seen.

A moved Rust head files **one** support issue whose Readiness table reads `| carbon | missing |` and
whose state is `blocked-upstream`. That is deliberate, not a gap: GitHub's release metadata does not
say which Rust build a Carbon build targets (the `.info` sidecar carries a Carbon protocol date, not
a Steam build id), so nothing can claim the two are compatible until a target that pins both lands.
The source names sort `carbon-api` < `carbon-download` < `steam`, so the framework is observed
before the game head is reconciled. Targets that record `assetId` take their Carbon bytes from
`carbon-api`; `carbon-download` (the tag URL) remains only for retired targets.

## Build and release

- `.github/workflows/rust.yml`:
  - **test** — resolves the target, restores the fingerprint-keyed cache, runs
    `setup-environment.sh` and `compile-check.sh` on the hosted runner.
  - **params** — resolves the version, tag and publish channel.
  - **release** — delegates to `.github/workflows/connector-release.yml`, which builds every
    candidate/maintained target, checks the artifacts carry the target's identity, builds again and
    requires identical bytes, and publishes the set with a compat record and `SHA256SUMS`.
- The release ships `takaro-rust-plugin-carbon-25454815-<version>.cs`, a byte-identical
  `TakaroConnector.cs` alias (so an existing install path keeps working), `SHA256SUMS` and
  `takaro-rust-<version>.compat.json`. The compat record names the Steam pseudo-URL and the Carbon
  asset URL for each target and records the verification report the runtime leg produced
  (`required: "startup"`; see **Runtime CI** below).

### Runtime CI

The release workflow's `verify` leg runs, on a hosted runner, exactly the command a maintainer runs
locally, with `--negative`:

```bash
maintenance/bin/takaro-maint build  --game rust --version 0.0.0-local --out dist --toolchain container
maintenance/bin/takaro-maint verify --game rust --artifacts dist --out reports \
  --negative --startup-timeout 1200 --cleanup-orphans
```

- **Required check:** `Rust Connector / release / verify (carbon-27502668, …)`, one leg per
  candidate or maintained target. `publish` needs every leg to pass, so nothing is released (stable,
  rolling `rust-dev` or a PR build) that did not boot.
- **Trigger policy:** every push to `main`, every release or recovery run, and every pull request that
  changes Rust's build inputs (`scripts/pr-build-scope.sh`: `games/rust/**`, `catalog/rust/**`, the
  Rust adapter, shared maintenance code and scripts, `rust.yml` and `connector-release.yml`).
- **What fails it:** any selected check. Proven both ways on a hosted run: a plugin that compiles
  but sends a wrong identify frame fails `identify`, and the `negative-broken-compile` row fails if
  a plugin Carbon cannot compile is ever reported as loaded or connects.
- **Runner:** `ubuntu-latest` (x86_64 Linux, 4 vCPU, 16 GB RAM). The server container is limited to
  8 GB. The depot set is 6.1 GB, held twice during a run (the cache and the throwaway install), so
  about 13 GB of disk; the hosted image has far more free. Measured on a hosted run: the cold depot
  download, both boots and every check took under 4 minutes.
  The leg's timeout is 40 minutes.
- **Caching:** the leg restores and saves `~/.cache/takaro-maint/steam` under
  `rust-depots-<fp16>`, so the depots are downloaded once per target fingerprint. Saving happens even
  when a check failed; every depot is re-verified against its pinned manifest when it is used. The
  build leg does not install the server at all (`runtime_depot_cache: true`).
- **Isolation:** throwaway data directory, no published ports, a per-run registration token, a
  local fake Takaro, `tm.run`/`tm.ttl` container labels and removal on success, failure, cancel or
  signal (see `maintenance/docs/verify.md`). Nothing outside the runner is touched.
- **Licenses and credentials:** none. App 258550 is downloaded anonymously from Steam and Carbon is a
  public GitHub release asset; no Steam account, Takaro account or secret is involved.
- **Report:** `reports/carbon-<build>/report.json` (uploaded as `verify-rust-<target>`) ties every
  row to the source revision, the target fingerprint and its pinned inputs, the artifact sha256 and
  the runtime identity the server printed (Rust protocol and Carbon version), with the server, the
  negative boot, the fake Takaro and docker logs beside it.
- **Still manual** (needs a real game client): every player hook, `giveItem`, `teleportPlayer`,
  `kickPlayer`, `banPlayer`, `unbanPlayer`, `listBans`, `getPlayer*`, `listLocations`, Oxide, and a
  hosted Takaro over TLS.
- Versioning is release-please driven; the `// x-release-please-version` marker on the `[Info(...)]`
  line in `mod/TakaroConnector.cs` and `version.txt` are the version sources.

## Testing status

The rows the README marks ✅ are proven by `takaro-maint verify` with no client, on every CI run of
the current target (build 27502668 with Carbon 2.0.274; see **Runtime CI**). Everything a client is
needed for is still ⚠️ and unproven; see **Verification coverage** above.
