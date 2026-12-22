# SCP:SL connector: development

The connector is a plain LabAPI plugin (LabAPI ships with the dedicated server). It needs no EXILED
or other framework and holds the Takaro WebSocket itself:

```
mod/src/Plugin.cs             entry point: config, LabAPI events, console tap, .chat command; starts the client
                              once the server is ready
mod/src/Protocol/             Takaro WebSocket client (protocol v1), Capability Manifest, args, reconnect policy,
                              game profile
mod/src/Game/IGame.cs         everything the connector needs from the game, as plain data
mod/src/Game/ScpslGame.cs     the only file that calls the game API (IGame implementation)
mod/src/Game/MainThread.cs    queued work run on the game thread under a per-frame budget
mod/src/Game/Actions.cs       one handler per Takaro action
mod/src/Game/Events.cs        game signals -> Takaro events
mod/src/Game/PlayerRegistry.cs known players (players.json) and their Takaro identity fields
mod/src/Core/Coverage.cs      one record per Takaro action and event; capabilities.json must match it
tests/                        contract tests: a fake Takaro and a fake IGame drive the real code
```

## Build and test

`scripts/build.sh` builds `bin/` against a server install for local work:

```
SCPSL_MANAGED=<server>/SCPSL_Data/Managed NEWTONSOFT=<Newtonsoft.Json.dll, net45> scripts/build.sh
```

`scripts/test.sh` (same `NEWTONSOFT`) compiles the protocol, action and event code without the game
assemblies and runs the contract tests, including the check that `capabilities.json` equals
`Coverage.cs`. Both use the pinned `mono` image (Docker). Copy `bin/Takaro.ScpSl.dll` to
`LabAPI/plugins/global/` and `bin/Newtonsoft.Json.dll` to `LabAPI/dependencies/global/`, then restart
the server.

## Release build

`scripts/build-release.sh` builds the zip for one catalog target (`catalog/scpsl/targets/<target>.json`):
it fetches the pinned server assemblies and Newtonsoft.Json, checks their sha256, compiles
deterministically and packs the `LabAPI` layout. The CI workflow `.github/workflows/scpsl.yml` runs the
build and the contract tests.

## Architecture notes

- **Identify after the server is ready.** Takaro reads the item and entity catalogue right after a new
  server registers, so the client starts once the item loader has filled.
- **The game thread.** Game API calls run through `MainThread`, under a per-frame budget.
- **Player identity.** The game's user id is `<id>@steam` or `<id>@discord`. Steam players are sent with
  `gameId` = SteamID64, `steamId` and `platformId steam:<id>`; Discord players with `platformId discord:<id>`.
- **Messages.** The game has no text chat. `sendMessage` shows an on-screen hint (recent lines
  stacked) and prints to the player console; text with `<` is wrapped in `<noparse>`. Players talk to Takaro with the `.chat` / `.c` console command.
- **Console.** `executeConsoleCommand` runs a Remote Admin command, else a server console command of that
  name; the Remote Admin command's own success flag becomes `success`. `shutdown` is its own action.
- **Catalogues.** Item names come from the game's item translations, role names from the game's role
  translations, locations are a standable spot in each room of the current facility.
- **Round restarts.** Every client reconnects. Leaves are held for 90 s: a player who returns raises no
  leave or join and stays in `getPlayers`; one who does not is reported as left.
- **No map, no progression.** The facility is generated every round and the game keeps no player levels.
- **Kills.** Player victims are `player-death` (with `attacker` when another player did it). Dummy
  victims are `entity-killed`.
- **Game Profile.** `game.profile` carries the game version and the icon, `assets/icon-256.png`, embedded
  in the DLL.

## A new SCP:SL build

Before a new target is added: install the build, run the connector with a real client, and recheck at
least join, `.chat`, getPlayers, teleport, giveItem, kick, ban and a death. Then add
`catalog/scpsl/targets/linux-<buildid>.json` with the new depot manifests and reference hashes.
