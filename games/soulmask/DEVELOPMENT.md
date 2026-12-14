# Soulmask connector: development

The connector is the UE4SS mod `TakaroSoulmask`, running inside the Windows dedicated server
(`WSServer-Win64-Shipping.exe`):

```
mod/TakaroSoulmask/Scripts/    Lua: Takaro protocol, action router, events, and the game adapter
  takaro/game.lua              the only module that touches the game (UE4SS reflection)
  takaro/coverage.lua          one record per Takaro action and event; capabilities.json is generated from it
native/src/                    main.dll, a UE4SS C++ mod: the Takaro WebSocket (WinHTTP, TLS), the client for the
                               server's echo console (console.cpp) and the Lua functions that expose them
native/ue4ss/                  UE4SS.def (the UE4SS.dll exports main.dll links against), the required hook settings
                               and MemberVariableLayout.ini
native/check-imports.py        every UE4SS import of main.dll must be exported by the pinned UE4SS.dll
native/build.bat               local MSVC v143 build (main.dll + takaro-smoke.exe, a WebSocket smoke test)
native/tests/                  host tests (g++) for the platform-independent transport and console code
tests/                         Lua tests against a fake UE4SS world and a fake Takaro
scripts/build-release.sh       the release build, driven by catalog/soulmask/targets/<target>.json
```

## Tests

```
LUA=lua5.4 tests/run.sh
CXX=g++ native/tests/run.sh
```

The tests cover the wire protocol (identify, request/response, reconnect, event resend), every action
with a stub game, the Soulmask adapter against a fake engine, config handling and `capabilities.json` drift.
After changing `coverage.lua`, regenerate the registry:

```
LUA_PATH="mod/TakaroSoulmask/Scripts/?.lua;;" lua5.4 scripts/gen-capabilities.lua > capabilities.json
```

A release build (a version without a `-suffix`) also fails when a live-supported entry does not name its live run.

## Where the data comes from

All Lua runs on the game thread (`LoopInGameThreadWithDelay(100)`); the catalogue build at start keeps to 3 ms
per tick.

- **Players:** every `HPlayerState` with a controller. The account (SteamID64 for a Steam copy, the EOS product
  user id for an Epic copy) comes from `HBlueprintUtils:GetAccountFromPlayerState`, the name from
  `PlayerState.PlayerName`. Checked once a second; a join is announced once the character exists.
- **The server console object:** the game mode's `ServerRCON` (a `ServerSupervise`) carries the game's admin
  console functions. The connector calls them in-process, so neither the RCON nor the echo port has to be on:
  `GotoPostion` (teleport), `CreateItemForPlayer` (give), `Update_ServerPermissionList` /
  `Set_ServerPermissionEnable` (ban list 1 = blocked accounts), `SaveWorld`, `SaveAndExit`. These functions print
  their output to a console connection only, so the connector reads results from the engine instead (the
  inventory after a give, the player set after a kick).
- **Messages:** `HBlueprintUtils:SendChatToXiTong` (everyone) and `SendChatToXiTongToPlayer` (one player), the
  system channel with its own sender-name field.
- **Kick:** the game's blocked-account list for a moment. The server drops a blocked player at once (and saves the
  character as on a normal leave); the connector lifts the block as soon as the player is gone. The block is stored
  with the bans (kind `kick`, left out of listBans) so a restart in between still lifts it.
  `HCheatManager:KickPlayer` has no effect when a mod calls it.
- **Inventory:** the character's bag, equipment and shortcut bar (`GetBagComponet(0, 1, 2)`), `GetAllDaoJu` (item
  class, `Amount`).
- **Catalogues:** Blueprint classes derived from `HDaoJuBase` (items, named by the default object's `Name`) and
  `HCharacterBase` (creatures and NPCs, `MoRenMingZi`). Items marked `IsSpecialTestDaoJu` are left out.
- **Events:** `RegisterHook` on the `HPlayerController` chat server RPCs (`SendWorldChatMessage`,
  `SendFuJinChatMessage`, `SendGongHuiChatMessage`, `SendZuRenChatMessage`).
- **Deaths and kills:** a player's death is the death flag `HCharacterBase.SiWang` of their character going up,
  polled every 250 ms (the server raises it from C++ and from a Blueprint-generated delegate handler, which no hook
  sees reliably). A kill is `HCharacterBase:K2_OnBeforeOutOfHealthOnServer(DamageInstigator, DamageCauser, ...)` on
  a creature, which its Blueprint overrides, so the server calls it through ProcessEvent. Lua cannot hook a
  Blueprint function here (see below), so `main.dll` watches UE4SS's C++ ProcessEvent callback for it
  (`native/src/events_watch.h`): one 8-byte name compare per call, path names recorded only on a match. The same
  watch records `OnHandleDamageOnServer` on the online players' characters only, which names the attacker of a
  player's death.

**Hook only native functions.** A hook on a Blueprint function needs UE4SS's script-VM hooks
(`HookProcessInternal`, `HookProcessLocalScriptFunction`), and those crash this engine build, so the release
turns them off (`native/ue4ss/UE4SS-settings.required.txt`).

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
maintenance/bin/takaro-maint build --game soulmask --target windows-27311046 --version 0.1.0-dev --out dist --toolchain container
```

`build-release.sh` runs the Lua tests and compiles `main.dll` with clang-cl and lld-link in the pinned
Debian image, against the MSVC CRT and Windows SDK that the pinned `xwin` downloads (checked against
the catalog's tree digest). It then checks the UE4SS imports and packages the zip: the pinned UE4SS
release with the required `[Hooks]` settings, `MemberVariableLayout.ini`, `mods.txt` with only TakaroSoulmask
enabled, and the mod.

## UE4SS

UE4SS v4.0.0 loads on the Soulmask server (UE 4.27). The server is a Stats build, so each `FUObjectItem` is
0x20 bytes. UE4SS adds 8 bytes to the item size it is given when Stats is on, so the shipped
`ue4ss/MemberVariableLayout.ini` keeps the stock `UEP_TotalSize = 0x18`. UE4SS's own Stats detection finds Stats
on some starts and not on others, so `UE4SS-settings.ini` pins `DebugBuild = false` and `Stats = true`. With 0x20 there, UE4SS steps 0x28
through the object array and the server crashes while UE4SS starts (checked by reading the live array).
The connector needs only `HookEngineTick` (its game-thread loop) and `HookUObjectProcessEvent`;
every other engine hook is off.

## Saving the world

`save` sends `SaveWorld 1` to the server's own echo console (`127.0.0.1:<-EchoPort>`, no login on loopback) from a
worker thread in `native/src/console.cpp`, and answers with the console's confirmation line. Called directly on
the console object, `SaveWorld(1)` crashes the server (it prints to a console connection that is not there) and
`SaveWorld(0)` only saves in memory. A server started without `-EchoPort` refuses `save`.

## Protocol 1 and the map

The connector offers Takaro protocol versions `[0, 1]`. On version 1 it declares a Capability Manifest built from
the live-supported coverage entries plus the `map` capability: one Dimension (`takaro/map.lua`), `source: none`,
whose bounds are the world's map rectangle (`HWorldSettings.MapSize`, logged at world load as
`world map size: …`).

## A new Soulmask build

The Lua side finds classes and functions by name, so a new build usually keeps working. Before a new
target is added: install the build, run the connector with a real client, and recheck at least join,
chat, getPlayers, teleport, giveItem, a kill, kick and ban. Then add
`catalog/soulmask/targets/windows-<buildid>.json` with the new depot manifests and file hashes
(`takaro-maint steam pin --game soulmask --target <id> --write`).
