# Unturned connector: development

The connector is a plain Unturned module, `Modules/Takaro/` (`Takaro.module` names
`Bin/Takaro.Unturned.dll` with role `Server`). Unturned loads it on the dedicated server through
`IModuleNexus`; it needs no RocketMod or OpenMod. The module holds the Takaro WebSocket itself:

```
mod/src/TakaroNexus.cs        entry point (IModuleNexus): config, game hooks, starts the client once the level is loaded
mod/src/Protocol/             Takaro WebSocket client (protocol v1), Capability Manifest, args, reconnect policy, game profile
mod/src/Game/IGame.cs         everything the connector needs from the game, as plain data
mod/src/Game/UnturnedGame.cs  the only file that calls the game API (IGame implementation)
mod/src/Game/MainThread.cs    queued work run on the game thread under a per-frame budget
mod/src/Game/Actions.cs       one handler per Takaro action
mod/src/Game/Events.cs        game signals -> Takaro events
mod/src/Game/PlayerRegistry.cs known players (players.json) and their Takaro identity fields
mod/src/Map/                  protocol v1 map tiles from the level's own Map.png
mod/src/Core/Coverage.cs      one record per Takaro action and event; capabilities.json must match it
tests/                        contract tests: a fake Takaro and a fake IGame drive the real code
```

## Build and test

`scripts/build.sh` builds `bin/Takaro/` against a server install for local work:

```
UNTURNED_MANAGED=<server>/Unturned_Headless_Data/Managed scripts/build.sh
```

`scripts/test.sh` compiles the protocol, action and event code without the game assemblies and runs the
contract tests, including the check that `capabilities.json` equals `Coverage.cs`. Both use the pinned
`mono` image (Docker). Copy `bin/Takaro` to `<server>/Modules/Takaro` and restart the server to try a build.

## Release build

`scripts/build-release.sh` builds the zip for one catalog target (`catalog/unturned/targets/<target>.json`):
it fetches the pinned server assemblies, checks their sha256, compiles deterministically and packs
`Modules/Takaro/`. The CI workflow `.github/workflows/unturned.yml` runs the build and the contract tests.

## Architecture notes

- **Identify after the level loads.** Takaro reads the item and entity catalogue right after a new server
  registers. The client starts on `Level.onPostLevelLoaded`, so the catalogue and the map are ready by then.
- **The game thread.** Game API calls run through `MainThread`, under a per-frame budget. Map tiles are cut on a
  worker thread from a PNG decoded once.
- **Player identity.** `gameId` is the SteamID64, also sent as `steamId` and `platformId steam:<id>`. Unturned
  servers only admit Steam accounts.
- **Bans.** Bans go to the game's own list (`SteamBlacklist`, `Blacklist.dat`) with reason and duration, so they
  work without Takaro and unban works offline. The game checks `time > banned + duration` in `uint` arithmetic:
  a permanent ban is stored as the largest duration that does not wrap, and `listBans` reports anything with more
  than 50 years left as permanent (`expiresAt` null).
  Only an absent or null `expiresAt` is permanent: anything that is not an ISO 8601 date answers `invalid_args`,
  and a date already past bans nobody.
- **Console.** `executeConsoleCommand` runs `Commander.execute` and captures what the command printed; a red
  (error) line makes `success` false. Vanilla `slay` kills and permanently bans, so it is not in the default
  allowlist; `shutdown` is its own action, behind `ENABLE_DESTRUCTIVE_COMMANDS`.
- **Inventory.** Every item sits in its own slot. `getPlayerInventory` merges equal item id and quality into one
  row with the count; `item.amount` is the item's contents (rounds in a magazine), not a stack size.
- **Kills.** The game reports a kill only as a player stat (`KILLS_ZOMBIES_*`, `KILLS_ANIMALS`). The connector
  remembers the last zombie or animal each player damaged and the item in hand, and pairs that with the stat to
  send `entity-killed`. No item in hand is `fists`.
- **Deaths.** `player-death` carries `player`, `attacker` (only when another player did it) and `position`; Takaro
  rejects any other field, so the cause of death stays in the connector log.
- **Chat.** World chat is `global`, area chat is also `global` (Takaro has no proximity channel), group chat is
  `team`. Server-sent text is never re-sent as a player chat event.
- **Progression.** Unturned has no overall character level. `getPlayerProgression` returns one track per skill
  (`offense.overkill`, `support.cooking`, ...).
- **Game Profile.** `game.profile` carries the game version (`Provider.APP_VERSION`) and the icon,
  `assets/icon-256.png` (Steam library art of app 304930, 256 x 256 PNG, at most 128 KiB), embedded in the DLL;
  `getGameIcon` serves it, under a revision taken from its sha256.

## A new Unturned build

The module uses the game's public API, so a new build usually keeps working. Before a new target is added:
install the build, run the connector with a real client, and recheck at least join, chat, getPlayers,
teleport, giveItem, kick, ban and a zombie kill. Then add `catalog/unturned/targets/linux-<buildid>.json` with
the new depot manifests and the reference hashes.
