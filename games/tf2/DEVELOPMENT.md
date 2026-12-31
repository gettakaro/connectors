# Team Fortress 2 connector: development

A SourceMod plugin (`takaro_tf2.smx`) inside the TF2 dedicated server (srcds). The ProjectSky
[`sm-ext-websocket`](https://github.com/ProjectSky/sm-ext-websocket) and
[`sm-ext-json`](https://github.com/ProjectSky/sm-ext-json) extensions give it an outbound WebSocket
and JSON, so the plugin holds the Takaro connection itself: no sidecar, no inbound port, no RCON.
Those two extensions are production dependencies and ship in the release zip; MetaMod:Source 1.12
and SourceMod 1.13 are installed by the operator.

## Layout

| Path | What it is |
|---|---|
| `mod/addons/sourcemod/scripting/takaro_tf2.sp` | The plugin: Takaro protocol (v0 and v1 with event acks), game adapter, cvars. |
| `mod/addons/sourcemod/scripting/takaro_tf2_chat.inc` | Server chat name resolution and the one renderer for Takaro chat lines. |
| `mod/addons/sourcemod/scripting/takaro_tf2_entity_names.inc` | Entity and weapon display names for `listEntities` and `entity-killed`. |
| `mod/addons/sourcemod/scripting/takaro_tf2_reconnect.inc` | Reconnect policy: delay per failure streak, stable-session and liveness timeouts. |
| `mod/addons/sourcemod/scripting/takaro_tf2_positions.inc` | Position snapshot pacing, exact-sequence receipts, and receipt deadlines. |
| `mod/addons/sourcemod/scripting/takaro_tf2_bantime.inc` | Reads ban end times (ISO 8601 with UTC offsets, no 32-bit `ParseTime`). |
| `mod/addons/sourcemod/scripting/takaro_tf2_item_catalog.inc` | Generated weapon catalog for `listItems` (item definition index, in-game name). |
| `mod/cfg/sourcemod/takaro_tf2.cfg` | The config template shipped in the zip (no secrets). |
| `scripts/build-release.sh` | Release build for one catalog target. |
| `scripts/generate-tf2-item-catalog.mjs` | Regenerates the item catalog from the TF2 item schema. |
| `scripts/run-live-smoke.sh` | Boots a local srcds against the fake Takaro in `tests/live-harness.mjs`. |
| `tests/takaro_tf2_chat_test.sp` | Unit tests for `takaro_tf2_chat.inc`, run as a plugin on a SourceMod server. |
| `tests/takaro_tf2_reconnect_test.sp` | Unit tests for `takaro_tf2_reconnect.inc`, run the same way. |
| `tests/takaro_tf2_entity_names_test.sp` | Unit tests for `takaro_tf2_entity_names.inc`, run the same way. |
| `tests/takaro_tf2_bantime_test.sp` | Unit tests for `takaro_tf2_bantime.inc`, run the same way. |
| `tests/validate-static.mjs` | Source-level contract checks (actions, events, cvars, wire shapes, `capabilities.json`). |
| `capabilities.json` | What each Takaro action and event does on TF2. |

Protocol v1 advertises `events.player-positions` with a three-second minimum interval. After
a matching receipt, the server waits three seconds before capturing another complete batch.
Each included in-game client contributes its current server entity origin and map dimension,
including dead players and spectators. Missing entities defer the batch. Reconnects discard
old snapshots, and chat includes the sender's current entity position.
Real-client position acceptance was exercised on Linux server build 27272151 with Windows client build 27272176, on Windows and Linux server build 27300933 with Windows client build 27300961, on Windows and Linux server build 27330483 with Windows client build 27330496, and on Windows and Linux server build 27429231 with Windows client build 27429267. Other catalog target combinations retain build coverage.

The zip mirrors the server's `tf/` folder (`addons/sourcemod/...` and `cfg/sourcemod/...`).

## Build

```bash
games/tf2/scripts/build-release.sh 0.1.0 dist --target linux-27429231
games/tf2/scripts/build-release.sh 0.1.0 dist --target windows-27429231
# or through the maintenance tool, as CI does:
maintenance/bin/takaro-maint build --game tf2 --target linux-27429231 --version 0.1.0 --out dist --toolchain container
```

Everything the build downloads is pinned in `catalog/tf2/targets/<platform>-<build>.json`: the
SourceMod 1.13 Linux package (for `spcomp64` and the includes), the extension zips and their licenses,
each by SHA-256, cached under `$TAKARO_MAINT_CACHE/tf2`. The plugin is compiled once, inside the pinned
Debian image, against the Linux extension includes, with zero warnings allowed; the Windows and Linux
zips carry the same `.smx` and differ only in the extension binaries. spcomp stamps the wall-clock
compile time into the plugin, so the build sets it to the commit time; two builds of one commit are
byte-identical (CI checks this). Set `SPCOMP` to compile with a local compiler while developing.

The release version is written into `PLUGIN_VERSION` in the staged copy; release-please also keeps
the tracked `#define PLUGIN_VERSION` line current.

## Tests

```bash
node games/tf2/tests/validate-static.mjs
```

The build also compiles `tests/takaro_tf2_chat_test.sp` (never shipped) to
`_data/build/stage-<fp16>/out/takaro_tf2_chat_test.smx`. Copy it into any SourceMod server's
`addons/sourcemod/plugins/` and run `sm plugins load takaro_tf2_chat_test`: it prints
`takaro_tf2_chat_test: PASS <n>` (or one `FAIL` line per broken case) to the server console and the
SourceMod log, then unloads itself. `takaro_tf2_reconnect_test.smx`, `takaro_tf2_entity_names_test.smx` and
`takaro_tf2_bantime_test.smx` are built and run the same way and print `takaro_tf2_reconnect_test: PASS <n>`,
`takaro_tf2_entity_names_test: PASS <n>` and `takaro_tf2_bantime_test: PASS <n>`.

`run-live-smoke.sh` needs a local TF2 dedicated server with MetaMod:Source 1.12 and SourceMod 1.13
installed, and the `ws` npm package for the fake Takaro:

```bash
npm install --prefix games/tf2/_data/harness ws@8
TF2_SERVER_ROOT=/path/to/tf2-server \
TF2_PACKAGE=games/tf2/_data/dist/<fp16>/takaro-tf2-linux-27429231-0.1.0.zip \
  games/tf2/scripts/run-live-smoke.sh
```

It unpacks the zip into the server, points the plugin at the local harness, starts srcds on
`ctf_2fort` and fails unless the plugin identifies, answers every non-destructive action with the
right shape, refuses a command outside the allowlist and a private message to an offline player,
keeps shutdown disabled, and emits bot-backed
connect, death and disconnect events. Your own `takaro_tf2.cfg` is restored afterwards. Logs go to
`games/tf2/_data/logs/`.

## Item catalog

```bash
node games/tf2/scripts/generate-tf2-item-catalog.mjs
```

reads the localized TF2 item schema from
[`tsuza/tf2-item-schema`](https://github.com/tsuza/tf2-item-schema) and writes every `tf_weapon*`
item (code = item definition index) to `takaro_tf2_item_catalog.inc`.

## Behaviour notes

- Reconnects are scheduled by the plugin (`takaro_tf2_reconnect.inc`); the extension's own automatic
  reconnection is off, because it has no jitter and resets its backoff on any handshake. A connection
  that was identified and stayed up for 10 s is retried 0.25-1.0 s after it drops, so it is
  identified again within about 2 s. Only consecutive failures back off: `takaro_tf2_reconnect_min_ms`
  doubled per failure plus up to 100 % jitter, capped at `takaro_tf2_reconnect_max_ms` (75-100 % of
  the cap once there); the streak resets after the next stable connection. The plugin pings Takaro
  every 10 s; 30 s without any inbound frame closes the socket as dead (a blackholed link never sends
  a reset). The socket must open within 15 s and be identified within 20 s. Unacknowledged v1 events
  stay queued and are resent after every reconnect. `takaro_tf2_reconnect` forces a reconnect and
  `takaro_tf2_state` prints the connection state, failure streak and pending reconnect.
- Identity is the SteamID64 (`platformId` `steam:<id>`). A server started with `-insecure` has no
  Steam auth; real clients then get a `SOURCE_<userid>` fallback id that `banPlayer` refuses.
- `banPlayer` and `unbanPlayer` go through the engine's `banid` and `removeid`; the connector keeps
  its own ledger in `addons/sourcemod/data/takaro_tf2_bans.txt` (reason, expiry) and re-applies it on
  load. `listBans` also reports permanent bans from `cfg/banned_user.cfg`.
- Only an absent or null `expiresAt` is a permanent ban; Takaro's own far-future date (year 3021) is one
  too. Any other value that is not an ISO 8601 date is refused, a past date bans nobody, and UTC offsets
  are applied. The ledger is written before the ban or unban is made; a write that fails answers an error.
  A ledger that cannot be read at start is copied to `takaro_tf2_bans.txt.unreadable-<time>` and never
  written over: ban, unban and `listBans` answer an error until it is fixed or removed and the server restarted.
- No player event is collected while `takaro_tf2_registration_token` is empty. Changing the ws_url,
  identity or registration token drops the events queued for the old account and starts a new event
  stream; a reconnect to the same account keeps them.
- `executeConsoleCommand` runs only commands in `takaro_tf2_command_allowlist_exact` or starting
  with a prefix in `takaro_tf2_command_allowlist_prefixes`. `shutdown` (and the `server.shutdown`
  capability on protocol v1) exists only when `takaro_tf2_shutdown_enabled` is `1`.
- `sendMessage` renders `[<sender>] <message>` through `FormatServerChatMessage`; the sender is
  `opts.senderNameOverride`, then `takaro_tf2_server_chat_name`, then `Takaro` (`ResolveServerChatName`).
  The output goes through `PrintToChat`/`PrintToChatAll`, which never reaches the `say` listeners, so it
  cannot echo back as `chat-message`.
- `chat-message` is emitted only for chat the game delivers: the `say`/`say_team` listener records the
  line, and the event follows once the game sends that player's `SayText2` (within a second, so chat
  plugins that re-send it a frame later still count). Chat dropped by TF2's rate limit
  (`sv_chat_bucket_size_tier*`, `sv_chat_seconds_per_msg_tier`), antiflood or a gag is not reported.
  Bot chat is reported straight from the listener.
- `sendMessage` with `opts.recipient` reaches only that player and answers `not_found` when the
  player is not online; Takaro may send the args as a JSON string, so both forms are read.
- `getPlayerInventory` lists the equipped weapons; `giveItem` answers a structured unsupported error.
- `listLocations` reads the running map (intelligence, team spawns, control points); `getMapInfo`
  answers a disabled map and `getMapTile` a transparent placeholder.
- `entity-killed` covers TF2's `object_destroyed` (Engineer buildings), not every entity removal. `entity` is the
  display name ("Sentry Gun"); `weapon` is a display name too: a stock kill icon's name, else the attacker's active
  weapon from the item catalog, else a readable form of the icon. Takaro refuses events with fields it does not
  know, so the classname (the `listEntities` code) and the raw kill icon are only in `msg`.

## Release

release-please (`games/tf2`, component `tf2`) opens the release PR; `.github/workflows/tf2.yml`
runs the static checks and hands the build to the shared `connector-release.yml`, which builds every
`candidate`/`maintained` target in `catalog/tf2/targets/`, builds it again to prove identical bytes,
and publishes `takaro-tf2-<platform>-<build>-<version>.zip` plus `SHA256SUMS`. A new TF2 build is a
new target record (`maintenance/bin/takaro-maint steam pin --game tf2 ...`).
