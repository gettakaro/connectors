# Takaro SCP: Secret Laboratory Connector

A plain LabAPI plugin for the dedicated server that connects the server to Takaro by itself. Players
do not install anything.

## Install

You need: an SCP: Secret Laboratory dedicated server (Steam app 996560) and a
Takaro game server of type Generic with its registration token.

### 1. Download

From https://takaro.io/connectors/scpsl, download `takaro-scpsl-<target>-<version>.zip` for your
server build.

### 2. Install

Stop the server and unzip the file into the server's `LabAPI` folder
(`~/.config/SCP Secret Laboratory/LabAPI` on Linux). You should end up with:

```
LabAPI/plugins/global/Takaro.ScpSl.dll
LabAPI/dependencies/global/Newtonsoft.Json.dll
LabAPI/configs/global/Takaro/TakaroConfig.txt.example
```

### 3. Configure

Copy `TakaroConfig.txt.example` to `TakaroConfig.txt` in the same folder. For one server of
several, use `LabAPI/configs/<port>/Takaro/TakaroConfig.txt` instead. Set at least:

```
REGISTRATION_TOKEN=<your registration token>
SERVER_NAME=My SCP:SL Server
```

Start the server. Restart it after every change to the file.

| Setting | What it does |
|---|---|
| `CHAT_SENDER_NAME` | Name shown in front of Takaro messages |
| `MESSAGE_SECONDS` | How long a Takaro message stays on screen |
| `CONSOLE_ALLOWLIST` | Console and Remote Admin commands Takaro may run |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down |

### 4. Check that it works

`Takaro/Logs/takaro.log` next to the config shows `identified as game server <id>` and the server
shows as online in Takaro. A wrong token shows `Takaro rejected identify` in the same log.

## What works, what doesn't

Checked on SCP: Secret Laboratory 14.2.9 (Linux server), 2026-12-22. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | Steam ID, IP and ping |
| Player location | ✅ | |
| Teleport | ✅ | Only while the player is alive; refused where there is no ground |
| Player inventory | ✅ | Items and ammo |
| Player levels and skills | ❌ | The game has none |
| Item list | ✅ | Every item with its English name |
| Entity list | ✅ | Every playable role |
| Locations | ✅ | A spot in each room of the current round; a new round moves the rooms |
| World map | ❌ | A new facility is generated every round |
| Send a message | ✅ | Shown as an on-screen hint and in the player console |
| Console commands | ✅ | Only commands in `CONSOLE_ALLOWLIST` |
| Kick | ✅ | The player sees the reason |
| Ban and unban | ✅ | Uses the game's own ban list; unban works offline |
| Ban list | ✅ | |
| Give an item | ✅ | Dropped at the player's feet when the inventory is full; refused while the player is dead |
| Shop | ✅ | |
| Shut down the server | ✅ | Only with `ENABLE_DESTRUCTIVE_COMMANDS=true`; LocalAdmin starts it again, so it acts as a restart |
| Player joined / left | ✅ | |
| Chat messages | ⚠️ | The game has no text chat; players type `.chat <message>` (or `.c`) in the console |
| Player death | ✅ | |
| Entity killed | ✅ | Kills of server-controlled dummy players |
| Server log lines | ⚠️ | At most 60 lines a minute by default |
| Discord chat bridge | ⚠️ | Carries `.chat` messages |
| Modules | ⚠️ | Players type a command in the console after `.chat`, prefix included |

## Known issues

- Not tested on Windows yet. [Tell us](https://aka.takaro.io/discord) if you try it. It is the same download, even though the file name says `linux`.
- SCP:SL has no text chat, so players use the console (`~`) to talk to Takaro.
- Items and teleports do not carry over to the next round.
- After decontamination, Light Containment rooms are deadly, as in the game.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
