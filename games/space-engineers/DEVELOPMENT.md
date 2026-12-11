# Space Engineers connector: development

The connector is one .NET Framework 4.8 assembly, `Takaro.SpaceEngineers.dll`, that implements
`VRage.Plugins.IPlugin`. The stock dedicated server loads it from the `<Plugins>` list in
`SpaceEngineers-Dedicated.cfg`; it needs no Torch and no other plugin loader. The plugin holds the Takaro
WebSocket itself:

```
mod/src/TakaroPlugin.cs              entry point (IPlugin): config, session hooks, starts the client once the world runs
mod/src/Protocol/                    Takaro client (protocol v1), Capability Manifest, args, reconnect policy, game profile
mod/src/Protocol/TlsWebSocket.cs     RFC 6455 client over TcpClient + SslStream (see "WebSocket" below)
mod/src/Game/IGame.cs                everything the connector needs from the game, as plain data
mod/src/Game/SpaceEngineersGame.cs   the only file besides TakaroPlugin.cs that uses game types (IGame implementation)
mod/src/Game/MainThread.cs           queued work run on the game thread under a per-frame budget
mod/src/Game/Actions.cs              one handler per Takaro action
mod/src/Game/ConsoleCommands.cs      the connector's own console commands (help, status, players, say, ...)
mod/src/Game/Events.cs               game signals -> Takaro events
mod/src/Game/PlayerRegistry.cs       known players (players.json) and their Takaro identity fields
mod/src/Game/BanStore.cs             reason and expiry of bans (bans.json); the game's own ban list decides who is banned
mod/src/Core/Coverage.cs             one record per Takaro action and event; capabilities.json must match it
mod/src/Core/LogTail.cs              follows the server log for log events
tests/                               contract tests: a fake Takaro and a fake IGame drive the real code
```

## Build and test

`scripts/build.sh` builds `bin/Takaro/` against a dedicated server install (the game assemblies are not
redistributable, so they come from your own install):

```
SE_BIN=<server>/DedicatedServer64 scripts/build.sh
```

It compiles with `csc` from the pinned `mono` image (Docker) against the .NET Framework 4.8 reference
assemblies, not Mono's class library: Mono has methods .NET Framework lacks, and a call to one of them fails
only at load time on the server. `scripts/test.sh` compiles everything except `SpaceEngineersGame.cs` and
`TakaroPlugin.cs` and runs the contract tests, including the check that `capabilities.json` equals
`Coverage.cs`. It needs only `Newtonsoft.Json.dll` from `SE_BIN`.

To try a build, stop the server, copy `bin/Takaro/` into the server's data folder, make sure
`SpaceEngineers-Dedicated.cfg` lists the DLL under `<Plugins>`, and start the server.

## Release build

`scripts/build-release.sh` builds the zip for one catalog target (`catalog/space-engineers/targets/<target>.json`).
The CI workflow `.github/workflows/space-engineers.yml` runs the build and the contract tests.

## Architecture notes

- **Identify after the world runs.** Takaro reads the item and entity catalogue right after a new server
  registers, so the client starts only once the session is loaded and ready.
- **The game thread.** Game API calls run through `MainThread`, under a per-frame budget. The WebSocket,
  JSON and the log tail run on worker threads.
- **WebSocket.** `System.Net.WebSockets.ClientWebSocket` is not implemented under Wine
  (`WebSocketProtocolComponent`), while `SslStream` with TLS 1.2 works on Windows and Wine alike. The connector
  therefore has its own small RFC 6455 client (`TlsWebSocket`): masked frames, fragments, ping/pong, close,
  IPv4 first with a per-address timeout.
- **Plugins force Experimental Mode.** The server runs in Experimental Mode while any plugin is loaded, and
  players accept a prompt when they join. Nothing in the connector can change that.
- **Server identity.** An `IDENTITY_TOKEN` in `TakaroConfig.txt` wins. Without one the identity is derived from
  `SERVER_NAME` on the first start and kept in `<data folder>/Takaro/identity.txt`; later starts use that file, so
  renaming the server does not register a new one in Takaro.
- **Player identity.** `gameId` is the account id the server sees. A Steam player is also sent as `steamId`
  and `platformId steam:<id>`; a crossplay Xbox player as `xboxLiveId` and `platformId xbox:<id>`; a PlayStation
  player as `platformId psn:<id>`.
- **Chat.** Takaro messages go out as a scripted chat message with the sender name and colour, sent only to the
  recipient's connection for a whisper. Global chat is `global`, faction chat `team`, private chat `whisper`
  with the recipient. Scripted and bot messages are never sent back to Takaro.
- **Kick and ban.** A kick does not set the game's five-minute rejoin block. The reason is shown in chat a few
  seconds before the player is removed. Bans use the server's own `Banned` list, so they work without Takaro
  and an unban works offline; reason and expiry are kept in `bans.json`, and the connector lifts a timed ban
  itself when it runs out.
- **Teleport.** Moves the character only, to the nearest free spot. A seated player leaves the seat; the ship
  stays where it is.
- **Items.** Codes are `Type/Subtype` (`Component/SteelPlate`). Ore and ingots are fractional in the game;
  `getPlayerInventory` rounds down, never to zero. What does not fit in the inventory is dropped at the player.
- **Progression.** One track per survival buff level, null when the world has survival buffs off.
- **Locations.** Planets and moons (centre and radius) and faction trade stations.
- **Map.** Not supported: planets are spheres and the world has no 2D map.
- **Kills.** The attacker is the holder of a hand weapon or tool, or whoever controls the ship or turret that
  fired. The game passes no attacker for some damage (for example a missile's direct hit on a character), so
  those kills and deaths have none.
- **Game Profile.** `game.profile` carries the game version and the icon, `assets/icon-256.png` (Steam
  library art of app 244850, at most 128 KiB), embedded in the DLL; `getGameIcon` serves it.

## A new Space Engineers build

The connector uses the game's public API, so a new build usually keeps working. Before a new target is added:
install the build, run the connector with a real client, and recheck at least join, chat, getPlayers,
teleport, giveItem, kick, ban and a kill. Then add `catalog/space-engineers/targets/windows-<buildid>.json`.
