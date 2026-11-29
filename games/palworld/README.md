# Takaro Palworld Connector

A UE4SS mod that runs inside the **Windows** Palworld dedicated server and connects it to Takaro.
Players do not install anything.

## Install

You need: a Palworld dedicated server on **Windows** with file access to `Pal\Binaries\Win64`
(the folder with `PalServer-Win64-Shipping-Cmd.exe`), the server's REST API switched on, and a
Takaro game server of type **Generic** with its registration token.

### 1. Download

From https://takaro.io/connectors/palworld, download
`takaro-palworld-windows-<build>-<version>.zip`, where `<build>` is your server's Steam build. It
includes the UE4SS mod loader, already set up.

### 2. Install

Stop the server. If you already use UE4SS, rename your `ue4ss` folder and `dwmapi.dll` first.
Unzip into `Pal\Binaries\Win64`:

```text
Pal\Binaries\Win64\dwmapi.dll
Pal\Binaries\Win64\ue4ss\Mods\TakaroPalworld\
```

In `Pal\Saved\Config\WindowsServer\PalWorldSettings.ini`, set `RESTAPIEnabled=True` and an
`AdminPassword`. The connector reads the REST port and password from that file and only calls the
API on the same machine; the REST port does not need to be open to the internet.

### 3. Configure

Copy `ue4ss\Mods\TakaroPalworld\TakaroConfig.txt.example` to `TakaroConfig.txt`, set your token
and start the server:

```ini
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Palworld server
```

| Optional setting | What it does |
|---|---|
| `COMMAND_ALLOWLIST` | Console commands Takaro may run, e.g. `announce,broadcast,players,save`. Empty = none. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down. |
| `SERVER_CHAT_NAME` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |

For a map background, export the client textures `T_WorldMap` and `T_TreeMap` (for example with
FModel) and upload them in Takaro for **Palpagos Islands** and **World Tree** with the bounds left
empty.

### 4. Check that it works

About a minute after start, `ue4ss\Mods\TakaroPalworld\takaro.log` shows
`identified with Takaro as game server …` and the server shows as online in Takaro. If the REST
API is off or the password is wrong, `takaro.log` says so and the server shows as not reachable.

**Upgrading:** stop the server and unzip the new release over `Pal\Binaries\Win64`. Keep
`TakaroConfig.txt` and `TakaroIdentity.txt`.

## What works, what doesn't

Checked on Palworld v1.0.5.102999 (Steam build 25247047), 2026-11-29. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects; events from an outage are sent afterwards. |
| Player list | ✅ | Steam, Xbox and PlayStation ids, IP and ping. |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | Items, key items, weapons, armour and food. |
| Player level | ✅ | The character level. |
| Item list | ✅ | |
| Entity list | ✅ | Every Pal, with Alpha and other boss variants. |
| Locations | ❌ | Palworld has no named places. |
| World map | ✅ | After the one-time map upload. |
| Send a message | ✅ | To everyone or one player, as a system chat line. |
| Console commands | ⚠️ | Only allowed commands: announce, broadcast, players, info, metrics, settings, save. |
| Kick | ✅ | The kicked player sees "connection lost"; the game shows no reason. |
| Ban and unban | ✅ | Timed and permanent, also offline. |
| Ban list | ✅ | |
| Give an item | ✅ | Up to 9999 per give; not while the player is dead. |
| Shop | ✅ | |
| Shut down the server | ✅ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true`; saves first. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Global, say and guild. The admin login line is never sent. |
| Player death | ✅ | |
| Entity killed | ✅ | With the weapon in hand, or the partner Pal's name. |
| Server log lines | ❌ | The server writes its log only to its console. |
| Discord chat bridge | ✅ | Use `chatBridgeNoEcho`. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | |

## Known issues

- Windows servers only: UE4SS does not run on the Linux dedicated server.
- After a Palworld update, wait for a connector release for the new game build.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
