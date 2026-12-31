# Arma 3 connector: development

The connector is one server mod, `@takaro`, loaded with `-serverMod=@takaro`. Two parts, both inside the server process:

```
addon/                 takaro_server.pbo: SQF, the only part that touches the game
  fn_preStart          at process start: sends items, entities and places from the loaded config, then "ready"
  fn_preInit           at every mission start: event handlers and the 2 s report
  fn_tick              who is connected, ping and position
  fn_request, fn_give  runs one request from the extension and answers in the same frame
  fn_killed, fn_weaponName, fn_watchDamage   deaths and kills
  fn_hookChat          non-global chat, see below
  fn_places, fn_survey places and the terrain survey for the map
extension/             takaro_x64.so / takaro_x64.dll: Rust, holds the Takaro WebSocket on its own threads
  abi.rs               the functions the game loads
  app.rs               wires everything together; from_game() is the one entry for calls from the addon
  game.rs              requests to the addon, matched with their answers
  client.rs            Takaro WebSocket client, protocol v0 and v1
  actions.rs, args.rs  one handler per Takaro action
  players.rs, bans.rs, catalog.rs, map.rs, logtail.rs, profile.rs, config.rs
tests/contract.rs      a fake Takaro (a real WebSocket server) and a fake game drive the real code
```

The addon calls `"takaro" callExtension "<command>|<json>"`; the extension calls back through the
`ExtensionCallback` mission event with `["<id>", args]` as JSON, and the addon answers with `res|<id>|ok|<json>` or
`res|<id>|err|<text>`. Arma prints numbers with six digits, so coordinates cross as strings.

## Build and test

```
scripts/test.sh                            # SQF check, unit and contract tests, both platform builds
scripts/build.sh <out-dir>                 # the same, output in <out-dir>/@takaro
scripts/build-release.sh <version> <out>   # takaro-arma3-<server build>-<version>.zip
```

Everything runs in the image of `Dockerfile.builder`; no game files are needed. The Linux library needs glibc 2.31.
Copy `@takaro` into the server folder to try a build. `takaro-maint deploy` unpacks it to `TakaroArma3Mod/@takaro`
instead; load that with `-serverMod=TakaroArma3Mod/@takaro`.

## Architecture notes

- **Why an extension.** SQF has no sockets. An extension is loaded by the game itself and gets calls on the game
  thread; all network, file and drawing work runs on the extension's own threads.
- **Identify before the mission.** Takaro reads the catalogue right after a new server registers. The config is
  loaded before any mission, so `preStart` sends it and only then the client starts. Player actions need a running
  mission and answer `game_error` without one; `persistent = 1` or `-autoInit` keeps a mission running.
- **Player identity.** `gameId` is the player UID, which is the SteamID64, also sent as `steamId` and
  `platformId steam:<id>`. Arma 3 gives scripts no player IP.
- **Server commands.** Kick, shutdown and `#` commands use `serverCommand` with `serverCommandPassword`, read from
  the server.cfg named by `-config=`. The password never reaches a log or Takaro.
- **Bans.** Arma's ban list has no expiry and no reason, so bans live in `bans.json` in the connector's data folder.
  The connector kicks a banned player as soon as they appear in the lobby. A `bans.json` that cannot be parsed is
  copied to `bans.unreadable-<hash>.json` and never overwritten; the bans that could be read stay in force, and
  listBans answers an error until that copy is restored or deleted (Takaro would otherwise forget the missing bans).
  Only an absent or null `expiresAt` is a permanent ban; anything that is not an ISO 8601 date is refused.
- **Chat.** On a dedicated server `HandleChatMessage` fires only for global chat. For the other channels the server
  sends each client a few lines that report that player's own messages back, with a token per client so nobody can
  speak for someone else. `RELAY_ALL_CHAT=false` turns this off. Side, command, group and vehicle chat is `team`;
  direct and custom channels are `global`.
- **Positions** are the game's own: x east, y north, z metres above sea level.
- **Give.** The item goes into the uniform, vest or backpack when it fits; the rest lies in a ground holder at the
  player.
- **Map.** The server has no map picture. On the first start of a world, `fn_survey` measures heights, trees, roads
  and buildings in short slices, a worker thread draws a 4096 px map, and the tiles stay in the data folder.
- **Progression.** Arma 3 has no levels or skills a player earns, so it is not declared.
- **Game Profile.** `game.profile` carries the game version and `assets/icon-256.png` (Steam library art of app
  107410), embedded in the library.

## A new Arma 3 build

Nothing is compiled against the game. Run the connector with a real client and recheck join, chat, player list,
teleport, give, kick, ban and a kill.
