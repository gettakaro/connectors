# Moving from the older connection

Is your 7 Days to Die server already in Takaro, connected over the web API (with Allocs Server
Fixes)? You can move it to the Takaro mod. Servers imported from CSMM start on this older connection
too.

It stays **the same server in Takaro**: your players, currency, roles, bans, shop and modules all
stay. You do not export anything, and you can go back within 14 days. Takaro calls this a Connector
Migration.

You need the **Manage Game Servers** permission in Takaro, access to your server's files, and
version 0.4.0 or newer of the mod.

## 1. Start the move in Takaro

1. In Takaro, open **Servers**.
2. Open the menu at the end of your server's row and select **Migrate to connector**.
3. Select **Copy config**. This copies two tokens: a registration token, which links the server to
   your account, and an identity token, which says which server it is.

Your server keeps running on the older connection until the mod connects. Closed the window? Open
the server's **Overview** and select **Show connector config**. Changed your mind? Select
**Cancel migration…** there.

## 2. Put the mod on your server

Do steps 2 and 3 of the [install guide](README.md#install): download the zip for your game version,
stop the server and put the `Takaro` folder in `Mods`. **Do not start the server yet.**

## 3. Paste both tokens

The settings go in `<server>/Takaro/Config.xml`. That `Takaro` folder sits **next to** `Mods`, not
inside it.

- **No such file yet?** Create the `Takaro` folder and an empty `Config.xml` in it, paste what you
  copied and save.
- **The file is already there?** Then the mod ran before. Replace both tokens in it with the ones
  from Takaro.

It should look like this, with your own tokens. A line `<Url>wss://connect.takaro.io/</Url>` may be
there too; keep it.

```xml
<Takaro>
  <WebSocket>
    <RegistrationToken>registration-token-from-takaro</RegistrationToken>
    <IdentityToken>identity-token-from-takaro</IdentityToken>
    <Enabled>true</Enabled>
    <ReconnectIntervalSeconds>30</ReconnectIntervalSeconds>
  </WebSocket>
</Takaro>
```

**Do not keep an identity token the mod made up itself.** With that one, Takaro adds a second,
separate server.

## 4. Start the server and check

1. Start the server.
2. Open the server's **Overview** in Takaro. It now says **Migrated to the connector on** with
   today's date.
3. Look at the numbers under it. As players join, they should count under **Players matched**. Many
   **New players** who are really your regulars means something is wrong: go back, as described below.

Leave Allocs Server Fixes and the web API port as they are for the first 14 days, because going back
needs them. After that the Takaro mod does not need them.

## Going back to the older connection

You can do this within 14 days of the move.

1. On the server's **Overview** in Takaro, select **Revert…** and confirm.
2. Stop the game server.
3. Delete `<server>/Mods/Takaro/`, or set `<Enabled>false</Enabled>` in `Config.xml`.
4. Start the game server.

Do not skip step 3: otherwise the mod keeps trying to connect with a token Takaro no longer
accepts, and the log fills with `Takaro rejected identify`.

## When something goes wrong

| What you see | What to do |
|---|---|
| A second server appears in Takaro | The identity token was not replaced in step 3. Delete the new server in Takaro, paste Takaro's identity token and restart. Two servers cannot be merged. |
| `Takaro rejected identify (unsupported): Connector does not support migration of this GameServer` in the log, or **The connector does not support migration — update the mod** in Takaro | The mod is too old. Install the latest version. |
| A regular player's events are missing | An older version of the mod may have made a second profile for them, with an empty Steam ID. Delete that second profile in Takaro once. |

## How Takaro recognizes your players

Takaro matches players by their Steam, Xbox or Epic id, so they keep their profile. For Steam and
Xbox players the mod sends the Steam or Xbox id, but not the game's Epic id, which differs per game.
The Epic id is sent only for players who join through the Epic store.
