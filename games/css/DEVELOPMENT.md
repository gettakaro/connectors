# Counter-Strike: Source connector: development

A SourceMod plugin (`takaro_css.smx`) inside the Counter-Strike: Source dedicated server (srcds). It is the shared
Source plugin in [`games/source-sm`](../source-sm/) built with the Counter-Strike: Source adapter in this
folder. The ProjectSky [`sm-ext-websocket`](https://github.com/ProjectSky/sm-ext-websocket) and
[`sm-ext-json`](https://github.com/ProjectSky/sm-ext-json) extensions give it an outbound WebSocket
and JSON, so the plugin holds the Takaro connection itself: no sidecar, no inbound port, no RCON.
Those two extensions ship in the release zip; MetaMod:Source 1.12 and SourceMod 1.13 are installed
by the operator.

## Layout

| Path | What it is |
|---|---|
| `mod/addons/sourcemod/scripting/takaro_css.sp` | The game adapter: game id and name, game events, inventory, giveItem, locations, bot kills. |
| `mod/addons/sourcemod/scripting/takaro_css_catalog.inc` | Item and entity catalog (codes and display names). |
| `mod/cfg/sourcemod/takaro_css.cfg` | The config template shipped in the zip (no secrets). |
| `scripts/build-release.sh` | Release build for one catalog target (a wrapper around the shared build). |
| `capabilities.json` | What each Takaro action and event does on Counter-Strike: Source. |
| `../source-sm/scripting/takaro_source_core.inc` | The game-neutral plugin: Takaro protocol (v0 and v1 with event acks), players, chat, bans, cvars. |
| `../source-sm/scripting/takaro_source_adapter.inc` | The adapter contract every game implements. |
| `../source-sm/scripting/takaro_source_chat.inc`, `_reconnect.inc`, `_positions.inc` | Server chat name, reconnect policy, position snapshot pacing. |
| `../source-sm/scripts/build-release.sh` | The shared release build. |
| `../source-sm/tests/*_test.sp` | Unit-test plugins, run on a SourceMod server. |
| `../source-sm/tests/validate-static.mjs` | Source-level contract checks (actions, events, cvars, wire shapes, adapter, `capabilities.json`). |

Every cvar, the config file, the ban ledger and the server commands are named after the game:
`takaro_css_*`, `cfg/sourcemod/takaro_css.cfg`, `addons/sourcemod/data/takaro_css_bans.txt`, `takaro_css_reconnect` and
`takaro_css_state`. The zip mirrors the server's `cstrike/` folder.

## Build

```bash
games/css/scripts/build-release.sh 0.1.0 dist --target linux-27426644
games/css/scripts/build-release.sh 0.1.0 dist --target windows-27426644
# or through the maintenance tool, as CI does:
maintenance/bin/takaro-maint build --game css --target linux-27426644 --version 0.1.0 --out dist --toolchain container
```

Everything the build downloads is pinned in `catalog/css/targets/<platform>-<build>.json`: the
SourceMod 1.13 Linux package (for `spcomp64` and the includes), the extension zips and their
licenses, each by SHA-256, cached under `$TAKARO_MAINT_CACHE/source-sm`. The plugin is compiled once,
inside the pinned Debian image, against the Linux extension includes, with zero warnings allowed;
the Windows and Linux zips carry the same `.smx` and differ only in the extension binaries. spcomp
stamps the wall-clock compile time into the plugin, so the build sets it to the commit time; two
builds of one commit are byte-identical (CI checks this). Set `SPCOMP` to compile with a local
compiler while developing.

The release version is written into `PLUGIN_VERSION` in the staged copy; release-please also keeps
the tracked `#define PLUGIN_VERSION` line current.

## Tests

```bash
node games/source-sm/tests/validate-static.mjs css
```

The build also compiles `takaro_source_chat_test.sp` and `takaro_source_reconnect_test.sp` (never
shipped) into `_data/build/stage-<fp16>/out/`. Copy a test `.smx` into any SourceMod server's
`addons/sourcemod/plugins/` and run `sm plugins load takaro_source_chat_test`: it prints
`takaro_source_chat_test: PASS <n>` (or one `FAIL` line per broken case), then unloads itself.

Set `takaro_css_debug 1` to log every Takaro request and the response the plugin sent.

## Behaviour notes

- Reconnects are scheduled by the plugin (`takaro_source_reconnect.inc`); the extension's own automatic
  reconnection is off. A connection that was identified and stayed up for 10 s is retried 0.25-1.0 s
  after it drops; only consecutive failures back off, up to `takaro_css_reconnect_max_ms`. The plugin pings
  Takaro every 10 s and closes a link that has been silent for 30 s. Unacknowledged v1 events stay
  queued and are resent after every reconnect.
- Identity is the SteamID64 (`platformId` `steam:<id>`). A server started with `-insecure` has no
  Steam auth; real clients then get a `SOURCE_<userid>` fallback id that `banPlayer` refuses.
- `banPlayer` and `unbanPlayer` go through the engine's `banid` and `removeid`; the connector keeps its
  own ledger (reason, expiry) and re-applies it on load. `listBans` also reports permanent bans from
  `cfg/banned_user.cfg`.
- Only an absent or null `expiresAt` is a permanent ban; Takaro's own far-future date (year 3021) is one
  too. Any other value that is not an ISO 8601 date is refused, a past date bans nobody, and UTC offsets
  are applied. The ledger is written before the ban or unban is made; a write that fails answers an error.
  A ledger that cannot be read at start is copied to `takaro_css_bans.txt.unreadable-<time>` and never
  written over: ban, unban and `listBans` answer an error until it is fixed or removed and the server restarted.
- No player event is collected while `registration_token` is empty. Changing the ws_url, identity or
  registration token drops the events queued for the old account and starts a new event stream; a
  reconnect to the same account keeps them.
- `executeConsoleCommand` runs only allowlisted commands. `shutdown` (and the `server.shutdown`
  capability on protocol v1) exists only when `takaro_css_shutdown_enabled` is `1`.
- `chat-message` is emitted only for chat the game delivers (the event follows the game's `SayText2`),
  so rate-limited or gagged chat is not reported. `sendMessage` output never echoes back as chat.
- Identify reports the game (`css`), the connector name and version, and the game version from
  `steam.inf` (`game.profile`).
- Bots are not Takaro players unless `takaro_css_include_bots` is `1`. A Takaro player killing a bot is
  reported as `entity-killed` (`Terrorist Bot` / `Counter-Terrorist Bot`, by team); a killed hostage
  comes from `hostage_killed`.
- `giveItem` codes are weapon names without the `weapon_` prefix (`ak47`, `awp`, `hegrenade`, ...),
  given with `GivePlayerItem`, plus `kevlar`, `assaultsuit` (kevlar and helmet), `defuser` and
  `money`, which set `m_ArmorValue`, `m_bHasHelmet`, `m_bHasDefuser` and `m_iAccount` and read them
  back. Money is capped at 16000, the game's own limit. Living players only, at most 10 weapons per call.
- `getPlayerInventory` lists `m_hMyWeapons` (grenade counts from `m_iAmmo`), armor, helmet, defuse
  kit and money.
- `teleportPlayer` (shared core) moves the player to the lowest free spot at or just above the
  target: Takaro stores whole-number positions, so a saved spot can sit inside the floor, and the
  engine would put a stuck player back.
- `listLocations` reads the running map: Terrorist and Counter-Terrorist spawns, the bomb site
  centres from `cs_player_manager` and hostages.
- No gamedata signatures: everything goes through SourceMod core, game events and netprops.

## Release

release-please (`games/css`, component `css`) opens the release PR; `.github/workflows/css.yml`
runs the static checks and hands the build to the shared `connector-release.yml`, which builds every
`candidate`/`maintained` target in `catalog/css/targets/`, builds it again to prove identical bytes,
and publishes `takaro-css-<platform>-<build>-<version>.zip` plus `SHA256SUMS`. A new game build is
a new target record (`maintenance/bin/takaro-maint steam pin --game css ...`).
