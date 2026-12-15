# Shared Source SourceMod plugin: development

The game-neutral part of the SourceMod connectors for Source-engine games. It is not a release
package of its own: each game folder (`games/l4d2`, `games/css`) holds a small adapter plugin that
includes this core and is built and released on its own.

## Layout

| Path | What it is |
|---|---|
| `scripting/takaro_source_core.inc` | The plugin: Takaro protocol (v0 and v1 with event acks), players, chat, messages, console, teleport, kick and bans, positions, cvars. |
| `scripting/takaro_source_adapter.inc` | The adapter contract: the `Adapter_*` functions every game defines. |
| `scripting/takaro_source_chat.inc` | Server chat name resolution and the one renderer for Takaro chat lines. |
| `scripting/takaro_source_reconnect.inc` | Reconnect policy: delay per failure streak, stable-session and liveness timeouts. |
| `scripting/takaro_source_positions.inc` | Position snapshot pacing and receipt deadlines. |
| `scripts/build-release.sh` | The release build every game's `scripts/build-release.sh` calls with its game id. |
| `tests/*_test.sp` | Unit-test plugins, compiled by every game build, never shipped. |
| `tests/validate-static.mjs` | Source-level contract checks, run per game: `node games/source-sm/tests/validate-static.mjs <game>`. |

## Adding a game

A game plugin `games/<id>/mod/addons/sourcemod/scripting/takaro_<id>.sp` defines `PLUGIN_VERSION`
(with the `x-release-please-version` marker), `TAKARO_GAME_ID "<id>"` and `TAKARO_GAME_NAME`,
includes `takaro_source_core.inc` and implements every function in `takaro_source_adapter.inc`.
Everything is named after the id: cvars `takaro_<id>_*`, `cfg/sourcemod/takaro_<id>.cfg`, the ban
ledger `addons/sourcemod/data/takaro_<id>_bans.txt`. Use SourceMod core, game events and netprops
only: no gamedata signatures, SDKCall or DHooks, so a game update does not break the plugin.

Then add the game like any other connector: `catalog/<id>/` (game and targets), the maintenance
adapter (`maintenance/src/takaro_maint/games/<id>/`, one line over `_sourcemod.py`), a workflow
`.github/workflows/<id>.yml` that also watches `games/source-sm/**`, the release-please package and
manifest entry, the release job in `release-please.yml`, and the game in `validate-static.mjs`.

A change here rebuilds every game that uses it (`scripts/pr-build-scope.sh`), so check each game's
static validation and build.

Team Fortress 2 (`games/tf2`) still carries its own copy of this plugin.
