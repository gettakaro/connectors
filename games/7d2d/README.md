# Takaro 7D2D Connector

The Takaro mod connects your 7 Days to Die server to Takaro (version **0.12.1**). It is a <!-- x-release-please-version -->
server-side mod for Linux and Windows dedicated servers: players do not install anything, and you
do not open any ports. It works next to
[ServerCore](https://github.com/gettakaro/ServerCore-7d2d), Takaro's server management mod.

## Install

First pick your path:

| Your server | What to do |
|---|---|
| Is not in Takaro yet | Follow steps 1 to 5 below. |
| Is already in Takaro, over the older web API connection | Follow [Moving from the older connection](MIGRATION.md) instead. The steps below would add it as a second, empty server. |
| Is still in CSMM | [Import it from CSMM](https://takaro.io/docs/supported-games/official/7d2d/csmm-migration) first, so your players and shop come along. |

You need a Takaro account, a way to stop and start your server, and access to its files (your
host's file manager or FTP is fine).

### 1. Copy your token in Takaro

The token is a secret code that links your server to your Takaro account.

1. Open [dashboard.takaro.io](https://dashboard.takaro.io) and select **Servers** in the sidebar.
2. Select **Create Server**. A guide called **Add a server** opens.
3. Under **Registration token**, select the copy button.

There is nothing else to fill in there. Your server shows up in Takaro by itself once the mod
connects. All your servers use the same token, so keep it private.

### 2. Download the right zip

1. Find your server's game version. The server console shows it on startup, for example
   `Version: V 3.5.0 (b16)`.
2. Open https://takaro.io/connectors/7d2d and select the download button. It opens the release on
   GitHub.
3. Under **Assets**, download the zip that matches your game version:

| Game version | Zip |
|---|---|
| V 3.5.0 (b16) | `takaro-7d2d-mod-3.5.0.b16-<version>.zip` |
| V 3.4.0 (b10) | `takaro-7d2d-mod-3.4.0.b10-<version>.zip` |
| V 3.4.0 (b9) | `takaro-7d2d-mod-3.4.0.b9-<version>.zip` |
| V 3.4.0 (b6) | `takaro-7d2d-mod-3.4.0.b6-<version>.zip` |
| V 3.3.0 (b18) | `takaro-7d2d-mod-3.3.0.b18-<version>.zip` |
| V 3.2.0 (b10) | `takaro-7d2d-mod-3.2.0.b10-<version>.zip` |

The same zip works on Linux and Windows. Do not use the `7d2d-dev` pre-release.

Take care to pick the right one: with the wrong zip your server can still show as online, but
Takaro cannot read player inventories.

### 3. Put the mod on your server

1. Stop the server.
2. Unzip the file and put the `Takaro` folder inside your server's `Mods` folder. It should look
   like this:

   ```text
   <server>/Mods/Takaro/ModInfo.xml
   <server>/Mods/Takaro/Takaro.dll
   ```

3. Start the server. On this first start the mod creates its settings file.

### 4. Paste your token

1. Open the settings file, `<server>/Takaro/Config.xml`. This is a new `Takaro` folder **next to**
   `Mods`, not the one inside it.
2. Find the line `<RegistrationToken></RegistrationToken>` and paste your token between the tags, so
   it looks like this:

   ```xml
   <RegistrationToken>paste-your-token-here</RegistrationToken>
   ```

3. Save the file. The mod connects within a few seconds, no restart needed.

Leave the other lines as they are. The mod fills in `IdentityToken` itself: it is how Takaro
recognizes this server, so keep it when you move or reinstall the server.

### 5. Check that it is online

Open **Servers** in Takaro. Your server is in the list and shows as online. Done!

Not online, or player inventories missing? Look in the server log for lines about Takaro:

| What the log shows | What to do |
|---|---|
| No `[MODS] Loaded Mod: Takaro` | The mod is in the wrong place. Check the folders in step 3 and restart. |
| `RegistrationToken not set` | The token is missing. Do step 4 again; the message names the file to open. |
| `Takaro rejected identify (error): Invalid registrationToken provided.` | The token is wrong. Copy it again in step 1 and paste the whole token. |
| `Wrong Takaro mod build` | You have the zip for another game version. The message names the one you need. |
| None of these, but still offline | Your host may block outgoing traffic. The mod needs to reach `connect.takaro.io` on port 443. |

When it works, the mod's own log, `<server>/Takaro/logs/<M-D-YYYY>.log`, shows
`Takaro accepted identify: game server <id>`.

## Update the mod

1. Stop the server.
2. Delete `<server>/Mods/Takaro/` and put the `Takaro` folder from the new zip in its place.
3. Start the server.

Your settings and token stay: they are in `<server>/Takaro/Config.xml`, outside `Mods`. After a game
update, download the zip for the new game version.

Coming from 0.9.0 or older? Those versions also sent the game's Epic id for Steam and Xbox players,
newer ones do not. Players Takaro already knows keep their profile, so you do not need to do
anything.

## Optional settings

### Show the world map in Takaro

This one is a game setting, so it goes in the game's own `serverconfig.xml`, not in the mod's
`Config.xml`. Set it to `true` and restart the server:

```xml
<property name="EnableMapRendering" value="true"/>
```

### Settings in Config.xml

These are in `<server>/Takaro/Config.xml`:

| Setting | What it does |
|---|---|
| `ServerChatName` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |
| `ReportCharacters` | On a Permanent Death server each life is a Character in Takaro (default `true`). `false` turns that off, for example for a Takaro older than 2.3; restart after changing it. A Config.xml from 0.9 to 0.10 is updated to `true` once on the first start; a `false` set after that is kept. |
| `ReconnectIntervalSeconds` | First wait between failed reconnect attempts (default 2, doubling up to 60). An old file with 30 still works. |

This is the whole file, as the mod creates it (it fills in `IdentityToken` right away). You can also
create it yourself before the first start:

```xml
<?xml version="1.0" encoding="utf-8"?>
<!--
  Takaro connection settings.

  Paste the registration token Takaro shows when you add a Generic game server
  into RegistrationToken and save. The mod picks the change up within a few
  seconds, no restart needed.

  IdentityToken identifies this server in Takaro; the mod fills it in when it
  is empty. Keep it if you move or reinstall the server.

  ServerChatName is the sender players see on messages from Takaro, instead
  of "Server". The chat name set in Takaro wins over it; leave both empty
  for "Server".

  ReportCharacters tells Takaro about each life on a Permanent Death server.
  It is on by default; set it to false to keep lives out of Takaro (for example
  when your Takaro is older than 2.3), then restart the server.
-->
<Takaro version="2">
  <WebSocket>
    <Url>wss://connect.takaro.io/</Url>
    <RegistrationToken></RegistrationToken>
    <IdentityToken></IdentityToken>
    <Enabled>true</Enabled>
    <ReconnectIntervalSeconds>2</ReconnectIntervalSeconds>
  </WebSocket>
  <Chat>
    <ServerChatName></ServerChatName>
  </Chat>
  <Players>
    <ReportCharacters>true</ReportCharacters>
  </Players>
</Takaro>
```

## What works, what doesn't

Checked on V 3.5.0 b16 (Steam build 27247313), 2026-12-10. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects within about a second when a connection drops, within a minute after a longer outage, also when Takaro accepts the connection but never answers; missed events are sent afterwards. |
| Player list | ✅ | Steam or Xbox id, IP and ping. The Epic id is sent only for players who join through the Epic store. |
| Player location | ✅ | Pushed to Takaro every 3 to 6 seconds. Chat commands such as setting a teleport use the spot the player is standing on. |
| Teleport | ⚠️ | Lands on the ground, not at the exact height. |
| Player inventory | ✅ | |
| Item list | ✅ | |
| Entity list | ✅ | |
| Locations | ⚠️ | Points of interest. Not checked yet. |
| World map | ✅ | Needs `EnableMapRendering` in `serverconfig.xml`; explored areas only. |
| Send a message | ✅ | Broadcasts and whispers. |
| Console commands | ✅ | |
| Kick | ✅ | |
| Ban and unban | ⚠️ | Works, but Takaro records no ban event. |
| Ban list | ✅ | |
| Give an item | ✅ | Extra items drop at the player's feet. |
| Shop | ✅ | |
| Shut down the server | ✅ | |
| Player joined / left | ✅ | |
| Chat messages | ✅ | |
| Player death | ✅ | |
| Entity killed | ✅ | Shows the creature's class name, for example `zombieBoe`. |
| Server log lines | ⚠️ | Takaro does not keep them. |
| Discord chat bridge | ⚠️ | Both ways, but one message can echo back to Discord. |
| Modules | ✅ | |
| Moving from the older connection | ⚠️ | Players keep their profile; see [the steps](MIGRATION.md). |
| Player levels and skills | ⚠️ | Level, experience, attributes, perks and crafting skills; marked client-reported. |
| Characters | ✅ | On a Permanent Death server each life is its own character; death ends it. Other servers have one character per player. |
| Item icons | ⚠️ | Icons from the game and installed mods, no setup; items the game tints keep Takaro's icon. |
| ServerCore commands | ✅ | `resetlevel`, `resetskillpoints` and `isbloodmoon` work with or without ServerCore installed. |

## Known issues

- With ServerCore installed, the game logs a warning for each of `resetlevel`, `resetskillpoints` and `isbloodmoon` that it
  skips the second copy of the command. This is harmless; ServerCore's commands run.
- Newly explored map areas can take up to 10 minutes to appear.
- A player with a second profile with an empty Steam id, made by an older version, has their
  events ignored until that profile is deleted in Takaro.
- Never replace `Takaro.dll` while the server runs; it can crash the server.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
