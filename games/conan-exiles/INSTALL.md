# Installing the Takaro Conan Exiles connector

The connector is one file that runs inside the Conan Exiles dedicated server: a library the
Linux server preloads, or a `winmm.dll` next to the Windows server exe. It connects to Takaro by
itself. There is no sidecar, no RCON and no mod, and players install nothing.

It works only on **Conan Exiles Dedicated Server build 27518758** (Steam app 443030, branch
`public`) and the previous builds 27317456, 27294868, 27042000, 26672347, 26552396, 25792439, 25738716 and 25639945. On any other build it stays connected but refuses every action, and the log says why.

Download from the latest `conan-exiles-v*` release on
https://github.com/gettakaro/connectors/releases (the `Source code` links there are GitHub's own;
you do not need them):

| Server | Download |
|---|---|
| Linux | `takaro-conan-exiles-native-linux-27518758-<version>.zip` |
| Windows | `takaro-conan-exiles-native-windows-27518758-<version>.zip` |

Each zip holds one folder, `TakaroConanNative/`.

You also need a Takaro game server of type **Generic** and its **registration token**.

## Linux

1. Stop the server.
2. Unzip `TakaroConanNative/` anywhere the server user can read, for example
   `/home/steam/TakaroConanNative/`.
3. Start the server with the library preloaded. Keep your usual flags:

   ```bash
   LD_PRELOAD=/home/steam/TakaroConanNative/libtakaro-conan-native.so ./ConanSandboxServer.sh -log
   ```

   In Docker, set `LD_PRELOAD` in the server container's environment and mount the folder into
   the container. The library only activates in `ConanSandboxServer-Linux-Shipping`; the launcher
   script and other programs ignore it.
4. Paste your registration token into `ConanSandbox/Saved/Config/Takaro/takaro.json` (the
   connector created it) and save. See [Configuration](#configuration).

## Windows

1. Stop the server.
2. Copy `TakaroConanNative\winmm.dll` into `ConanSandbox\Binaries\Win64\`, next to
   `ConanSandboxServer-Win64-Shipping.exe`.
3. Start the server as usual. The DLL only activates in the server exe; anything else that loads
   it gets the normal Windows `winmm.dll` functions and nothing more.
4. Paste your registration token into `ConanSandbox\Saved\Config\Takaro\takaro.json` (the
   connector created it) and save. See [Configuration](#configuration).

## Configuration

`ConanSandbox/Saved/Config/Takaro/takaro.json` is the only config file. If it is missing, the
connector creates it on the first start with a new `identityToken` and an empty token. Saving the
file is enough: the connector applies a changed token, identity, name, URL, protocol or chat name within a few seconds,
no restart needed; an emptied token disconnects. You can also create it yourself before the first
start:

```json
{
  "url": "wss://connect.takaro.io/",
  "registrationToken": "<your registration token>",
  "identityToken": "",
  "name": "",
  "protocol": 1
}
```

| Key | Value |
|---|---|
| `registrationToken` | The registration token from Takaro. |
| `identityToken` | Leave empty: the connector fills in a unique one on the first start. Never change it later: Takaro keys the server on it. |
| `name` | The server name Takaro shows. Empty: `Conan Exiles (<first 8 identity characters>)`. Names are unique per Takaro domain. |
| `url` | `wss://connect.takaro.io/` |
| `protocol` | `1` (default): offers Takaro protocol 1 (game map, event acks), falls back to 0 on an older Takaro. `0`: only if the console says Takaro refuses protocol 1. Env: `TAKARO_PROTOCOL`. |
| `serverChatName` | Optional: the sender name players see on messages from Takaro (module replies, the Discord bridge, broadcasts). The chat name set on the game server in Takaro wins over it; with neither set the sender is `Takaro`. Applies to the next message after you save, no restart. Env: `TAKARO_SERVER_CHAT_NAME`. |
| `caFile` | Optional, Linux: a PEM bundle (relative to `ConanSandbox/Saved`). Default: `ca-certificates.crt` next to the library. Windows uses the system certificate store. |

Environment variables override the file: `TAKARO_IDENTITY_TOKEN`, `TAKARO_REGISTRATION_TOKEN`,
`TAKARO_WS_URL`, `TAKARO_SERVER_NAME`, `TAKARO_SERVER_CHAT_NAME`, `TAKARO_CA_FILE`. A changed environment variable needs a
restart. `TAKARO_CONAN_NATIVE_DISABLE=1` turns the connector off without removing it.

**Keep RCON off.** The connector does not use it. In `Game.ini`:

```ini
[RconPlugin]
RconEnabled=0
```

and do not pass `-RconEnabled=1` on the command line.

## Check that it works

- The server console shows `Takaro: connected to Takaro as "<name>"` within a minute of the start
  (also in `ConanSandbox/Saved/Logs/TakaroConanNative.log` as `takaro: identified`).
- Takaro shows the game server online, and **Test connection** reports it reachable.
- Not connected: the server console shows a `****` block that says why (no token, a token Takaro
  refused, a name already taken, a file that is not valid JSON) and which file to fix. Fix it and
  save; no restart needed.

The connector keeps its state (event queue, bans, health) in `ConanSandbox/Saved/Takaro/` and
`ConanSandbox/Saved/Config/Takaro/bans.json`. Keep both when you move or back up the server.

## Upgrading the connector

Stop the server, replace `libtakaro-conan-native.so` and `ca-certificates.crt` (Linux) or
`winmm.dll` (Windows) with the new ones, start the server. Your config at
`ConanSandbox/Saved/Config/Takaro/takaro.json` is never touched, so the server keeps its Takaro
record.

## Rollback

- **To the previous native version:** stop the server, put the previous
  `libtakaro-conan-native.so` or `winmm.dll` back, start the server.
- **Turn it off temporarily:** set `TAKARO_CONAN_NATIVE_DISABLE=1` in the server's environment.

## Removing it

Stop the server, remove `LD_PRELOAD` or delete `winmm.dll`, and delete
`ConanSandbox/Saved/Config/Takaro/` and `ConanSandbox/Saved/Takaro/`.
