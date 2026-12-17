# Takaro Minecraft Connector

One server-side file for **Fabric**, **Paper** or **NeoForge** that connects a Minecraft dedicated
server to Takaro. Players do not install anything and join with the normal client.

## Install

You need: one of the servers below, and a Takaro account (the connector offers a link to create one,
or you can use a registration token from a Takaro game server of type **Generic**).

- **Fabric** on 26.2, 26.1.2, 26.3, 26.4 or 26.4.1 with Java 25, Fabric API and Fabric Loader 0.19.5
  or newer (0.19.3 on 26.1.2, 0.20.1 on 26.4 and 26.4.1).
- **Paper** 1.21.11 with Java 21.
- **NeoForge** 21.11.45 or newer on 1.21.11 with Java 21.

<!-- takaro-maint:targets:begin -->
| Target | Game version | Platform | Loader / API | Java | Support | Verified level |
| --- | --- | --- | --- | --- | --- | --- |
| `fabric-26.1.2` | 26.1.2 | fabric | loader 0.19.3 / API 0.155.3+26.1.2 | 25 | maintained | protocol |
| `fabric-26.2` | 26.2 | fabric | loader 0.19.5 / API 0.160.0+26.2 | 25 | maintained | protocol |
| `fabric-26.3` | 26.3 | fabric | loader 0.19.5 / API 0.161.0+26.3 | 25 | maintained | protocol |
| `fabric-26.4` | 26.4 | fabric | loader 0.20.1 / API 0.169.2+26.4 | 25 | maintained | protocol |
| `fabric-26.4.1` | 26.4.1 | fabric | loader 0.20.1 / API 0.169.5+26.4.1 | 25 | maintained | protocol |
| `neoforge-1.21.11` | 1.21.11 | neoforge | loader 21.11.45 | 21 | maintained | protocol |
| `paper-1.21.11` | 1.21.11 | paper | loader 132 | 21 | maintained | protocol |
<!-- takaro-maint:targets:end -->

### 1. Download

From https://takaro.io/connectors/minecraft, download the **one** jar for your server:

| Your server | File |
|---|---|
| Fabric 26.2 | `takaro-minecraft-mod-fabric-26.2-<version>.jar` |
| Fabric 26.1.2 | `takaro-minecraft-mod-fabric-26.1.2-<version>.jar` |
| Fabric 26.3 | `takaro-minecraft-mod-fabric-26.3-<version>.jar` |
| Fabric 26.4 | `takaro-minecraft-mod-fabric-26.4-<version>.jar` |
| Fabric 26.4.1 | `takaro-minecraft-mod-fabric-26.4.1-<version>.jar` |
| Paper 1.21.11 | `takaro-minecraft-mod-paper-1.21.11-<version>.jar` |
| NeoForge 1.21.11 | `takaro-minecraft-mod-neoforge-1.21.11-<version>.jar` |

Do not use the `minecraft-dev` pre-release.

### 2. Install

Stop the server and put the jar in `<server>/mods/` (Fabric, NeoForge) or `<server>/plugins/`
(Paper). On Fabric, keep the Fabric API jar in `mods/` too.

### 3. Configure

#### Connect with a link (no token)

Start the server. With no registration token set, the console prints a link:

```
https://app.takaro.io/pair/XXXXXXXXXXXX
```

Open it, sign in or create an account, and choose a Domain. The server joins Takaro on its open
connection, with no token to copy and no restart. The console then names the Domain and says how
to undo it: open the server list in the Takaro dashboard and choose **Undo pairing** on the server.
The server gets a name like `Server 3f9a1c`; rename it in Takaro.

- A link works once, and each link is printed once. When it expires a new one appears. Links are
  offered for one hour after the server starts; restart the server to get a new one.
- The connector keeps a secret for the server in `takaro-pairing.json`. Restarts and plugin updates
  keep the pairing. Deleting the file makes this a new server that needs pairing again.
- Keep the file private. If you copy a server, delete the file from the copy before starting it:
  two servers with one file are one server to Takaro.
- On Windows the file inherits the permissions of its folder. Elsewhere it is readable by the
  server's user only.
- A server that is not connected runs normally; the connector retries in the background.
- Not interested? Set `TAKARO_ENABLED=false` and restart. The connector then makes no connection and
  prints a single line.

| Your server | Pairing file |
|---|---|
| Fabric | `config/takaro-pairing.json` |
| NeoForge | `config/takaro-pairing.json` |
| Paper | `plugins/TakaroMinecraft/takaro-pairing.json` |

