# Takaro Unturned Connector

A plain Unturned module for the dedicated server that connects the server to Takaro by itself.
It needs no RocketMod, OpenMod or other plugin framework. Players do not install anything.

## Install

You need: an Unturned dedicated server (Steam app 1110390) and a Takaro game server of type
Generic with its registration token.

### 1. Download

From https://takaro.io/connectors/unturned, download `takaro-unturned-<target>-<version>.zip`
for your server build.

### 2. Install

Stop the server and unzip the file into the server's `Modules` folder. You should end up with:

```
<server>/Modules/Takaro/Takaro.module
<server>/Modules/Takaro/Bin/Takaro.Unturned.dll
<server>/Modules/Takaro/TakaroConfig.txt.example
```

### 3. Configure

Copy `TakaroConfig.txt.example` to `<server>/Servers/<ServerId>/Takaro/TakaroConfig.txt`.
`<ServerId>` is the name after `+InternetServer/` or `+LanServer/` in your start command. Set
at least:

```
REGISTRATION_TOKEN=<your registration token>
SERVER_NAME=My Unturned Server
```

Start the server. Restart it after every change to the file.

| Setting | What it does |
|---|---|
| `CHAT_SENDER_NAME` | Name shown on Takaro messages in chat (default: `SERVER_NAME`) |
| `CHAT_COLOR` | Colour of Takaro messages, `#RRGGBB` |
| `CONSOLE_ALLOWLIST` | Console commands Takaro may run |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down |

### 4. Check that it works

`Servers/<ServerId>/Takaro/Logs/takaro.log` shows `identified as game server <id>` and the
server shows as online in Takaro. A wrong token shows `Takaro rejected identify` in the same log.

## What works, what doesn't

Checked on Unturned 3.26.3.16 (Linux server), 2026-12-03. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | Steam ID, IP and ping |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | Backpack, pockets, hands and worn clothing |
| Item list | ✅ | Every item with its English name |
| Entity list | ✅ | Zombies and animals |
| Locations | ✅ | The map's named places |
| World map | ✅ | The in-game map picture |
| Send a message | ✅ | To everyone or to one player |
| Console commands | ✅ | Only commands in `CONSOLE_ALLOWLIST` |
| Kick | ✅ | The player sees the reason |
| Ban and unban | ✅ | Uses the game's own ban list; timed and permanent; unban works offline |
| Ban list | ✅ | |
| Give an item | ✅ | Dropped at the player's feet when the inventory is full; refused while the player is dead |
| Shop | ✅ | |
| Shut down the server | ✅ | Only with `ENABLE_DESTRUCTIVE_COMMANDS=true` |
| Player joined / left | ✅ | |
| Chat messages | ✅ | World and area chat as global, group chat as team |
| Player death | ✅ | |
| Entity killed | ✅ | Zombies and animals, with the weapon held |
| Server log lines | ⚠️ | At most 60 lines a minute by default |
| Discord chat bridge | ✅ | |
| Modules | ✅ | |
| Player progression | ✅ | One level per skill; the game has no overall level |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | Back online by itself after a server restart |

## Known issues

- Not tested on Windows yet. [Tell us](https://aka.takaro.io/discord) if you try it. It is the same download, even though the file name says `linux`.
- `slay` is not in the default console allowlist, because in Unturned it also bans the player
  permanently.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
