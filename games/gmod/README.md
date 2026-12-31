# Takaro Garry's Mod Connector

A server addon that connects a Garry's Mod dedicated server to Takaro. Works on Windows and Linux.
Players do not install anything.

## Install

You need: a Garry's Mod dedicated server you can upload files to, and a Takaro game server of type
**Generic** with its registration token.

### 1. Download

From https://takaro.io/connectors/gmod, download the zip for your server's system:

- Windows: `takaro-gmod-windows-<build>-<version>.zip`
- Linux: `takaro-gmod-linux-<build>-<version>.zip`

### 2. Install

Stop the server and unzip into the server's `garrysmod/` folder. It adds:

```text
garrysmod/addons/takaro/
garrysmod/lua/bin/gmsv_gwsockets_*.dll
garrysmod/lua/bin/gmsv_enginespew_*.dll
```

The `.dll` names are right on Linux too.

### 3. Configure

Start the server once. The connector then writes `garrysmod/data/takaro/config.txt`. Put your token in
it and restart the server:

```text
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Garry's Mod server
```

| Optional setting | What it does |
|---|---|
| `CHAT_SENDER_NAME`, `CHAT_COLOR` | Name and colour in front of messages from Takaro. |
| `CONSOLE_ALLOWLIST` | Console commands Takaro may run (default `status,users,say,maps,changelevel`). |
| `LOG_LINES_PER_MINUTE` | Most console lines sent to Takaro per minute (default `60`). |
| `INCLUDE_BOTS` | `true` lists bots as players. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro stop the server. |

### 4. Check that it works

The server console shows `[Takaro] identified as game server ...` and the server shows as online in
Takaro. With a wrong token it shows `[Takaro] Takaro rejected identify`.

**Upgrading:** stop the server and unzip the new release over `garrysmod/`. Your settings in
`data/takaro/` stay.

## What works, what doesn't

Checked on Garry's Mod 2026.04.29 (Steam build 27128718) on Linux and Windows, 2026-12-08. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | Steam id, IP and ping. |
| Player location | ✅ | |
| Teleport | ✅ | On the current map, while alive. |
| Player inventory | ✅ | Weapons, and ammo outside their magazines. |
| Player levels and skills | ❌ | Garry's Mod has none; game modes keep their own. |
| Item list | ✅ | Weapons, ammo and entities, also from addons. |
| Entity list | ✅ | NPCs, also from addons. |
| Locations | ✅ | Spawns, goals and named places of the map. |
| World map | ⚠️ | Drawn by the connector; a new map takes a few minutes the first time. |
| Send a message | ✅ | To everyone or one player. |
| Console commands | ⚠️ | Allowlisted commands only; the game blocks some, such as `lua_run`. |
| Kick | ✅ | |
| Ban and unban | ✅ | Timed or permanent, with the reason shown on join. |
| Ban list | ⚠️ | Bans made by admin mods such as ULX are not included. |
| Give an item | ✅ | Entities such as a health kit appear in front of the player. |
| Shop | ✅ | |
| Shut down the server | ⚠️ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true`. Your host or start script decides whether it starts again. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | |
| Player death | ✅ | |
| Entity killed | ✅ | NPCs killed by a player. |
| Server log lines | ✅ | |
| Discord chat bridge | ✅ | Both ways. |
| Modules | ✅ | |

## Known issues

- With `sv_lan 1`, players have no Steam id and Takaro does not see them.
- Another addon that hides a chat line (such as its own `!command`) can also hide it from Takaro.
- Every map change reconnects the server to Takaro, which takes a few seconds. Events are kept.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
