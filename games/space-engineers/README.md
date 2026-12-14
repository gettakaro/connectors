# Takaro Space Engineers Connector

A server plugin for the Space Engineers dedicated server (Windows). The stock dedicated server
loads it and it connects to Takaro by itself: no Torch, no extra program. Players do not install
anything.

## Install

You need: a Space Engineers dedicated server (Steam app 298740) on Windows, access to its data
folder (the folder that holds `SpaceEngineers-Dedicated.cfg`), and a Takaro game server of type
Generic with its registration token.

### 1. Download

From https://takaro.io/connectors/space-engineers, download
`takaro-space-engineers-windows-<build>-<version>.zip`, where `<build>` is the Steam build of your
dedicated server.

### 2. Install

Stop the server. Unzip the file into the server's data folder. It creates a `Takaro` folder:

```
<data folder>\Takaro\Takaro.SpaceEngineers.dll
<data folder>\Takaro\TakaroConfig.txt.example
```

Open `<data folder>\SpaceEngineers-Dedicated.cfg` and list the plugin under `<Plugins>`, with its
full path:

```xml
<Plugins>
  <string>C:\SEData\Takaro\Takaro.SpaceEngineers.dll</string>
</Plugins>
```

Use the full path: the server resolves a relative path against the folder it was started from.
In the Dedicated Server Configurator you can add the same file on the **Plugins** tab instead.

### 3. Configure

Copy `TakaroConfig.txt.example` to `TakaroConfig.txt` in the same `Takaro` folder and fill in at
least:

```
REGISTRATION_TOKEN=<your registration token>
SERVER_NAME=My Space Engineers Server
```

Start the server. A change to `TakaroConfig.txt` needs a server restart.

| Setting | What it does |
|---|---|
| `CHAT_SENDER_NAME` | Name shown on messages Takaro sends to players. Empty: `SERVER_NAME`. |
| `CHAT_COLOR` | Colour of those messages, `#RRGGBB`. |
| `CONSOLE_ALLOWLIST` | Commands Takaro may run. `help` lists them. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down. Off by default. |
| `FORWARD_LOG` / `LOG_LINES_PER_MINUTE` | Send server log lines to Takaro, and how many per minute at most. |

### 4. Check that it works

`<data folder>\Takaro\Logs\takaro.log` shows `identified as game server <id>`, and the server
shows as online in Takaro. A wrong token shows up in the same log as an identify error from Takaro.

**Upgrading:** stop the server, unzip the new version over the old one, and start the server.
`TakaroConfig.txt` and `identity.txt` (the server's identity in Takaro) are kept.

## What works, what doesn't

Checked on dedicated server 1.211.019 (Steam build 26815074), 2026-12-11 and 2026-12-14. ✅ works, ⚠️ works with
a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects by itself and sends events that happened while Takaro was unreachable. |
| Player list | ✅ | Steam ID, name, IP and ping. |
| Player location | ✅ | |
| Teleport | ✅ | The player lands on the nearest free spot. Takaro sends world coordinates; a point in mid-air above a planet means a fall. |
| Player inventory | ✅ | The character's inventory. Ore and ingot amounts are rounded down to whole numbers. |
| Player levels and skills | ✅ | One track per survival buff (welding speed, maximum health, ...). Empty when the world has survival buffs off. |
| Item list | ✅ | Every item with its in-game name, mod items included. |
| Entity list | ✅ | Creatures and combat bots. |
| Locations | ✅ | Planets and moons (centre and radius) and the factions' trade stations. |
| World map | ❌ | The game has no 2D map. |
| Send a message | ✅ | To everyone or to one player. |
| Console commands | ✅ | The dedicated server has no command console, so the connector has its own commands (`help` lists them), limited by `CONSOLE_ALLOWLIST`. |
| Kick | ✅ | |
| Ban and unban | ✅ | Uses the server's own ban list. Timed bans are lifted when they expire. Unban works while the player is offline. |
| Ban list | ✅ | With reason and expiry. |
| Give an item | ✅ | The player needs a body in the world: a give while they are dead or on the respawn screen fails with a clear error. |
| Shop | ✅ | |
| Shut down the server | ✅ | Off until `ENABLE_DESTRUCTIVE_COMMANDS=true`. The world is saved first. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Global, faction (as team) and private (as whisper) chat. |
| Player death | ✅ | With position. The killer is named when it is a player (not checked live: that needs two players). |
| Entity killed | ⚠️ | Creature kills by a player's weapon, with the creature and weapon name. A direct rocket hit is not reported: the game does not record who fired it. |
| Server log lines | ✅ | Without the periodic statistics, limited per minute. |
| Discord chat bridge | ✅ | |
| Modules | ✅ | |

## Known issues

- A plugin makes the server run in Experimental Mode. When players first join, the game asks them
  to accept Experimental Mode once; worlds and saves are not affected otherwise.
- Tested on Windows. On Linux under Wine the server starts and connects to Takaro, but players
  could not join it.
- Started with `-console`, the dedicated server waits for a key press after it stops, also without
  this plugin. A server manager that restarts it automatically has to end the process.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
