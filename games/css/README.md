# Takaro Counter-Strike: Source Connector

A SourceMod plugin with two small extensions that connects a Counter-Strike: Source dedicated server to
Takaro. Players do not install anything.

## Install

You need: a Counter-Strike: Source dedicated server with
[MetaMod:Source 1.12](https://www.sourcemm.net/downloads.php?branch=stable) and
[SourceMod 1.13](https://www.sourcemod.net/downloads.php?branch=dev), and a Takaro game server of
type **Generic** with its registration token.

### 1. Download

From https://takaro.io/connectors/css, download the zip for your server's system:

- Linux: `takaro-css-linux-<build>-<version>.zip`
- Windows: `takaro-css-windows-<build>-<version>.zip`

### 2. Install

Stop the server and unzip into the server's `cstrike/` folder. It adds:

```text
cstrike/addons/sourcemod/plugins/takaro_css.smx
cstrike/addons/sourcemod/extensions/   (websocket and json extensions)
cstrike/cfg/sourcemod/takaro_css.cfg
```

### 3. Configure

Edit `cstrike/cfg/sourcemod/takaro_css.cfg` and start the server:

```text
takaro_css_registration_token "your-registration-token-here"
takaro_css_identity_token "my-css-1"
takaro_css_server_name "My CS:S server"
```

The identity token is any unique name for this server; keep it unchanged afterwards. Do not start
the server with `-insecure`: players then have no SteamID and cannot be banned.

| Optional setting | What it does |
|---|---|
| `takaro_css_command_allowlist_exact` | Console commands Takaro may run, separated by `;` (default `status`). |
| `takaro_css_command_allowlist_prefixes` | Command prefixes Takaro may run, for example `sm_slay `. |
| `takaro_css_include_bots` | `1` lists bots as players. |
| `takaro_css_shutdown_enabled` | `1` lets Takaro stop the server. |
| `takaro_css_server_chat_name` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |
| `takaro_css_reconnect_min_ms`, `takaro_css_reconnect_max_ms` | First wait and cap between failed reconnect attempts, in ms (default `1000` / `60000`). |

### 4. Check that it works

The server log shows `[Takaro] Takaro identity accepted` and the server shows as online in Takaro.
A wrong registration token shows `[Takaro] [error] Takaro returned an error message` instead.

**Upgrading:** unzip the new release over `cstrike/` but keep your own `cfg/sourcemod/takaro_css.cfg`.

## What works, what doesn't

Checked on Counter-Strike: Source server version 11003710 (Steam build 25338297, Linux server), 2026-12-15; player identity, chat, messages, teleport, ban and unban checked again on server version 11345315 (Steam build 27426644, Linux server), 2026-12-17. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | SteamID64 and ping. |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | Weapons, grenades, armor, defuse kit and money. |
| Player levels and skills | ❌ | Counter-Strike: Source has no player level. |
| Item list | ✅ | Weapons, grenades, armor, defuse kit and money. |
| Entity list | ✅ | Terrorist and Counter-Terrorist bots and hostages. |
| Locations | ✅ | Team spawns, bomb sites and hostages. |
| World map | ❌ | Source maps have no map tiles. |
| Send a message | ✅ | To everyone or one player. |
| Console commands | ✅ | Allowlisted commands only. |
| Kick | ✅ | |
| Ban and unban | ✅ | Timed and permanent; needs real SteamIDs (no `-insecure`). |
| Ban list | ✅ | |
| Give an item | ✅ | Living players; money up to the game's 16000 cap. |
| Shop | ✅ | |
| Shut down the server | ⚠️ | Needs `takaro_css_shutdown_enabled 1`. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | |
| Player death | ✅ | |
| Entity killed | ✅ | Bot and hostage kills. |
| Server log lines | ⚠️ | Takaro does not keep them. |
| Discord chat bridge | ✅ | Both ways. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |

## Known issues

- Not tested on Windows yet. [Tell us](https://aka.takaro.io/discord) if you try it.
- Bots are not Takaro players by default; killing one counts as an entity kill.
- Money given by Takaro stops at 16000, the game's own limit.
- A player carries one weapon per slot. A weapon given for a slot that is already full (for example a
  second pistol) is dropped at the player's feet.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
