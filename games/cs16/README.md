# Takaro Counter-Strike 1.6 Connector

A Metamod plugin that connects a Counter-Strike 1.6 dedicated server to Takaro. Tested on Linux and
Windows servers. Players do not install anything.

## Install

You need: a Counter-Strike 1.6 dedicated server with [Metamod-R](https://github.com/rehlds/Metamod-R/releases),
and a Takaro game server of type **Generic** with its registration token.
[ReHLDS](https://github.com/rehlds/ReHLDS/releases) is recommended: without it Takaro cannot read the output of
console commands. AMX Mod X is not needed and may run next to it.

On Linux without ReHLDS, Valve's engine cannot load a file called `metamod_i386.so`. Rename it to `metamod.so` and use
that name in the `gamedll_linux` line of `cstrike/liblist.gam`.

### 1. Download

From https://takaro.io/connectors/cs16, download `takaro-cs16-<build>-<version>.zip`. The same zip serves Linux and
Windows servers.

### 2. Install

Stop the server and unzip into the server's `cstrike/` folder. It adds:

```text
cstrike/addons/takaro/takaro_mm_i386.so        (Linux)
cstrike/addons/takaro/takaro_mm.dll            (Windows)
cstrike/addons/takaro/TakaroConfig.txt.example
```

Add one line to `cstrike/addons/metamod/plugins.ini`:

```text
linux addons/takaro/takaro_mm_i386.so
win32 addons/takaro/takaro_mm.dll
```

(the `linux` line on Linux, the `win32` line on Windows; both may stay).

### 3. Configure

Copy `TakaroConfig.txt.example` to `TakaroConfig.txt` in the same folder, fill in the first two settings and start the
server:

```text
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Counter-Strike Server
```

| Optional setting | What it does |
|---|---|
| `IDENTITY_TOKEN` | Unique name that identifies this server. Empty = made from `SERVER_NAME`. Keep it unchanged afterwards. |
| `CHAT_SENDER_NAME` | Sender name on messages from Takaro. Empty = `SERVER_NAME`. |
| `CONSOLE_ALLOWLIST` | Server commands Takaro may run, separated by commas. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro stop the server. |
| `FORWARD_LOG` | `false` stops sending the game's log lines to Takaro. |

### 4. Check that it works

`cstrike/addons/takaro/logs/takaro.log` shows `identified` and the server shows as online in Takaro. A wrong registration
token shows up there as an error from Takaro.

**Upgrading:** stop the server and unzip the new release over `cstrike/`; your `TakaroConfig.txt` stays.

## What works, what doesn't

Checked on ReHLDS 3.15 (Linux and Windows), 2026-12-20. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | SteamID64, ping and IP address. |
| Player location | ✅ | Live on the Takaro map. |
| Teleport | ✅ | Refuses a spot inside a wall. |
| Player inventory | ✅ | Weapons, grenades, ammo, armor, defuse kit and money. |
| Player levels and skills | ❌ | Counter-Strike 1.6 has no player level. |
| Item list | ✅ | Weapons, grenades, ammo, armor, defuse kit and money. |
| Entity list | ✅ | Terrorist and Counter-Terrorist bots and hostages. |
| Locations | ✅ | Team spawns, bomb sites, hostages and rescue zones. |
| World map | ✅ | Maps that come with an overview picture, such as every official map. |
| Send a message | ✅ | To everyone or one player. |
| Console commands | ⚠️ | Allowlisted commands only; their output needs ReHLDS. |
| Kick | ✅ | |
| Ban and unban | ✅ | Timed and permanent. |
| Ban list | ✅ | Bans made in Takaro. |
| Give an item | ✅ | What a player cannot carry yet is handed over as soon as there is room. |
| Shop | ✅ | |
| Shut down the server | ⚠️ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true`. |
| Player joined / left | ✅ | A map change is not a new visit. |
| Chat messages | ✅ | Public and team chat. |
| Player death | ✅ | |
| Entity killed | ✅ | Bot and hostage kills. |
| Server log lines | ⚠️ | Takaro does not keep them. |
| Discord chat bridge | ✅ | Both ways. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | Events wait while Takaro cannot be reached. |

## Known issues

- A player carries one main gun and one pistol. A gun given for a full place waits until the player drops the old one;
  anything given to a dead player waits for the next round.
- Money stops at 16000, the game's own limit. The rest waits.
- Bots, HLTV and players without a SteamID are not shown in Takaro.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
