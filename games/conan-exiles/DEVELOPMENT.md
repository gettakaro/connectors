# Conan Exiles connector — development

Developer, architecture and build notes for the Conan Exiles connector. Operator install steps live
in [README.md](README.md).

## Architecture

The shipped connector is native (`native/`): `libtakaro-conan-native.so` (`LD_PRELOAD`, Linux) and
`winmm.dll` (proxy DLL, Windows) run inside the server process and hold the Takaro WebSocket
themselves. No sidecar, no RCON, no mod. See [Native connector](#native-connector-native).

Layout:

```
games/conan-exiles/
    native/                     # the native connector (core/, platform/linux, platform/windows, tests/, tools/)
    mod/TakaroConanBridge/      # spec + DevKit handoff for the Takaro-owned .pak (no binary shipped)
    scripts/lib-target.sh       # resolves the catalog target every script builds against
    scripts/build-release.sh    # packages the native zip per target
    scripts/templates/          # the README.txt of the native zips
    INSTALL.md                  # per-platform install, upgrade, rollback (ships in the zips)
    MAP.md                      # where the map background image comes from (linked from README.md)
    version.txt
    CHANGELOG.md

catalog/conan-exiles/
    game.json                     # the Steam watch: app 443030, depot 443032, branch public
    targets/linux-27518758.json   # Linux: the current pinned server build, images, deps, file hashes
    targets/windows-27518758.json # Windows: the same Steam build, depot 443031, zig toolchain
    targets/*-27317456.json       # the previous builds, still pinned and still built
    targets/*-27294868.json
    targets/*-27042000.json
    targets/*-26672347.json
    targets/*-26552396.json
    targets/*-25792439.json
    targets/*-25738716.json
    targets/*-25639945.json
```

## The pinned server build

The connector is built and verified against exact server builds. The default is declared in
`catalog/conan-exiles/targets/linux-27518758.json`: Steam app `443030`, branch `public`, build
`27518758`, depot `443032` manifest `860629289664433369` plus the Steamworks redistributable depot
`1006` manifest `4559160656493359681`, with six declared file hashes. The previous builds
`27317456`, `27294868`, `27042000`, `26672347`, `26552396`, `25792439`, `25738716` and `25639945` keep their targets: the library pins all nine, so each target's zip carries the same code. Nothing here runs the Steam
updater any more — the depot manifests are the bytes:

```bash
maintenance/bin/takaro-maint install --game conan-exiles --dest /path/to/server
maintenance/bin/takaro-maint ledger check --game conan-exiles --dest /path/to/server
```

To move the pin to a newer head, read what Steam publishes and record it:

```bash
maintenance/bin/takaro-maint steam branches --game conan-exiles
maintenance/bin/takaro-maint steam pin --game conan-exiles --metadata \
  --record-files ConanSandboxServer.sh \
  --record-files ConanSandbox/Binaries/Linux/ConanSandboxServer-Linux-Shipping \
  --record-files ConanSandbox/Binaries/Linux/libDreamworld.so \
  --record-files ConanSandbox/Content/Paks/global.utoc \
  --record-files ConanSandbox/Content/Paks/pakchunk0-LinuxServer.utoc \
  --record-files linux64/steamclient.so \
  --write
```

`--write` refuses to record a manifest whose declared files it has not hashed, so a re-pin can
never leave a target half-describing its own bytes. The `conan-exiles-legacy` branch is the UE4
server: it is declared in the watch and disabled, so it is never observed and never files an issue.

## Conan server setup for development

The rig (`dev-servers/scripts/install.sh conan-exiles`) installs the pinned build from the catalog,
builds the native connector and unpacks it into `<server>/TakaroConanNative/TakaroConanNative/`. It
does not preload the library: to run the connector on the rig, add `LD_PRELOAD` by hand
and paste the token into the `takaro.json` the connector creates, exactly as an operator does ([INSTALL.md](INSTALL.md)). By hand, the native Linux launcher
is started like this:

```bash
LD_PRELOAD=/path/to/TakaroConanNative/libtakaro-conan-native.so \
./ConanSandboxServer.sh -log -server -nosteamclient \
  -MULTIHOME=127.0.0.1 \
  -Port=7777 \
  -QueryPort=27015
```

The connector does not use RCON; leave it off.

## Building

```bash
games/conan-exiles/native/build.sh --tests          # Linux library + its tests, in the buster toolchain
games/conan-exiles/native/platform/windows/build.sh  # winmm.dll, with the pinned zig (ZIG=...)
```

A release is built per catalog target, through the shared maintenance command:

```bash
maintenance/bin/takaro-maint build --game conan-exiles [--target linux-27518758] \
  --version 1.0.2 --out dist
```

That runs `scripts/build-release.sh <version> <out-dir> [--target <id>]`, which resolves the target
and builds inside pinned images only, so the host needs no compiler. The result is
`takaro-conan-exiles-native-<platform>-<build>-<version>.zip` holding one `TakaroConanNative/`
folder (the binary, `INSTALL.md`, `README.txt`, `THIRD-PARTY.md`, licenses,
`takaro-target.json`, `SHA256SUMS`, and on Linux `ca-certificates.crt`), plus a `.meta.json` beside
it that `takaro-maint artifact validate` reads. Packaging is deterministic: entry modes and
timestamps are normalised and the archive is written by CPython's `zipfile`.

`.github/workflows/conan-exiles.yml` runs the `native` and `native-windows` jobs and then hands the
release to `connector-release.yml` in catalog mode, which builds each target, validates artifact
identity, boots every Linux target with the library inside it ([Portable
verification](#portable-verification)), and publishes the target-qualified zips, `SHA256SUMS` and a
compat record.

## Native connector (`native/`)

`libtakaro-conan-native.so` runs inside the Linux server process (`LD_PRELOAD`) and `winmm.dll`
inside the Windows one; both hold the Takaro WebSocket themselves: no sidecar and no RCON. Every
action and event is native; `core/conan/capabilities.json` is the honest per-action state
(`live-supported`, `schema-fallback`, `unsupported`, `not-requested`; the drift test refuses a
`pending` row).

```
native/
  core/            portable, no OS headers
    takaro/        Takaro protocol: ITransport + frame queues + heartbeat, bridge, durable outbox, config
    conan/         the Conan adapter, sendMessage, the coverage registry (+ capabilities.json)
    ue/            UE reflection (names, object walk, property offsets, controllers)
    pins/          startup signature scan + pinned builds (+ pins.json)
  platform/linux/  LD_PRELOAD entry, ProcessEvent detour, /proc/self/maps + build-id, libwebsockets transport,
                   buster Dockerfile.build and build.sh
  platform/windows/ winmm.dll proxy, MinHook ProcessEvent detour, WinHTTP transport (abortive close of a
                   dead link: abortive_close.*), PE scan; build.sh (zig 0.13.0, reproducible), Dockerfile.builder
  tests/           unit tests, pins oracle, drift test, fake Takaro wire tests, real-library test
  tools/           sigderive.py (signatures for ELF and PE)
```

- **Config** (`core/takaro/config.*`, `core/takaro/config_watch.*`). One file:
  `ConanSandbox/Saved/Config/Takaro/takaro.json` (`TAKARO_CONAN_CONFIG` moves it). It is not in
  the zip and an upgrade never touches it. Per field: environment (`TAKARO_IDENTITY_TOKEN`,
  `TAKARO_REGISTRATION_TOKEN`, `TAKARO_WS_URL`, `TAKARO_SERVER_NAME`, `TAKARO_SERVER_CHAT_NAME`, `TAKARO_CA_FILE`,
  `TAKARO_STATE_DIR`, `TAKARO_PROTOCOL`; never written to disk), then the file, then the default.
  - A missing file is created at load from `kConfigTemplate` (unless the environment carries both
    tokens). When neither env nor file sets an identity, a new UUID v4 (and, with no name set,
    `Conan Exiles (<first 8>)`) is written into the file; a save that empties it gets the running
    one back. That is the only write: `SetJsonString` keeps the rest of the text, `ReplaceUserFile`
    keeps mode and owner (Windows: `ReplaceFileW`). If it cannot be written, the connector holds.
  - Live reload: the bridge thread re-reads the file every 5 s, applies a changed text when a read
    1 s later matches, and ignores an unparseable one. A change of URL, token, identity or name
    calls `ITransport::Retarget`, which drops the socket (Linux: on the lws service thread, after the
    old socket's own CLOSED callback; Windows: under the transport lock, with a generation check for
    a dial in flight) and redials at once. A changed `serverChatName` applies to the next
    `sendMessage` without a reconnect (`ConfigWatcher::ServerChatName`). `caFile`, `stateDir` and
    the env-only tunables are read at startup only.
  - Chat sender (`ResolveSender`, `core/conan/text.h`): `opts.senderNameOverride` (Takaro fills it
    from the server's chat name setting), then `serverChatName`, then `Takaro`, each trimmed. It is
    the ChatRpcData userName of every global and directed line, so the text itself is never
    prefixed. Player chat events come from `ServerSendChatMessage` (client to server), never from
    the `ClientReceiveChatMessage` the connector calls, so its own lines cannot come back as
    `chat-message`.
  - No token (also a token emptied while running), an unreadable or invalid file, a `ws://` URL or
    an identity that could not be written:
    the library still loads (hooks and all) but never dials, and prints a `****` banner to the
    server's stdout naming the file; it repeats after 60 s and then every 15 minutes. Identify
    refusals print a banner too (name conflict / 409 separately); Takaro's error is reduced to
    name, message and HTTP status (`DescribeTakaroError`). Only `TAKARO_CONAN_NATIVE_DISABLE=1` is
    inert. Token values are never logged.
- **Pins.** Only the three raw globals come from fixed knowledge: `ProcessEvent`,
  `GUObjectArray.ObjObjects` and the `FNamePool` block table. At load the library scans the
  server's executable mappings for their signatures (`core/pins/pins.cpp`, derived with
  `tools/sigderive.py`, about 140 ms) and accepts the build only when every signature matches
  exactly once and the GNU build-id is pinned with the same addresses (27518758:
  `cc99b5fa…`; 27317456: `ffa6a084…`; 27294868: `d8cb3262…`; 27042000: `530e7b7c…`; 26672347: `1d6c0ac6…`; 26552396: `613b5964…`; 25792439: `ad0c0103…`; 25738716: `8d5382c1…`; 25639945: `3a05a6ef…`). On any other build it installs no hook, still connects and identifies, sends one
  critical notice (a `log` event) and refuses every action with a structured error.
  `TAKARO_CONAN_ALLOW_UNPINNED_BUILD=1` accepts a clean scan of an unpinned build, for re-pin work.
- **Everything else is reflection.** At first use the library walks the object array in
  16384-object slices on the game thread. It finds the chat `UFunction`, `GameStateBase` and the
  live GameState, then reads property offsets by name and type: `PlayerArray`, `Owner`,
  `UserIDFromURLOptions` and `PlayerNamePrivate`. Live cost on 25639945: 1.48M objects scanned in
  47 ms total, spread over about 90 ticks; a send costs about 0.02 ms of game-thread time.
- **ChatRpcData** (0x80 bytes): Timestamp is FILETIME, not FDateTime. userName is at 0x48,
  Channel (`Global`) at 0x58, Message at 0x68 and generated at 0x78, all FStrings.
- **Threads.** The libwebsockets service thread owns the socket; the bridge thread owns protocol
  state and the outbox; action workers run actions. The ProcessEvent detour only drains the
  game-thread queue when a job is pending, at most 4 jobs or 500 µs per drain.
- **Protocol version.** identify offers `protocolVersions: [0, 1]` with a Capability Manifest and
  speaks what `identifyResponse.protocolVersion` picks, per connection (missing = 0, so an older
  Takaro keeps protocol 0). `"protocol": 0` in takaro.json (or `TAKARO_PROTOCOL=0`) sends the old
  identify. The manifest (`Adapter::CapabilityManifest`) is built from the coverage registry: every
  action with native code that is `live-supported` or `not-requested` (`locations.list` enables
  Takaro's location markers), every live event, `game.profile` and `map` once the loaded map is
  known; a refused build declares only `game.profile` (without a version). The bridge compares it every 2 s and sends a `capabilities` replacement when
  it changes (the world loads after identify, so the map arrives that way). On protocol 1: errors are
  `{ code, message }` (`ActionResult.code`; unknown action `unsupported`, timeouts `game_error`),
  void answers are `payload: null`, an unknown player's location is `payload: null`, and
  `getPlayerLocation` carries `dimension`.
- **Game Profile** (`core/conan/game_profile.*`). Every identify (protocol 0 and 1) sends
  `game: "conan-exiles"` and `connector: { name: "takaro-conan-exiles", version }`, where version is
  `TAKARO_CONAN_NATIVE_VERSION` (`core/common.h`, kept equal to `version.txt` by release-please).
  The `game.profile` capability carries the name `Conan Exiles`, the pinned Steam build as
  `version` (omitted on a refused build) and the icon's `revision` and `size`. The icon is
  `assets/icon-256.png` (256 × 256 PNG, at most 128 KiB, from the official Steam library capsule),
  compiled in as `core/conan/game_icon_png.inc`; after replacing the PNG run
  `native/tools/gen_game_icon.py` (the drift test fails until the two match). The revision is the
  first 12 hex characters of the PNG's sha256, computed at startup, so a new icon always declares a
  new revision. `getGameIcon` (protocol 1 only) answers `{ revision, data }` with the whole PNG in
  base64; it needs no game, so a refused build still serves it.
- **Map** (`core/conan/map.*`). The dedicated server cook has no map art (the LinuxServer cook only
  references the client texture `T_FullscreenMap`), so each Dimension is `source: none` and the
  operator uploads the in-game map in Takaro. The bounds are the server's own calibration:
  `Base/AlwaysCook/RegionDataTable`, struct `MapCoordinatesAndSpans`, holds two world <-> texture
  reference points per map (rows `ExiledLands`, `IsleOfSiptah`); extended linearly to the full
  4000 x 4000 texture they give `exiled_lands` x -342832.9..474770, y -445357.3..368713.7 and
  `isle_of_siptah` x 1109298.9..2014173.4, y -400051.5..500990.5 (x right, y down). The loaded map
  comes from the live GameState's path (`ReadService::CurrentRegion`); only that map is declared,
  since one server runs one map. Live on staging 2026-10-12 (Exiled Lands, Linux): Takaro stored the
  declared bounds, an image upload without settings took them, and two spots ~300 m apart landed
  within ~4.5 in-game map pixels (~35 m) of the client's player icon. Siptah's texture size is
  inferred from its encoded size (same as `T_FullscreenMap`) and not yet checked on a Siptah server.
- **Delivery.** Every event goes through a durable outbox (`<Saved>/Takaro/state/event-outbox.json`,
  tmp + fsync + rename). On protocol 0 it leaves the outbox when the pong of a later WebSocket ping
  confirms it; on protocol 1 only when an `eventAck` covers its `(streamId, seq)` (pongs are
  ignored there: Takaro can read a frame and still fail to queue it). Each process sends its new
  events in a fresh random stream, seq 1, 2, ...; events replayed from disk keep the stream and seq
  they were first sent with (an outbox written before protocol 1 joins the current stream), so
  Takaro's high-water deduplication drops what it already handled. Every identify resends the
  unacknowledged tail in order. A Takaro outage or a server restart therefore replays it.
- **Reconnect** (`core/takaro/reconnect.{h,cpp}`, both transports). A connection that was identified
  and stayed up 10 s and then drops is redialled after 0.5 to 1.25 s (random). Every other ending
  (refused or failed dial, TLS or handshake error, identify rejected, a drop before 10 s) is one
  step of a failure streak: 2 s, 4 s, 8 s ... capped at 60 s, each picked at random between half
  and the whole step. Only a stable identified session clears the streak. `TAKARO_RECONNECT_BASE_MS`
  and `TAKARO_RECONNECT_MAX_MS` still set the streak's first step and cap; they do not slow the fast
  retry. A half-open link is closed from the connector side: Linux closes it when two WebSocket
  pings (every 5 s) go unanswered for a full interval or nothing arrives for 20 s, Windows after
  20 s without a frame; the close then follows the same fast retry. Log lines:
  `native: Takaro reconnect in N ms (fast retry after a stable session | failure streak N)` and
  `native: Takaro link silent (no frame or pong); closing it as dead`. A health snapshot
  (including a `protocol` block: version, streamId, acks, the manifest sent) is written to
  `<Saved>/Takaro/state/health.json`.
- **Toolchain.** `platform/linux/Dockerfile.build` is Debian buster pinned by digest, with
  packages from its dated snapshot, and builds OpenSSL 3.5.8 and libwebsockets 4.5.8 statically
  from SHA-256-checked archives. glibc 2.28 is the newest the server binary needs, and `build.sh`
  refuses a library that needs anything newer, exports a symbol, or has an unresolved strong symbol.
- **Tests.** `make -C native test` (or `native/build.sh --tests`) builds the library and runs, in
  the buster container: unit tests; the drift test (`capabilities.json` and `pins.json` equal the
  compiled tables); wire tests of the production Takaro half against a fake Takaro over TLS
  (identify, ping/pong, request correlation, every args shape, events, a forced 20 s outage with
  outbox replay, a killed process replaying from disk, identify rejection, unknown-build refusal,
  and protocol 1: negotiation, manifest, Game Profile (identify fields, `game.profile`,
  `getGameIcon`) and map Dimension, streamId/seq, eventAck, resend after a
  reconnect, `{ code, message }` errors, a manifest replacement, the protocol 0 fallbacks);
  and the real library preloaded into a stand-in server executable. With
  `CONAN_SERVER_BINARY=<25639945 ConanSandboxServer-Linux-Shipping>` it also checks that the scan
  reproduces the stage 1 addresses.
- **Windows tests.** `platform/windows/build.sh --tests` also cross-compiles
  `build-windows/tests/abortive_close_test.exe` (the abortive close of a dead link: address match,
  a raw socket pair, a real WinHTTP WebSocket against a loopback server). CI runs it under Wine, whose
  WinHTTP closes an unmarked WebSocket gracefully (the duplicate-delivery case); it also passes on
  Windows 11, where WinHTTP already resets one.

## Portable verification

**Contract level — every build, no game.** `native/build.sh --tests` (Linux) and
`platform/windows/build.sh --tests` plus the Wine run (Windows), as described above. CI runs both
in the `native` and `native-windows` jobs of `.github/workflows/conan-exiles.yml`.

**Runtime level — the real pinned Linux server with the library inside it.** The release
workflow's `verify` leg runs this for every Linux target, and a maintainer runs the same command
locally:

```bash
maintenance/bin/takaro-maint build --game conan-exiles --target linux-27518758 \
  --version 0.0.0-local --out dist
maintenance/bin/takaro-maint verify --game conan-exiles --target linux-27518758 \
  --artifacts dist --out reports --startup-timeout 900 --cleanup-orphans
```

Requirements: Linux x86_64 with Docker, about 16 GB of RAM for the server (it settles near
8.5-10 GB RSS; the container is capped at 14 GB), about 15 GB of disk (the 4.3 GB depot is
cached under `~/.cache/takaro-maint/steam` and copied into a throwaway install), and no
credentials: app 443030 is anonymous. A hosted `ubuntu-latest` runner (4 vCPU, 16 GB) is enough.

The hooks live in `maintenance/src/takaro_maint/games/conan_exiles/verify.py`. The run installs
the exact depots, deploys the built zip into `TakaroConanNative/`, writes
`ConanSandbox/Saved/Config/Takaro/takaro.json` (mode 0600: the fake Takaro's `wss://` URL, the
run's throwaway tokens and CA), and starts `ConanSandboxServer.sh` with `LD_PRELOAD` on the
library and `TAKARO_CONAN_SHUTDOWN_SECONDS=5`. The fake Takaro serves TLS from a CA made for that
run alone and negotiates protocol 1. Nothing is published on a host port and nobody joins.

| check | passes when |
|---|---|
| `build`, `startup` | the zip carries the target's identity; the server reaches `Engine is initialized` and the pinned files are still the ledger's bytes |
| `native-load` | `TakaroConanNative.log` shows this checkout's `version.txt`, the pinned build recognised by build-id and a `verified` scan, `ProcessEvent hooked`, and the bridge started `ready` |
| `native-identify` | identify carries `game`, `connector {name, version}`, offers protocol 1 and a `game.profile` with the pinned build; the library logs protocol 1; an empty ping is answered |
| `native-players` | `testReachability` is connectable and `getPlayers` (live GameState) is `[]` |
| `native-catalog` | `listItems` and `listEntities` return at least 1000 localised rows each, including `Stone`, `Plant Fiber`, `Rabbit`, `Hyena`; at most 5 % may carry their code as their name (rows like `Absinthe` are named after themselves) |
| `native-console` | `executeConsoleCommand "log LogTemp Verbose"` succeeds on the engine console and `listplayers` is refused |
| `action` | `sendMessage` reaches the chat code, which answers the structured `game_error` "No online Conan players are available for chat" (nobody is online, so not delivery) |
| `game-icon` | `getGameIcon` returns the PNG whose revision and size `game.profile` declared |
| `map` | a protocol 1 `capabilities` replacement carries the loaded map's dimension |
| `reconnect` | after a 1001 close from Takaro the library re-identifies and answers `testReachability` |
| `stop` | Takaro's `shutdown` ends the server with exit code 0 and `Takaro Conan native stopped` is logged. Build 27518758 segfaults inside `exit()` with or without the connector, so there exit code 139 passes when the server log ends with `LogExit: Exiting.` and `Log file closed` |

A library that does not recognise the build still loads, connects and refuses every action, so
`native-load`, `native-identify` and every action row fail on it: that is the failure this lane
exists to catch. The refusal is permanent, so the checks stop waiting as soon as they see it
(a refused stop is given 30 s rather than 600 s). Each run writes `reports/<target>/report.json` (source revision, target
fingerprint, artifact hashes, image digest, the server's own build and engine banner, per-check
outcomes) plus `server.log`, `ConanSandbox.log`, `TakaroConanNative.log`, `fake-takaro.log`
(tokens redacted) and `docker.log`. The container and the install are removed on success, failure
or interrupt; `--keep-on-failure` keeps the install for a post-mortem.

**CI and trigger policy.** `conan-exiles.yml` hands `runtime: true`, `runtime_platform: linux`,
`runtime_large_server: true` and `startup_timeout: 900` to `connector-release.yml`. The checks are
`Conan Exiles Connector / release / verify (linux-<build>)`, one per Linux target, and they run on
every pull request that changes Conan's build inputs (`scripts/pr-build-scope.sh`), every push to
`main` touching Conan, and every release; a failing one stops `publish`. The Windows targets keep
their contract verification (a Linux runner cannot host the Windows server). Each leg downloads its
depot from Steam uncached: the six Linux builds together outgrow the repository's 10 GB Actions
cache.

**Manual coverage.** Everything that needs a player stays on the live runbook with a real client
(the table in [README.md](README.md)), and every report lists it under `coverage.manual`: the
`player-connected`, `player-disconnected`, `chat-message`, `player-death` and `entity-killed`
events; `sendMessage` delivery, `getPlayer`, `getPlayerLocation`, `getPlayerInventory`, `giveItem`,
`teleportPlayer`, `kickPlayer`, `banPlayer`, `unbanPlayer`, `listBans` with a player online; and
the Discord chat bridge and module posts.

## Takaro-owned Conan mod path

The native connector needs no mod. An earlier Takaro-owned `.pak` was specified, but **no `.pak` is
built or shipped from this repo**: building it requires the Conan Exiles DevKit (Windows, Unreal
cook toolchain), so it cannot be downloaded from the releases page, and build 25639945 refuses both
the last `TakaroConan.pak` and Enhanced Pippi (`Mod is too old and needs to be updated for this
game version`). Specs live in `mod/TakaroConanBridge/`:

- `MOD_SPEC.md` — required minimal `TakaroConan.pak` behaviour.
- `BUILD_ENVIRONMENT.md` — Conan DevKit / cook toolchain gate.
- `INSTALL_RECONNECT_LIVE_TEST.md` — Pippi replacement, client relogin and live validation loop.
- `API_COVERAGE_BOUNDARY.md` — connector-owned actions/events vs wider Takaro MCP tools.
- `COMPLETION_CHECKLIST.md` — final done checklist for the server+client mod goal.
- `DEVKIT_IMPLEMENTATION_NOTES.md` — source-attributed DevKit implementation contract.
- `devkit-handoff/` — build contract and PowerShell build helpers (the blueprint and
  implementation plan live in the private workspace repo).

Read-only local gates (`check-mod-toolchain.sh`, `check-takaro-mod-install.sh`,
`audit-takaro-mod-goal.sh`) were used during the mod campaign; they are **not currently present in
this repo** (only `scripts/build-release.sh` ships here), so re-add them from the campaign workspace
before relying on them:

```bash
bash ../scripts/check-mod-toolchain.sh
bash ../scripts/check-takaro-mod-install.sh
bash ../scripts/audit-takaro-mod-goal.sh
```

The first gate must pass before this machine can build a cooked Conan `.pak`. The second must pass
before claiming the Takaro-owned mod is installed and replacing Pippi. The audit gate runs syntax,
build/tests, safe MCP live verification, toolchain, install and live mod gates, and must pass before
the full Takaro Conan mod goal can be called done.
