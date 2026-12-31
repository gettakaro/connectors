# Takaro Left 4 Dead 2 Connector

A SourceMod plugin with two small extensions that connects a Left 4 Dead 2 dedicated server to
Takaro. Players do not install anything.

## Install

You need: a Left 4 Dead 2 dedicated server with
[MetaMod:Source 1.12](https://www.sourcemm.net/downloads.php?branch=stable) and
[SourceMod 1.13](https://www.sourcemod.net/downloads.php?branch=dev), and a Takaro game server of
type **Generic** with its registration token.

### 1. Download

From https://takaro.io/connectors/l4d2, download the zip for your server's system:

- Linux: `takaro-l4d2-linux-<build>-<version>.zip`
- Windows: `takaro-l4d2-windows-<build>-<version>.zip`

### 2. Install

Stop the server and unzip into the server's `left4dead2/` folder. It adds:

```text
left4dead2/addons/sourcemod/plugins/takaro_l4d2.smx
left4dead2/addons/sourcemod/extensions/   (websocket and json extensions)
left4dead2/cfg/sourcemod/takaro_l4d2.cfg
```

### 3. Configure

Edit `left4dead2/cfg/sourcemod/takaro_l4d2.cfg` and start the server:

```text
takaro_l4d2_registration_token "your-registration-token-here"
takaro_l4d2_identity_token "my-l4d2-1"
takaro_l4d2_server_name "My L4D2 server"
```

The identity token is any unique name for this server; keep it unchanged afterwards. Do not start
the server with `-insecure`: players then have no SteamID and cannot be banned.

| Optional setting | What it does |
|---|---|
| `takaro_l4d2_command_allowlist_exact` | Console commands Takaro may run, separated by `;` (default `status`). |
| `takaro_l4d2_command_allowlist_prefixes` | Command prefixes Takaro may run, for example `sm_slay `. |
| `takaro_l4d2_include_bots` | `1` lists survivor bots and special infected as players. |
| `takaro_l4d2_shutdown_enabled` | `1` lets Takaro stop the server. |
| `takaro_l4d2_server_chat_name` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |
| `takaro_l4d2_keep_awake` | `1` (default) keeps an empty server awake so it stays online in Takaro. |
| `takaro_l4d2_reconnect_min_ms`, `takaro_l4d2_reconnect_max_ms` | First wait and cap between failed reconnect attempts, in ms (default `1000` / `60000`). |

### 4. Check that it works

The server log shows `[Takaro] Takaro identity accepted` and the server shows as online in Takaro.
A wrong registration token shows `[Takaro] [error] Takaro returned an error message` instead.

**Upgrading:** unzip the new release over `left4dead2/` but keep your own `cfg/sourcemod/takaro_l4d2.cfg`.

## What works, what doesn't

Checked on Left 4 Dead 2 server version 2.2.4.3 (Steam build 26770943, Linux server), 2026-12-15. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | |
| Player list | ✅ | SteamID64 and ping. |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | The survivor's weapon slots. |
| Player levels and skills | ❌ | Left 4 Dead 2 has no player level. |
| Item list | ✅ | Weapons, melee weapons, throwables, medical items, carried items and upgrades. |
| Entity list | ✅ | Special infected, the Tank, the Witch and common infected. |
| Locations | ✅ | Survivor start, saferooms and finale. |
| World map | ❌ | Source maps have no map tiles. |
| Send a message | ✅ | To everyone or one player. |
| Console commands | ✅ | Allowlisted commands only. |
| Kick | ✅ | |
| Ban and unban | ✅ | Timed and permanent; needs real SteamIDs (no `-insecure`). |
| Ban list | ✅ | |
| Give an item | ✅ | Living survivors; up to 10 per give. |
| Shop | ✅ | |
| Shut down the server | ⚠️ | Needs `takaro_l4d2_shutdown_enabled 1`. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | |
| Player death | ✅ | |
| Entity killed | ✅ | Special infected, Tank, Witch and common infected kills. |
| Server log lines | ⚠️ | Takaro does not keep them. |
| Discord chat bridge | ✅ | Both ways. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |

## Known issues

- Not tested on Windows yet. [Tell us](https://aka.takaro.io/discord) if you try it.
- Bots are not Takaro players by default; killing one counts as an entity kill.
- An empty Left 4 Dead 2 server normally sleeps; the connector keeps it awake. Set
  `takaro_l4d2_keep_awake 0` only if you accept the server showing offline while empty.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
