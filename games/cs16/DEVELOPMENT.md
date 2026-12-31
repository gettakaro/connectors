# Counter-Strike 1.6 connector: development

One 32-bit Metamod plugin, `takaro_mm_i386.so` / `takaro_mm.dll`, with two parts linked together:

```
module/                C++, the only part that touches the game
  abi.h                the engine's and Metamod's binary interface, as far as it is used
  plugin.cpp           hooks, reports to the core, requests from the core
  rehlds.cpp           reads console output through the ReHLDS API, when the server has it
  json.h               builds the reports
  exports.def, .map    the five functions Metamod looks for; nothing else is exported
core/                  Rust, holds the Takaro WebSocket on its own threads
  ffi.rs               the border between the two (declared for C++ in module/core.h)
  app.rs               wires everything together; from_game() is the one entry for reports
  game.rs              requests to the plugin, matched with their answers
  client.rs            Takaro WebSocket client, protocol v0 and v1
  actions.rs, args.rs  one handler per Takaro action
  players.rs, bans.rs, deliveries.rs, catalog.rs, places.rs, map.rs, profile.rs, config.rs
core/tests/contract.rs a fake Takaro (a real WebSocket server) and a fake game drive the real core
```

## Build and test

```
scripts/test.sh                            # unit and contract tests, both platform builds
scripts/build.sh <out-dir>                 # the same, output in <out-dir>/addons/takaro
scripts/build-release.sh <version> <out>   # takaro-cs16-<server build>-<version>.zip
```

Everything runs in the image of `Dockerfile.builder`; no game files or SDK are needed. The Linux library needs glibc 2.31.

## Architecture notes

- **Why one library.** GoldSrc plugins are native code in the server process, so the plugin can hold the connection
  itself. The game part is C++ because the engine interface has variadic functions and C++ objects; everything that
  does not touch the game is Rust. No AMX Mod X module, so servers without it work too.
- **Threads.** The game thread only moves data: reports go in as JSON, requests wait in a queue that `StartFrame` polls
  (one atomic read when it is empty). Network, files and drawing run on the core's threads. The library is never
  unloaded, because those threads run in it.
- **Map changes.** Players stay connected while the server loads the next map, so the plugin keeps them listed for up to
  two minutes until they are in the game again. Events and identity carry on.
- **Player identity.** `gameId` is the SteamID64, computed from `STEAM_x:Y:Z`, also sent as `steamId` and
  `platformId steam:<id>`. Players without such an id (bots, HLTV, LAN) are left out.
- **Chat.** A line counts when the game shows it (`SayText`) or when another plugin took it as a command; a line the game
  drops because it came too fast is not sent.
- **HUD messages.** Money, ammo, helmet and defuse kit have no place in the shared entity data. The plugin reads them from
  the messages the game sends to the player's HUD.
- **Money.** Giving money writes the game's own field in the player object (115 ints in on Windows, 120 on Linux). The
  field is used only while it holds what the game's own HUD messages show; other plugins may change it in between.
- **Giving.** The plugin creates the game's item entity and lets the player touch it, as a pickup. The game removes such an
  item within a second when the player cannot take it, so what does not fit waits in `deliveries.json` and is tried again
  every second.
- **Console.** A command runs between two marker commands of the plugin, at the point where the server runs its command
  queue. Running it inside a frame would let `changelevel` free the map under the game.
- **Bans.** The game's ban list has no reason and no end date, so bans live in `bans.json`. A banned player is refused in
  `ClientConnect`, with the reason. A file that cannot be read in full is copied to `bans.json.unreadable` (a number is
  added when that name holds other bytes), and `listBans` answers an error while such a copy exists: Takaro deletes its
  own record of a ban that a list leaves out.
- **Account.** `players.json` notes which Takaro account (URL, identity and registration token, as a short hash) its
  online flags and positions belong to. After a change of any of them, players left online by a crash are not reported
  as leaving the new account.
- **Map.** `overviews/<map>.txt` and its picture are what the spectator view uses. The picture is turned north-up (the
  file says whether it lies on its side) and cut into tiles.
- **Stack alignment.** The engine calls plugins with a stack aligned to 4 bytes, so the C++ part is built to realign it
  before it calls anything else.
- **Servers without ReHLDS.** Valve's builds 8684 and 10211 garble the game library's path when the file name ends in
  `_i386.so`, with any Metamod. The plugin's own file is loaded by Metamod and may keep that name.
