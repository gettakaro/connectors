# Takaro V Rising Connector

A BepInEx plugin for the V Rising dedicated server that connects the server to Takaro by itself.
Players do not install anything.

## Install

You need: a V Rising dedicated server (Steam app 1829350; V Rising has no Linux server build, so
on Linux run the Windows server under Wine, which is what we test; not tested on Windows itself yet,
[tell us](https://aka.takaro.io/discord) if you try it) with
[BepInExPack V Rising](https://thunderstore.io/c/v-rising/p/BepInEx/BepInExPack_V_Rising/) installed, and a
Takaro game server of type Generic with its registration token.

### 1. Download

From https://takaro.io/connectors/vrising, download `takaro-vrising-windows-27503232-<version>.zip`.

### 2. Install

Stop the server and unzip the file into the server's `BepInEx/plugins` folder. You should end up with:

```
<server>/BepInEx/plugins/TakaroVRising/TakaroVRising.dll
<server>/BepInEx/plugins/TakaroVRising/TakaroVRising.Newtonsoft.dll
<server>/BepInEx/plugins/TakaroVRising/TakaroConfig.txt.example
```

On Linux under Wine, start the server with `WINEDLLOVERRIDES="winhttp=n,b"` so BepInEx loads.

### 3. Configure

Copy `TakaroConfig.txt.example` to `TakaroConfig.txt` in the same folder and set at least:

```
REGISTRATION_TOKEN=<your registration token>
SERVER_NAME=My V Rising Server
```

Start the server. Restart it after every change to the file.

| Setting | What it does |
|---|---|
| `CHAT_SENDER_NAME` | Name shown on Takaro messages in chat (default: `Takaro`) |
| `CONSOLE_ALLOWLIST` | Connector console commands Takaro may run |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down |

### 4. Check that it works

`BepInEx/plugins/TakaroVRising/Logs/takaro.log` shows `identified as game server <id>` once the world
has loaded, and the server shows as online in Takaro. A wrong token shows `Takaro rejected identify` in
the same log.

## What works, what doesn't

Checked on V Rising 1.1.16.0 (Windows server under Wine on Linux, BepInExPack V Rising 1.733.2), 2026-12-22.
✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | Steam ID |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | Inventory, bag and equipped gear |
| Item list | ✅ | Every item, with names made from the game's item ids (the server has no translations) |
| Entity list | ✅ | Creatures and V Blood bosses, named the same way |
| Locations | ❌ | The game has no named places a server plugin can list |
| World map | ❌ | |
| Send a message | ✅ | To everyone or to one player |
| Console commands | ⚠️ | The server has no console a plugin can drive; the connector offers `help`, `players`, `say`, `version`, `bans` and `nearby` |
| Kick | ✅ | |
| Ban and unban | ✅ | Uses the game's own ban list; timed and permanent; unban works offline |
| Ban list | ✅ | |
| Give an item | ✅ | |
| Shop | ✅ | |
| Shut down the server | ✅ | Saves the world first; only with `ENABLE_DESTRUCTIVE_COMMANDS=true` |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Local and region chat count as global |
| Player death | ✅ | When the vampire dies, not when it is downed |
| Entity killed | ✅ | Creatures killed by a player, with the weapon held |
| Server log lines | ❌ | |
| Discord chat bridge | ✅ | |
| Modules | ✅ | |
| Player progression | ✅ | Gear Level as the game shows it, and V Blood bosses defeated |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | Back online by itself after a server restart or a lost connection |

## Known issues

- A player who joins for the first time shows up in Takaro once they have named their vampire.
- A banned player sees the game's own ban message with a placeholder date. The expiry set in Takaro is
  what counts: the connector keeps it and lifts the ban when it ends.
- A player's Epic Online Services id is only known when the server is listed on EOS (`ListOnEOS` in
  `ServerHostSettings.json`); the Steam ID is always sent.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
