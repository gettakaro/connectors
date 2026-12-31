# Takaro Voxel Turf Connector

A server mod plus a small relay program for Voxel Turf dedicated servers that
connect the server to Takaro. Players do not install anything.

## Install

You need: a Voxel Turf dedicated server (the "Voxel Turf Dedicated Server" tool, Steam app 526340) and a Takaro game server of type Generic with its registration token.

### 1. Download

From https://takaro.io/connectors/voxelturf, download `takaro-voxelturf-<build>-<version>.zip`.

### 2. Install

Stop the server and unzip the file into the server folder (where `vtserver.exe` is). You should end
up with:

```
<server>/mods/takaro/scripts/server_scripts.txt
<server>/mods/takaro/scripts/takaro/...
<server>/takaro-relay/takaro-voxelturf.exe
<server>/takaro-relay/TakaroConfig.txt.example
```

The mod runs inside the game. The relay holds the connection to Takaro, because the game's scripts
cannot open network connections themselves. Keep the relay running whenever the server runs, for
example from the same start script or a scheduled task.

To get server log lines in Takaro, start the server with `--outputToFile`.

### 3. Configure

Copy `takaro-relay/TakaroConfig.txt.example` to `takaro-relay/TakaroConfig.txt` and set at least:

```
REGISTRATION_TOKEN=<your registration token>
SERVER_NAME=My Voxel Turf Server
GAME_PORT=5728
```

`GAME_PORT` is the server's `--port` (5728 when you do not set one). Start `takaro-voxelturf.exe`.
The first time, it writes a shared secret into `mods/takaro/scripts/takaro_settings.lua`: start
(or restart) the Voxel Turf server after that. Restart the relay after every change to
`TakaroConfig.txt`.

| Setting | What it does |
|---|---|
| `CHAT_SENDER_NAME` | Name shown on Takaro messages in chat (default: `SERVER_NAME`) |
| `CONSOLE_ALLOWLIST` | Console commands Takaro may run |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down |
| `FORWARD_LOG` | `false` sends no server log lines to Takaro |

### 4. Check that it works

`takaro-relay/takaro-data/logs/takaro.log` shows `identified as game server <id>` and
`the game's takaro mod <version> is connected`, and the server shows as online in Takaro. A wrong
token shows `Takaro rejected identify` in the same log.

## What works, what doesn't

Checked on Voxel Turf 1.9.10 (Windows server), 2026-12-16. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | Steam ID; Voxel Turf does not give out player IPs |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | |
| Player levels and skills | ✅ | The character level |
| Item list | ✅ | Every item with its name |
| Entity list | ✅ | Bandit, CDF Officer, Civilian and Gangster |
| Locations | ❌ | |
| World map | ✅ | Drawn by the server, turned like the game's own map. A new world takes about 10 minutes with nobody online; new buildings show once a player has been near them |
| Send a message | ✅ | To everyone or to one player |
| Console commands | ✅ | Only commands in `CONSOLE_ALLOWLIST` |
| Kick | ✅ | The player sees the reason in chat |
| Ban and unban | ✅ | Timed and permanent; unban works offline |
| Ban list | ⚠️ | Bans made through Takaro only, not bans made in game |
| Give an item | ✅ | |
| Shop | ✅ | |
| Shut down the server | ✅ | Only with `ENABLE_DESTRUCTIVE_COMMANDS=true` |
| Player joined / left | ✅ | |
| Chat messages | ✅ | |
| Player death | ✅ | |
| Entity killed | ⚠️ | Kills with guns, with the weapon; kills by explosives or vehicles can be missed |
| Server log lines | ⚠️ | Only with `--outputToFile`; at most 60 lines a minute by default |
| Discord chat bridge | ✅ | |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | Back online by itself; chat from an outage is sent afterwards |

## Known issues

- Not tested on Linux yet; the zip does hold a Linux relay, `takaro-relay/takaro-voxelturf`. [Tell us](https://aka.takaro.io/discord) if you try it.
- A banned player who tries to join gets in for a moment and is then removed with the reason in
  chat; Voxel Turf's own ban list only takes bans from an in-game admin.
- After a kick or ban, the game shows the player "Connection to server has timed out"; the reason
  is the last line in their chat.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