Servers installed before this existed and never configured now print a link for the first hour
after each start, then go quiet.

#### Or use a registration token

Paste your registration token into the config file and save. It connects within a few seconds, no
restart needed. A token is ignored on a server that is already connected with a link; choose
**Undo pairing** in the dashboard to use the token instead.

| Your server | Config file | Token key |
|---|---|---|
| Fabric | `config/takaro.json` | `authentication.registration_token` |
| NeoForge | `config/takaro.properties` | `takaro.authentication.registration_token` |
| Paper | `plugins/TakaroMinecraft/config.yml` | `takaro.authentication.registration_token` |

For example, on Fabric:

```json
"authentication": {
  "identity_token": "",
  "registration_token": "your-registration-token-here"
}
```

The connector fills in `identity_token`; keep it when you move the server.

| Environment variable | What it does |
|---|---|
| `TAKARO_ENABLED` | `false` (also `0`, `no`, `off`) switches the connector off. |
| `TAKARO_PARTNER_ID` | Optional. An ID a hosting provider can set; it is sent with every connection. |

| Optional setting | What it does |
|---|---|
| `map` (Fabric: `settings.map`) | `true` turns on the world map in Takaro. |
| `server_chat_name` (Fabric: `settings.server_chat_name`) | Sender name on messages from Takaro, used when none is set for the server in Takaro. |
| `reconnect` | Wait between reconnect attempts: `delay` 1000 ms, doubling (`backoff_multiplier` 2.0) up to `max_delay` 60000 ms. |

### 4. Check that it works

The console shows `Identified successfully, server ID: <id>` and the server shows as online in
Takaro. Without a token, the console shows the link, and after you open it, a line naming the
Domain. A wrong token shows
`Identify failed:`; a jar for the wrong game version shows `Takaro refuses to connect: target ...
does not match this server`.

**Upgrading:** stop the server and replace the old Takaro jar with the new one; keep the config
file. Older releases used other file names; see [UPGRADING.md](UPGRADING.md).

## What works, what doesn't

Checked on Fabric 26.2, Paper 1.21.11 and NeoForge 1.21.11, 2026-10-22, and Fabric 26.3, 2026-10-26. Connecting with a link checked on Paper 1.21.11, 2026-12-17. On Fabric 26.4, 2026-12-08, and Fabric 26.4.1, 2026-12-18, everything except player levels, the world map, permanent bans, the shop, server log lines and item icons was checked. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects after a restart; a dropped connection is back within about 2 s (about 5 s on a server connected with a link). |
| Player list | ✅ | Name, id and ping. |
| Player location | ✅ | |
| Live player positions | ✅ | Protocol v1 pushes all online positions every few seconds, so Takaro no longer polls each player, and chat carries the position for commands such as `settp`. Tested on Fabric 26.3. |
| Teleport | ✅ | To the exact coordinates; pick a Y on solid ground. |
| Player inventory | ✅ | |
| Player levels and skills | ✅ | The XP level as the `character` track, with the XP bar as progress. Dying resets it, as in game. |
| Item list | ✅ | |
| Entity list | ✅ | |
| Locations | ❌ | Minecraft has no named locations. |
| World map | ⚠️ | Off by default (`map` setting). Checked on Fabric only. |
| Send a message | ✅ | Broadcasts and whispers. |
| Console commands | ✅ | The output comes back. On Paper, a plugin command that only accepts the real console can refuse. |
| Kick | ✅ | |
| Ban and unban | ✅ | Timed and permanent. |
| Ban list | ✅ | |
| Give an item | ⚠️ | Always in default condition. What does not fit lands at the player's feet. |
| Shop | ✅ | |
| Shut down the server | ✅ | Saves and stops; your host restarts it. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Player chat, and `/say` from the console or RCON. |
| Player death | ✅ | |
| Entity killed | ✅ | As game ids, for example `minecraft:husk`. |
| Server log lines | ✅ | Up to 40 lines per 30 s; the connector's own lines are left out. |
| Discord chat bridge | ✅ | Use `chatBridgeNoEcho`. Discord to game checked on Fabric. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Item icons | ⚠️ | Modded items on Fabric and NeoForge show their own picture from the mod jar; vanilla items use Takaro's Minecraft icons; not on Paper. |

## Known issues

- Items given by Takaro or the shop always arrive in default condition.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
