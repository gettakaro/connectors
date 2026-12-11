# Takaro Soulmask Connector

A UE4SS mod that runs inside the **Windows** Soulmask dedicated server and connects it to Takaro.
Players do not install anything.

## Install

You need: the **Windows** Soulmask dedicated server with file access to `WS\Binaries\Win64` (the
folder with `WSServer-Win64-Shipping.exe`), and a Takaro game server of type **Generic** with its
registration token.

### 1. Download

From https://takaro.io/connectors/soulmask, download
`takaro-soulmask-windows-<build>-<version>.zip`, where `<build>` is your server's Steam build. It
includes the UE4SS mod loader, already set up.

### 2. Install

Stop the server. If you already use UE4SS, rename your `ue4ss` folder and `dwmapi.dll` first.
Unzip into `WS\Binaries\Win64`:

```text
WS\Binaries\Win64\dwmapi.dll
WS\Binaries\Win64\ue4ss\Mods\TakaroSoulmask\
```

### 3. Configure

Copy `ue4ss\Mods\TakaroSoulmask\TakaroConfig.txt.example` to `TakaroConfig.txt`, set your token
and start the server:

```ini
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Soulmask server
```

| Optional setting | What it does |
|---|---|
| `COMMAND_ALLOWLIST` | Console commands Takaro may run, e.g. `say,players,save`. Empty = none. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down. |
| `SERVER_CHAT_NAME` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |

### 4. Check that it works

A few minutes after start (once the world has loaded), `ue4ss\Mods\TakaroSoulmask\takaro.log` shows
`identified with Takaro as game server …` and the server shows as online in Takaro. With a wrong token,
`takaro.log` shows `Takaro rejected identify`.

**Upgrading:** stop the server and unzip the new release over `WS\Binaries\Win64`. Keep
`TakaroConfig.txt` and `TakaroIdentity.txt`.

## What works, what doesn't

Checked on Soulmask Steam build 27311046, 2026-12-11. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects; events from an outage are sent afterwards. |
| Player list | ✅ | Steam ids and ping. |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | |
| Player levels and skills | ✅ | The character level. |
| Item list | ✅ | |
| Entity list | ✅ | Creatures and NPCs. |
| Locations | ❌ | Soulmask has no named places. |
| World map | ⚠️ | Player positions only; no map picture is sent. Upload one in Takaro if you want a background. |
| Send a message | ✅ | To everyone or one player, as a system chat line. |
| Console commands | ⚠️ | Only the connector's commands: say, broadcast, players, save. `save` needs the server started with `-EchoPort=<port>` (the default start script sets it). |
| Kick | ✅ | The player can rejoin right away. |
| Ban and unban | ✅ | Timed and permanent; a timed ban ends by itself. Unban works while the player is offline. |
| Ban list | ⚠️ | Bans made through Takaro; bans typed in the game console are not listed. |
| Give an item | ✅ | Up to 9999 per give; not while the player is dead. |
| Shop | ✅ | |
| Shut down the server | ✅ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true`; saves first. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | World chat. |
| Player death | ✅ | With the place of death. |
| Entity killed | ✅ | With the weapon in hand. |
| Server log lines | ❌ | Not sent. |
| Discord chat bridge | ✅ | Use `chatBridgeNoEcho`. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | |

## Known issues

- Tested on the Windows server; the release is a Windows build.
- After a Soulmask update, wait for a connector release for the new game build.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
