# Takaro Bellwright Connector

<!-- platform-only: Bellwright ships its dedicated server for Windows only -->
A UE4SS mod for the Bellwright dedicated server, which is Windows only. Players do not install anything.

## Install

You need: the Bellwright dedicated server (Windows) with file access to `Bellwright\Binaries\Win64` (the folder
with `BellwrightServer-Win64-Shipping.exe`), and a Takaro game server of type **Generic** with its registration
token.

### 1. Download

From https://takaro.io/connectors/bellwright, download `takaro-bellwright-windows-<build>-<version>.zip`, where
`<build>` is your server's Steam build. It includes the UE4SS mod loader, already set up.

### 2. Install

Stop the server. If you already use UE4SS, rename your `ue4ss` folder and `dwmapi.dll` first. Unzip into
`Bellwright\Binaries\Win64`:

```text
Bellwright\Binaries\Win64\dwmapi.dll
Bellwright\Binaries\Win64\ue4ss\Mods\TakaroBellwright\
```

### 3. Configure

Copy `ue4ss\Mods\TakaroBellwright\TakaroConfig.txt.example` to `TakaroConfig.txt`, set your token and start the
server:

```ini
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Bellwright server
```

| Optional setting | What it does |
|---|---|
| `COMMAND_ALLOWLIST` | Console commands Takaro may run, e.g. `say,players,save,status`. Empty = none. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down. |
| `SERVER_CHAT_NAME` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |

`save`, `status` and shutdown use the server's admin port: start the server with the environment variables
`MIST_ADMIN_PORT` and `MIST_ADMIN_SECRET` set. Nothing else needs them.

### 4. Check that it works

About a minute after the world has loaded, `ue4ss\Mods\TakaroBellwright\takaro.log` shows
`identified with Takaro as game server …` and the server shows as online in Takaro. With a wrong token,
`takaro.log` shows `Takaro rejected identify`.

**Upgrading:** stop the server and unzip the new release over `Bellwright\Binaries\Win64`. Keep
`TakaroConfig.txt` and `TakaroIdentity.txt`.

## What works, what doesn't

Checked on Bellwright Steam build 27321486, 2026-12-14. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects; events from an outage are sent afterwards. |
| Player list | ✅ | Steam ids and ping. |
| Player location | ✅ | |
| Teleport | ✅ | A spot inside rock or a wall is refused. |
| Player inventory | ✅ | Bag and worn gear. |
| Player levels and skills | ❌ | Not read yet. |
| Item list | ✅ | |
| Entity list | ✅ | Animals and creatures; human NPCs have no fixed type. |
| Locations | ❌ | Bellwright has no named places. |
| World map | ⚠️ | Player positions only; no map picture is sent. Upload one in Takaro if you want a background. |
| Send a message | ✅ | To everyone or one player, as a chat line. |
| Console commands | ⚠️ | Only the connector's commands: say, broadcast, players, save, status. |
| Kick | ✅ | The player sees the reason. |
| Ban and unban | ✅ | Timed and permanent; kept over restarts. Unban works while the player is offline. |
| Ban list | ⚠️ | Bans made through Takaro. |
| Give an item | ✅ | Into the bag; a full bag is reported. Not while the player is dead. |
| Shop | ✅ | |
| Shut down the server | ✅ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true` and the admin port; saves first. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Global and local chat. |
| Player death | ✅ | With the place of death. |
| Entity killed | ✅ | With the weapon in hand. |
| Server log lines | ❌ | Not sent. |
| Discord chat bridge | ✅ | Use `chatBridgeNoEcho`. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | |

## Known issues

- After a Bellwright update, wait for a connector release for the new game build.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
