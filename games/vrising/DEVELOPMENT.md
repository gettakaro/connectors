# V Rising connector: development

The connector is a BepInEx 6 IL2CPP plugin for the V Rising dedicated server, `BepInEx/plugins/TakaroVRising/`.
It holds the Takaro WebSocket itself; there is no sidecar.

```
mod/src/Plugin.cs              entry point: config, Harmony hooks, starts the client once the world is loaded
mod/src/Protocol/              Takaro WebSocket client (protocol v1), Capability Manifest, args, reconnect policy, game profile
mod/src/Core/                  config, log file, Coverage.cs (one record per Takaro action and event)
mod/src/Game/Ecs.cs            raw component access to the server's Unity ECS world, main-thread queue
mod/src/Game/Actions.cs        one handler per Takaro action
mod/src/Game/Events.cs         game signals -> Takaro events
mod/src/Game/Players.cs        User entities, identity, position, teleport
mod/src/Game/Catalog.cs        items and creatures from the spawnable prefabs; Names.cs turns prefab names into names
mod/src/Game/Inventory.cs      inventory read and giveItem
mod/src/Game/Moderation.cs     chat output, kick, the game's ban list and bans.json
mod/src/Game/Progression.cs    Gear Level and V Blood bosses; ProgressionTracks.cs builds the answer
tests/                         contract tests: a fake Takaro drives the real protocol client
```

## Build and test

```
scripts/test.sh                                        contract tests, no game files needed
scripts/build.sh                                       the plugin folder in _data/dist/TakaroVRising
scripts/build-release.sh <version> <out-dir>           the release zip
```

Everything is pinned by the catalog target (`catalog/vrising/targets/`) and runs in its .NET SDK image (Docker).
The plugin compiles against BepInEx core and the interop assemblies BepInEx generates on a server's first boot.
The build generates the same assemblies without a server: `tools/generate-interop` runs the generator from the
pinned BepInEx pack on two files of the pinned server depot. That takes several minutes once per target, then
`_data/refs/` is reused. `VRISING_BEPINEX=<server>/BepInEx` compiles against a server's own folder instead.

The build renames the bundled Newtonsoft.Json to `TakaroVRising.Newtonsoft` so it cannot clash with the game's
own copy. `scripts/test.sh` also checks that `capabilities.json` equals `Coverage.cs` (`scripts/test.sh --write`
regenerates it).

## Architecture notes

- **Identify after the world loads.** Takaro reads the item and entity catalogue right after a new server
  registers, so the client starts only once the prefab data is loaded.
- **The main thread.** Everything that touches the ECS world runs on the main thread through a queue with a
  2 ms budget per frame. Long scans (the `nearby` command) are split over frames.
- **Player identity.** `gameId` is the SteamID64 (`User.PlatformId`), also sent as `steamId` and
  `platformId steam:<id>`. A player appears once the vampire has a name.
- **Bans.** Bans go to the game's own list (`banlist.txt`), so they work without Takaro and unban works
  offline. Reason, name and expiry are kept in `bans.json`; the connector lifts timed bans when they expire.
- **Console.** The dedicated server has no console a plugin can drive. `executeConsoleCommand` runs a few
  connector commands (`help`, `players`, `say`, `version`, `bans`, `nearby`), limited by `CONSOLE_ALLOWLIST`.
- **Names.** The server ships no translations. Item and creature names are made from the prefab names
  (`Item_Weapon_Sword_T01_Bone` becomes "Bone Sword"); names that would collide keep their region or faction.
- **Deaths.** A downed vampire is not dead. `player-death` comes when it really dies, with the attacking player
  and the position. `entity-killed` is a creature killed by a player (or its projectile or minion), with the
  weapon the player holds.
- **Teleport.** The game's movement check snaps a player back unless the last valid position moves too, so
  teleport writes the same components as the game's own teleport.
- **Progression.** V Rising has no experience. `getPlayerProgression` returns the Gear Level, rounded like the
  game shows it (the sum is a float, so 88 can read as 87.999), and the number of V Blood bosses defeated. One
  vampire per server that survives death is Takaro's implicit character, so `players.characters` is not declared.
- **Game Profile.** `game.profile` carries the game version from the server's `VERSION` file and the icon,
  `assets/icon-256.png` (from the server executable), embedded in the DLL and served by `getGameIcon`.

## A new V Rising build

The plugin reads game components through the interop BepInEx generates, so a game update can move or rename
them. After an update: add a catalog target for the new build, rebuild, run the connector with a real client,
and recheck at least join, chat, getPlayers, teleport, giveItem, kick, ban, a creature kill and a death.
