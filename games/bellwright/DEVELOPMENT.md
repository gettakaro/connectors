# Bellwright connector: development

The connector is the UE4SS mod `TakaroBellwright`, running inside the Windows dedicated server
(`BellwrightServer-Win64-Shipping.exe`, Unreal Engine 5):

```
mod/TakaroBellwright/Scripts/    Lua: Takaro protocol, action router, events, and the game adapter
  takaro/game.lua              the only module that touches the game (UE4SS reflection)
  takaro/coverage.lua          one record per Takaro action and event; capabilities.json is generated from it
native/src/                    main.dll, a UE4SS C++ mod: the Takaro WebSocket (WinHTTP, TLS), the client for the
                               server's admin port (admin.cpp), the ProcessEvent watch (events_watch.cpp) and the
                               Lua functions that expose them
native/ue4ss/                  UE4SS.def (the UE4SS.dll exports main.dll links against) and the required hook settings
native/check-imports.py        every UE4SS import of main.dll must be exported by the pinned UE4SS.dll
native/build.bat               local MSVC v143 build (main.dll + takaro-smoke.exe, a WebSocket smoke test)
native/tests/                  host tests (g++) for the platform-independent transport, admin and watch code
tests/                         Lua tests against a fake UE4SS world and a fake Takaro
scripts/build-release.sh       the release build, driven by catalog/bellwright/targets/<target>.json
```

## Tests

```
LUA=lua5.4 tests/run.sh
CXX=g++ native/tests/run.sh
```

The tests cover the wire protocol (identify, request/response, reconnect, event resend), every action
with a stub game, the Bellwright adapter against a fake engine, config handling and `capabilities.json` drift.
After changing `coverage.lua`, regenerate the registry:

```
LUA_PATH="mod/TakaroBellwright/Scripts/?.lua;;" lua5.4 scripts/gen-capabilities.lua > capabilities.json
```

A release build (a version without a `-suffix`) also fails when a live-supported entry does not name its live run.

## Where the data comes from

All Lua runs on the game thread (`LoopInGameThreadWithDelay(100)`); the catalogue build at start keeps to 3 ms
per tick. The map keeps loading after the game mode exists (two long game-thread stalls, and the item and creature
classes are replaced), so the catalogue starts only after 10 s without a stall, and a catalogue without creatures
reads the creature classes again every 30 s. The Takaro connection waits for the catalogue (at most 2 minutes once
the server is registered), so the first item sync is never empty.

- **Players:** every `MistOasisPlayerState` in the game state's `PlayerArray` with `bOnline` and a player controller.
  The SteamID64 is `PlayerState.SavedNetworkAddress` (the server runs in Steam mode), the name `GetPlayerName()`,
  the ping `GetPingInMilliseconds()`. Checked once a second; a join is announced once the character exists.
- **Messages:** `MistPlayerMessengerComponent:ClientAddTextChatMessage(Global, { Name = sender }, text)` on each
  recipient's controller (all online players for a broadcast).
- **Teleport and location:** `K2_TeleportTo` and `K2_GetActorLocation` on the player's character. The client owns
  its movement: `K2_TeleportTo` alone moves only the server copy and the client snaps back, so the connector then
  calls `ClientTeleport(position, rotation)` on the same character. `K2_TeleportTo` returns false for a spot inside
  geometry; that is refused.
- **Inventory:** the character's bag (`InventoryContainerComponent.Slots`), the equipment container and the worn
  gear (`EquipmentComponent:GetItemForSlot(0..19)`, one item each): each item's template class and count, named from
  the catalogue. The equipment container is normally empty; worn weapons and clothes are only in the slots.
- **Give:** `MistCharacter:AddItemOfClass(class, amount, bag)`. The class is looked up by its full object path and
  its default object must be a `MistItemTemplate`: tech-tree entries share item names, and handing the game one of
  those is not safe. The bag is read before and after; nothing added, or fewer than asked
  (the bag is a no-stack container with a fixed number of slots), is a failure that says how many arrived.
