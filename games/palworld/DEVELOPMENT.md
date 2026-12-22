# Palworld connector: development

The connector is the UE4SS mod `TakaroPalworld`, running inside `PalServer-Win64-Shipping-Cmd.exe`:

```
mod/TakaroPalworld/Scripts/    Lua: Takaro protocol, action router, events, and the game adapter
  takaro/game.lua              the only module that touches the game (UE4SS reflection)
  takaro/rest.lua              the server's own REST API (loopback), through the native HTTP client
  takaro/coverage.lua          one record per Takaro action and event; capabilities.json is generated from it
native/src/                    main.dll, a UE4SS C++ mod: the Takaro WebSocket (WinHTTP, TLS), a loopback HTTP
                               client for the REST API, and the Lua functions that expose both
native/ue4ss/                  UE4SS.def (the UE4SS.dll exports main.dll links against) and the required hook settings
native/check-imports.py        every UE4SS import of main.dll must be exported by the pinned UE4SS.dll
native/build.bat               local MSVC v143 build (main.dll + takaro-smoke.exe, a WebSocket smoke test)
native/tests/                  host tests (g++) for the platform-independent transport code
tests/                         Lua tests against a fake UE4SS, a fake REST API and a fake Takaro
scripts/build-release.sh       the release build, driven by catalog/palworld/targets/<target>.json
```

## Tests

```
LUA=lua5.4 tests/run.sh
CXX=g++ native/tests/run.sh
```

The tests cover the wire protocol (identify, request/response, reconnect, event resend), every action
with a stub game, the Palworld adapter against a fake engine and REST API, config handling and
`capabilities.json` drift. After changing `coverage.lua`, regenerate the registry:

```
LUA_PATH="mod/TakaroPalworld/Scripts/?.lua;;" lua5.4 scripts/gen-capabilities.lua > capabilities.json
```

## Where the data comes from

All Lua runs on the game thread (`LoopInGameThreadWithDelay(100)`); an idle tick costs about 15 µs.

- **Engine (UE4SS reflection):** chat (`PalPlayerController:EnterChat_Receive`), player deaths
  (`PalPlayerCharacter:OnDeadPlayer_Server`), kills (`PalUtility:DropItem_FromEnemyDeath`), location, teleport
  (`PalUtility:Teleport`), messages (`PalUtility:SendSystemToPlayerChat`, `PalGameStateInGame:BroadcastServerNotice`),
  inventory and give (`PalPlayerInventoryData`), the item and Pal catalogues with the game's own texts.
- **The server's REST API**, only for what the engine does not expose to UE4SS: the players' platform user ids
  (`steam_…`, `gdk_…`, `ps5_…`), IP and ping, kick, ban and unban on the game's ban list, save and shutdown.
  `main.dll` makes the calls on its own threads (`takaro_http_request` / `takaro_http_poll`) and only to
  `127.0.0.1` / `localhost`. PalServer prints a console line for every REST call, so the player list is read when
  the engine's set of players changes (checked once a second without REST), while a joining player loads, when
  Takaro asks and the last reading is stale, and once a minute.

Unreal names ignore case and read back in whichever spelling was loaded first, so a code can differ between two
starts of the same server. `Game:code_of` keeps the first spelling seen in `takaro-codes.txt`; everything sent to
Takaro uses it, and every lookup by code ignores case.

Takaro refuses to sell an item whose code is missing from the last `listItems`, before the connector is asked. So the
file can hold further spellings of a code, on the lines after the one in use, and items are listed under those too.
The first start after an upgrade (`TakaroRegistered.txt` without `takaro-codes.txt`) adds `OLD_ITEM_CODES`, the items
that 0.2.2 and older are known to have reported both ways. Pals cannot be sold and keep one spelling.

Hooks whose parameter is a struct can crash UE4SS on this game (`BroadcastChatMessage`, the `FPalDeadInfo`
death delegates on Pals); prefer functions with object or scalar parameters. The admin login line
(`/AdminPassword …`) arrives through the chat hook and is dropped before anything is sent or logged.

## Reconnect

The native transport (`native/src/transport_winhttp.cpp`, delay policy in `ReconnectPolicy`,
`native/src/transport.cpp`) treats a dropped session differently from a failing connect:

- A connection that was identified and stayed up for 5 s is retried 0.3 to 1.0 s after it ends (random).
- Only consecutive failures back off: 2 s doubling, each delay random between half and all of the step,
  capped at 60 s. The streak resets when a connection has been identified and stable for 5 s.
- An application ping goes out every 5 s; no frame from Takaro for 20 s closes the link as dead.
- Unacknowledged events stay queued in Lua and are resent after identify (`takaro/protocol.lua`).

## Release build

```
maintenance/bin/takaro-maint build --game palworld --target windows-27406539 --version 0.1.0-dev --out dist --toolchain container
```

`build-release.sh` runs the Lua tests and compiles `main.dll` with clang-cl and lld-link in the pinned
Debian image, against the MSVC CRT and Windows SDK that the pinned `xwin` downloads (checked against
the catalog's tree digest). It then checks the UE4SS imports and packages the zip: the pinned UE4SS
build with the required `[Hooks]` settings, `mods.txt` with only TakaroPalworld enabled, and the mod.

## UE4SS

The mainline UE4SS build `v3.0.1-1181-g83330635` (the same pinned zip as SCUM) loads on Palworld 1.0.5 (UE 5.1);
no Palworld fork of UE4SS is needed. The connector needs only `HookEngineTick` (its game-thread loop) and
`HookUObjectProcessEvent`, so the release turns every other engine hook off
(`native/ue4ss/UE4SS-settings.required.txt`).

## Protocol 1 and the map

The connector offers Takaro protocol versions `[0, 1]`. On version 1 it declares a Capability Manifest built from
the live-supported coverage entries plus the `map` capability. The map has two Dimensions (`takaro/map.lua`), both
`source: none` because the server ships no map art: `palpagos` (the main map) and `worldtree`. Their bounds are the
server's `DT_WorldMapUIData` rows (world cm); the in-game map draws world +X up and +Y to the right. A position is
in `worldtree` only inside the World Tree rectangle and north of the main map's top edge.

## A new Palworld build

The Lua side finds classes and functions by name, so a new build usually keeps working. Before a new
target is added: install the build, run the connector with a real client, and recheck at least join,
chat, getPlayers, teleport, giveItem, a kill, kick and ban. Then add
`catalog/palworld/targets/windows-<buildid>.json` with the new depot manifests and file hashes
(`takaro-maint steam pin --game palworld --target <id> --write`).
