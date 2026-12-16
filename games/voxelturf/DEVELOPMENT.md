# Voxel Turf connector: development

Two parts. The game's server scripts are sandboxed Lua with no sockets, so a small program next to the server holds
the Takaro WebSocket and talks to the mod over the game's own external API.

```
mod/takaro/scripts/          the server mod, loaded after the game's own scripts
  server_scripts.txt         load order
  takaro_settings.lua        the shared secret, written by the relay on its first start
  takaro/json.lua            JSON for plain Lua 5.1
  takaro/link.lua            the relay link: numbered, acknowledged parts over UDP
  takaro/game.lua            one function per request (players, inventory, give, teleport, kick, unban, items, ...)
  takaro/main.lua            hooks: chat (processCommand), shots (GunItem_OnUseCommon), the 0.25 s scan for
                             joins, leaves, deaths and mob kills, the map sampler
relay/                       takaro-voxelturf(.exe), Rust
  link.rs                    the mirror of link.lua
  client.rs                  Takaro WebSocket client, protocol v1, outbox for outages
  app.rs                     wires everything together; messages from the game become Takaro events
  actions.rs, args.rs        one handler per Takaro action
  map.rs                     the world picture and its tiles
  players.rs, bans.rs, logtail.rs, profile.rs, config.rs
tests/run.lua                the mod against a fake game API (LuaJIT)
```

A message is `<command>|<payload>`; the mod answers requests with `res|<id>|ok|<json>` or `res|<id>|err|<text>`.
Events from the mod: `join`, `leave`, `players` (every 5 s), `chat`, `death`, `kill`, `hello`, `map` (one chunk's
colours).

## Build and test

```
scripts/test.sh                            # Lua tests, relay unit tests, the build
scripts/build.sh <out-dir>                 # the same, output in <out-dir>
scripts/build-release.sh <version> <out>   # takaro-voxelturf-<server build>-<version>.zip
```

Everything runs in the image of `Dockerfile.builder`; no game files are needed.

## Notes

- The game identifies players by their 32-bit Steam account id. The relay sends SteamID64
  (76561197960265728 + account id) as `gameId`, `steamId` and `platformId`.
- Kills are decided at the shot: the mod wraps `GunItem_OnUseCommon`, remembers who hit whom, and reports a mob
  kill when the hit leaves it dead or it disappears within 5 s of a hit. The game removes dead mobs in the same tick,
  so counting mobs alone misses kills.
- The game's ban list (`NetworkHandler:banPlayer`) refuses bans from anyone without a higher rank, so bans live in
  the relay's `takaro-data/bans.json`; a banned player is removed at every join until the ban ends, and Takaro hears
  nothing of the attempt.
- The game's chat font has no glyphs past Latin-1; `game.plain` writes arrows, dashes and curly quotes as ASCII.
- The server runs with strict Lua: an error in a mod stops the server, so every entry point runs under `pcall`.
- The map comes from the game itself: `Chunk:sampleMinimapTextures()` gives the minimap colour of every column
  and `Chunk:sampleHeight()` the height for the relief. Chunks unload when nobody is near, so while the server is
  empty the mod asks for the next undrawn chunk with `ChunkContainer:requestPreloadSingle` (a 1024 x 1024 world
  takes about 10 minutes). With players online it only redraws loaded chunks, every 10 minutes at most. The relay
  keeps the picture in `takaro-data/map/` and cuts the tiles. The game's own map has z to the right and x up; the
  tiles and the declared axes follow it.