- **Catalogues:** Blueprint classes derived from `MistItemTemplate` (items, `Name` and `Description` of the default
  object) and `MistCharacter` (creatures with a `Name`; human NPCs get their names per spawn and are not listed).
- **Kick:** a chat line with the reason first (the game itself shows the player only "connection lost"), then
  `MistOasisPlayerController:ServerKickPlayer(PlayerState)` 1.5 s later. The answer waits until the player is gone.
- **Bans:** the game has no ban list a mod can drive, so the connector keeps its own (`takaro-bans.json`, SteamID64,
  reason, expiry). A banned player is kicked on join without a player-connected or player-disconnected event; timed
  bans end by themselves. A ban file that cannot be read is copied aside (`takaro-bans.json.unreadable-<time>`) and
  left alone: ban, unban and listBans answer an error until it is fixed and the server restarted. A ban or unban that
  cannot be saved answers an error. Only an absent or null `expiresAt` is a permanent ban; other values must be real
  ISO 8601 dates (offsets honoured, Takaro's year 3021 included), and a date already past applies nothing.
- **Chat:** `RegisterHook` on the native server RPC `MistPlayerMessengerComponent:ServerTextChat`.
- **Player deaths:** the character's `State` becoming `Dead` (4), polled every 250 ms. Lua hooks on the death
  delegates and client RPCs do not fire on this server. The attacker is the player behind `LastHitInfo.DamageSource`
  (another player only; no attacker for falls and creatures).
- **Kills:** `MistCharacter:ReceiveStateChanged(PrevState, NewState)` is a Blueprint event the server calls through
  ProcessEvent. `main.dll` watches UE4SS's C++ ProcessEvent callback for it (`native/src/events_watch.h`): one 8-byte
  name compare per call and a one-byte filter on `NewState == Dead`; path names are recorded only on a match. Lua
  then reads the creature's `LastHitInfo` (or `KillInstigator`) for the player and the item in their hand for the
  weapon.

## The admin port

`save`, `status` and `shutdown` go to the server's own loopback admin port: a TCP line protocol the server opens
when it is started with the environment variables `MIST_ADMIN_PORT` and `MIST_ADMIN_SECRET`. `main.dll` reads the
same two variables from its own process, so nothing extra is configured: a worker thread (`native/src/admin.cpp`)
connects to `127.0.0.1:<port>`, sends `{"secret": ...}`, waits for the hello line, sends
`{"id": n, "cmd": "saveworld" | "status" | "shutdown"}` and hands the answer line back to Lua. Without the
variables these commands are refused with a reason; everything else still works.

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
maintenance/bin/takaro-maint build --game bellwright --target windows-27321486 --version 0.1.0-dev --out dist --toolchain container
```

`build-release.sh` runs the Lua tests and compiles `main.dll` with clang-cl and lld-link in the pinned
Debian image, against the MSVC CRT and Windows SDK that the pinned `xwin` downloads (checked against
the catalog's tree digest). It then checks the UE4SS imports and packages the zip: the pinned UE4SS
release with the required `[Hooks]` settings, `mods.txt` with only TakaroBellwright enabled, and the mod.

## UE4SS

UE4SS v4.0.0 loads on the Bellwright server (UE 5.7) without layout overrides. The connector needs only
`HookEngineTick` (its game-thread loop) and `HookUObjectProcessEvent`; every other engine hook is off, since
each costs game-thread time on every call it wraps.

## Protocol 1 and the map

The connector offers Takaro protocol versions `[0, 1]`. On version 1 it declares a Capability Manifest built from
the live-supported coverage entries plus the `map` capability: one Dimension (`takaro/map.lua`), `source: none`,
bounded by the Karvenia landscape.

## A new Bellwright build

The Lua side finds classes and functions by name, so a new build usually keeps working. Before a new
target is added: install the build, run the connector with a real client, and recheck at least join,
chat, getPlayers, teleport, giveItem, a kill, kick and ban. Then add
`catalog/bellwright/targets/windows-<buildid>.json` with the new depot manifests and file hashes
(`takaro-maint steam pin --game bellwright --target <id> --write`).
