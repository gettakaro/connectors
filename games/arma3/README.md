# Takaro Arma 3 Connector

A server mod for Arma 3 dedicated servers on Linux and Windows that connects the server to Takaro
by itself, without BattlEye RCon or an extra program. Players do not install anything.

## Install

You need: a 64-bit Arma 3 dedicated server (Steam app 233780) whose start parameters you can
change, and a Takaro game server of type Generic with its registration token.

### 1. Download

From https://takaro.io/connectors/arma3, download `takaro-arma3-25600558-<version>.zip`. The same file
works on Linux and Windows.

### 2. Install

Stop the server and unzip the file into the server folder. You should end up with:

```
<server>/@takaro/addons/takaro_server.pbo
<server>/@takaro/takaro_x64.so
<server>/@takaro/takaro_x64.dll
<server>/@takaro/TakaroConfig.txt.example
```

Add this to the start parameters. Use `-serverMod`, not `-mod`:

```
-serverMod=@takaro
```

In your `server.cfg`, set a password for server commands. Kick, ban and shutdown need it:

```
serverCommandPassword = "<a long password>";
```

### 3. Configure

Copy `TakaroConfig.txt.example` to `<profiles>/Takaro/TakaroConfig.txt`. `<profiles>` is the
folder after `-profiles=` in your start parameters; if there is none, add for example
`-profiles=profiles`. Set at least:

```
REGISTRATION_TOKEN=<your registration token>
SERVER_NAME=My Arma 3 Server
```

Start the server. Restart it after every change to the file.

| Setting | What it does |
|---|---|
| `CHAT_SENDER_NAME` | Name shown on Takaro messages in chat (default: `SERVER_NAME`) |
| `RELAY_ALL_CHAT` | `false` sends only global chat to Takaro |
| `CONSOLE_ALLOWLIST` | Console commands Takaro may run |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down |

### 4. Check that it works

`<profiles>/Takaro/logs/takaro.log` shows `identified as game server <id>` and the server shows as
online in Takaro. A wrong token shows `Takaro rejected identify` in the same log.

## What works, what doesn't

Checked on Arma 3 2.22 (Linux and Windows server), 2026-12-08. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | Steam ID and ping; Arma 3 does not give out player IPs |
| Player location | ✅ | |
| Teleport | ✅ | A player in a vehicle gets out first |
| Player inventory | ✅ | |
| Item list | ✅ | Every item with its name |
| Entity list | ✅ | Soldiers, animals and vehicles |
| Locations | ✅ | The map's named places |
| World map | ✅ | Drawn by the connector the first time a map is played; takes a few minutes |
| Send a message | ✅ | To everyone or to one player |
| Console commands | ✅ | Only commands in `CONSOLE_ALLOWLIST` |
| Kick | ✅ | The player sees the reason |
| Ban and unban | ✅ | Timed and permanent; unban works offline |
| Ban list | ⚠️ | Bans made through Takaro only, not the server's `ban.txt` |
| Give an item | ✅ | What does not fit lies at the player's feet, and the player is told |
| Shop | ✅ | |
| Shut down the server | ✅ | Only with `ENABLE_DESTRUCTIVE_COMMANDS=true` |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Global and direct chat as global; side, command, group and vehicle chat as team |
| Player death | ✅ | |
| Entity killed | ✅ | Soldiers, animals and vehicles, with the weapon |
| Server log lines | ⚠️ | At most 60 lines a minute by default; see Known issues for Linux |
| Discord chat bridge | ✅ | |
| Modules | ✅ | |
| Player progression | ❌ | Arma 3 has no levels or skills |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | Back online by itself; chat and kills from an outage are sent afterwards |

## Known issues

- The map and all player actions need a running mission. To have one without players, set
  `persistent = 1;` in `server.cfg` and start the server with `-autoInit`.
- On Linux, server log lines reach Takaro only when the server's output goes to a file, for example
  `./arma3server_x64 ... >> server.log 2>&1`.
- After a kick or an unban, Arma 3 itself can make the player wait about two minutes before they can
  join again. `kickTimeout[]` in `server.cfg` sets that time.
- If `bans.json` in the connector's data folder cannot be read, the connector keeps a copy named
  `bans.unreadable-<...>.json` and Takaro's ban list sync stops with an error. Stop the server, add the bans from
  the copy back to `bans.json`, delete the copy and start the server.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
