# Garry's Mod connector: development

A server Lua addon inside the Garry's Mod dedicated server (srcds). GMod Lua has no WebSocket and
cannot see the engine's console output, so the release zip carries two third-party server modules
(MIT): [GWSockets](https://github.com/FredyH/GWSockets) for the outbound `wss://` connection and
[enginespew](https://github.com/Metastruct/gm_enginespew) for console output. The addon holds the
Takaro connection itself: no sidecar, no inbound port, no RCON.

## Layout

| Path (`mod/addons/takaro/lua/`) | What it is |
|---|---|
| `autorun/server/takaro.lua` | Start-up: loads the modules, wires the parts together, owns `data/takaro`. |
| `autorun/client/takaro_chat.lua` | Shows a Takaro chat line in colour. The server sends it to players like any addon's client code. |
| `takaro/game.lua` | The only file that calls the game: hooks in, engine calls out. |
| `takaro/protocol.lua` | The Takaro connection: identify, heartbeat, reconnect, answers, event stream (v0 and v1). |
| `takaro/actions.lua` | Every Takaro action, against the host functions of `game.lua`. |
| `takaro/events.lua`, `players.lua`, `bans.lua` | Event payloads, player records, the ban list. |
| `takaro/catalog.lua` | Item and entity lists with the game's English names. |
| `takaro/map.lua` | Draws the world map and encodes its PNG tiles. |
| `takaro/json.lua`, `time.lua`, `config.lua`, `profile.lua`, `loader.lua` | Helpers. |

`capabilities.json` says what each action and event does. `tests/run.lua` fails when it and the code disagree.

## Things to know

- **A map change throws the Lua state away.** On `ShutDown` the connector saves the event stream
  (stream id, sequence, unconfirmed events) and who is online, and the next state goes on from there.
  Players carried over get no second `player-connected`. After a crash a new stream starts, because the
  saved sequence would be too old.
- **An empty server stops Lua timers** (hibernation) and with them the connection, so the connector
  sets `sv_hibernate_think 1`.
- **`include` runs a file on every call.** Shared values such as `json.null` need `TakaroInclude`
  (`loader.lua`), which loads each file once.
- **Takaro sends `testReachability` before its identify answer.** It has to be answered.
- **The map** is a grid of traces straight down, coloured by surface material. It costs about a minute
  of work, spread out (at most 1 ms a tick while somebody plays), and is kept in `data/takaro/maps/`.
- **An address that does not answer** (IPv6 on a host where it is broken) holds up GWSockets until the system gives up
  on it, before it tries the next one. `Protocol.connectTimeout` grows with each failure so that IPv4 gets its turn.
- **GWSockets** checks GitHub for a newer version when it loads and then repeats a notice. The loader
  suppresses that one timer; the pinned version is the tested one.
- **Shutdown** kicks everybody and then runs `_restart`, which ends the process. Lua may not run `quit`, and
  `engine.CloseServer` prints its line but does not stop the server (build 27128718, Linux and Windows).
- **The default server is a 32-bit program:** `string.format("%d")` and `os.date` stop at 32 bits. Use `%.0f` and
  `time.format` for anything that can be later than 2038. Takaro sends a permanent ban as one that ends centuries from now.
- **Ammo limits:** `gmod_maxammo` above 0 replaces the limit of every ammo type.
- Everything runs on the game thread: GMod Lua has no other.

## Build and test

```bash
games/gmod/scripts/test.sh                                              # unit tests under LuaJIT, in docker
games/gmod/scripts/build-release.sh 0.1.0 dist --target linux-27128718
games/gmod/scripts/build-release.sh 0.1.0 dist --target windows-27128718
# or through the maintenance tool, as CI does:
maintenance/bin/takaro-maint build --game gmod --target linux-27128718 --version 0.1.0 --out dist --toolchain container
```

Nothing is compiled. The modules and their licences are pinned by SHA-256 in
`catalog/gmod/targets/`. The zip has the 32-bit and the 64-bit module, for the default and the
`x86-64` branch of the server.

`DEBUG=true` writes every message to and from Takaro to `data/takaro/log.txt` (tokens removed).
`TAKARO_WS_URL` in the config points the connector at another Takaro. `takaro_status` in the server
console shows the state of the connection.
