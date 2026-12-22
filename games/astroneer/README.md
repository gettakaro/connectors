# Takaro Astroneer Connector

A UE4SS mod that runs inside the **Windows** Astroneer dedicated server and connects it to Takaro.
Players do not install anything.

## Install

You need: an Astroneer Dedicated Server on **Windows** (Steam app 728470) with file access to
`Astro\Binaries\Win64` (the folder with `AstroServer-Win64-Shipping.exe`), and a Takaro game server of
type **Generic** with its registration token.

### 1. Download

From https://takaro.io/connectors/astroneer, download `takaro-astroneer-windows-<build>-<version>.zip`,
where `<build>` is your server's Steam build. It includes the UE4SS mod loader, already set up.

### 2. Install

Stop the server. If you already use UE4SS, rename your `ue4ss` folder and `dwmapi.dll` first. Unzip into
`Astro\Binaries\Win64`:

```text
Astro\Binaries\Win64\dwmapi.dll
Astro\Binaries\Win64\ue4ss\Mods\TakaroAstroneer\
```

Do not change the `[Hooks]` values in `ue4ss\UE4SS-settings.ini`.

Keep the server console on: `ConsolePort` in `Astro\Saved\Config\WindowsServer\AstroServerSettings.ini`
must be set (it is by default). The connector uses it for the player list, kicks and bans.

### 3. Configure

Copy `ue4ss\Mods\TakaroAstroneer\TakaroConfig.txt.example` to `TakaroConfig.txt`, set your token and start
the server:

```ini
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Astroneer server
```

| Optional setting | What it does |
|---|---|
| `COMMAND_ALLOWLIST` | Console commands Takaro may run, e.g. `listplayers,save`. Empty = none. `help` lists them. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down. |
| `SERVER_CHAT_NAME` | Sender name in front of messages from Takaro, used when none is set for the server in Takaro. |

### 4. Check that it works

One to two minutes after start, `ue4ss\Mods\TakaroAstroneer\takaro.log` shows
`identified with Takaro as game server …` and the server shows as online in Takaro. If not, `takaro.log`
and `ue4ss\UE4SS.log` say why.

**Upgrading:** stop the server and unzip the new release over `Astro\Binaries\Win64`. Keep
`TakaroConfig.txt`, `TakaroIdentity.txt`, `known-players.json` and `takaro-bans.json`.

## What works, what doesn't

Checked on Astroneer 1.45.1.0 (Steam build 26592664), 2026-12-22. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects; events from an outage are sent afterwards. |
| Player list | ✅ | Astroneer player id, and the SteamID64 for Steam players. |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | Everything in the backpack. |
| Player levels and skills | ❌ | Astroneer has no levels or skills. |
| Item list | ✅ | |
| Entity list | ❌ | Astroneer has no creatures to kill. |
| Locations | ❌ | Astroneer has no named places. |
| World map | ❌ | Astroneer's worlds are planets; there is no flat map. |
| Send a message | ⚠️ | Shown as an on-screen notification (Astroneer has no text chat), to everyone or one player. |
| Console commands | ⚠️ | Only the connector's own commands: `listplayers`, `save`, `setcategory`, `denyunlisted`, `help`. |
| Kick | ✅ | The reason is shown before the kick. |
| Ban and unban | ⚠️ | Timed and permanent, also offline. The server owner cannot be banned. |
| Ban list | ✅ | |
| Give an item | ⚠️ | One unit per backpack slot; what does not fit is dropped next to the player (up to 100). A full backpack gives nothing. |
| Shop | ✅ | Orders made in Takaro are delivered; there is no `@shop` in game (no chat). |
| Currency | ✅ | Set in Takaro; there is no `@balance` in game (no chat). |
| Shut down the server | ✅ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true`. Saves the world first. |
| Player joined / left | ✅ | |
| Chat messages | ❌ | Astroneer has no text chat. |
| Player death | ✅ | With the position. |
| Entity killed | ❌ | Astroneer has no creatures to kill. |
| Server log lines | ❌ | |
| Discord | ⚠️ | Join, leave and death notices, module and cron posts, and Discord messages shown in game. No in-game chat to send to Discord. Use `chatBridgeNoEcho`. |
| Modules | ⚠️ | Hooks (join, leave, death) and cronjobs work. Chat commands (`@tp`, `@shop`, `@claim`) cannot be typed: no chat. |

## Known issues

- After an Astroneer update, wait for a connector release for the new game build.
- The game's own `DSServerShutdown` does not stop the server; Takaro's shutdown stops it through the
  server's console instead.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
