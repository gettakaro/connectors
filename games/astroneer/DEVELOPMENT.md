# Astroneer connector: development

The connector is the UE4SS mod `TakaroAstroneer`, running inside the Astroneer Dedicated Server
(`AstroServer-Win64-Shipping.exe`):

```
mod/TakaroAstroneer/Scripts/   Lua: Takaro protocol, action router, events, and the game adapter
  takaro/game.lua              the only module that touches the game (UE4SS reflection)
  takaro/coverage.lua          one record per Takaro action and event; capabilities.json is generated from it
native/src/                    main.dll, a UE4SS C++ mod: the Takaro WebSocket (WinHTTP, TLS) and a few Lua functions
native/ue4ss/                  UE4SS.def (the UE4SS.dll exports main.dll links against) and the required hook settings
native/check-imports.py        every UE4SS import of main.dll must be exported by the pinned UE4SS.dll
native/build.bat               local MSVC v143 build (main.dll + takaro-smoke.exe, a WebSocket smoke test)
native/tests/                  host tests (g++) for the platform-independent transport code
tests/                         Lua tests against a fake UE4SS and a fake Takaro
scripts/build-release.sh       the release build, driven by catalog/astroneer/targets/<target>.json
```

## Tests

```
LUA=lua5.4 tests/run.sh
CXX=g++ native/tests/run.sh
```

The tests cover the wire protocol (identify, request/response, reconnect, event resend), every action
against a fake Astroneer world, config handling and `capabilities.json` drift. After changing
`coverage.lua`, regenerate the registry:

```
LUA_PATH="mod/TakaroAstroneer/Scripts/?.lua;;" lua5.4 scripts/gen-capabilities.lua > capabilities.json
```

## What the adapter uses

| Takaro | Astroneer |
| --- | --- |
| player identity | The server's own player registry, read through its admin console (`DSListPlayers`, port `ConsolePort`, off the game thread). `PlayerGuid` (a decimal 64-bit number that stays the same across renames, reconnects and restarts) is the `gameId`; `platformId` is `astroneer:<guid>`. A Steam player also carries `steamId`: the engine net id of the player state (`UniqueId`), read by main.dll. |
| kick | The reason as an on-screen notification, then `DSKickPlayerGuid` over the console; answers once the player has left. |
| ban, unban | `DSSetPlayerCategoryForPlayerName "<name>" Blacklisted` (`Unlisted` to lift) over the console, confirmed by the next `DSListPlayers`. The game refuses a `Blacklisted` player at join by itself. Reason and expiry live in `takaro-bans.json`; a timed ban is lifted by the connector. The server owner cannot be banned. |
| sendMessage | `AstroPlayerController:ClientEnqueueNotification`: Astroneer has no text chat, so messages are on-screen notifications. |
| items | every `ItemType` class with a display name and a `PickupActor`; giveItem spawns each unit into a free backpack slot (`SpawnItemTypeInSlot`), and units that do not fit are released next to the player (`ReleaseItem`). |
| location, teleport | the pawn's `K2_GetActorLocation`; teleport through the controller's `ClientSetLocation` (the client owns its movement), confirmed by the server's read-back. |
| events | a 1 s poll of the player controllers (connect, disconnect) and of the character's `Dying` flag (death). |
| console | connector commands: `listplayers`, `save`, `setcategory`, `denyunlisted`, `help`. |
| shutdown | the game mode's save, then Ctrl+C to the server's own console (the engine's normal exit); a server still running 90 s later is ended. The game's `DSServerShutdown` does not stop the dedicated server. |

## Reconnect

The native transport (`native/src/transport_winhttp.cpp`, delay policy in `ReconnectPolicy`,
`native/src/transport.cpp`) treats a dropped session differently from a failing connect:

- A connection that was identified and stayed up for 5 s is retried 0.3 to 1.0 s after it ends (random),
  so a cut mid-session is back before Takaro notices.
- Only consecutive failures back off: 2 s doubling, each delay random between half and all of the step,
  capped at 60 s.
- An application ping goes out every 5 s; no frame from Takaro for 20 s closes the link as dead and
  takes the fast retry.
- Unacknowledged events stay queued in Lua and are resent after identify (`takaro/protocol.lua`).

## Release build

```
maintenance/bin/takaro-maint build --game astroneer --target windows-26592664 --version 0.1.0-dev --out dist --toolchain container
```

`build-release.sh` runs the Lua tests and compiles `main.dll` with clang-cl and lld-link in the pinned
Debian image, against the MSVC CRT and Windows SDK that the pinned `xwin` downloads (checked against
the catalog's tree digest). It then checks the UE4SS imports and packages the zip: the pinned UE4SS
build with the required `[Hooks]` settings, `mods.txt` with only TakaroAstroneer enabled, and the mod.

## UE4SS hooks

The connector needs only `HookEngineTick` (its game-thread loop) and `HookUObjectProcessEvent`, so the
release turns every other hook and the UE4SS consoles off (`native/ue4ss/UE4SS-settings.required.txt`).
The UE4SS build is pinned by sha256 and bundled, downloaded from UE4SS's `experimental` release.

## Protocol 1

The connector offers Takaro protocol versions `[0, 1]` (`takaro/protocol.lua`, `takaro/v1.lua`). On version 1 it
declares a Capability Manifest built from the live-supported coverage entries plus `game.profile`, answers errors
as `{ code, message }` and sends events with `streamId` and `seq` until Takaro's `eventAck` confirms them.
No map is declared: Astroneer's worlds are planets, there is no flat map. `TAKARO_PROTOCOL=0` keeps version 0.

## A new Astroneer build

The Lua side finds classes and functions by name, so a new build usually keeps working. Before a new
target is added: install the build, run the connector with a real client, and recheck at least join,
getPlayers, sendMessage, teleport, giveItem, kick and ban. Then add
`catalog/astroneer/targets/windows-<buildid>.json` with the new depot manifests and file hashes.
