# Takaro Palworld Connector

A UE4SS mod that runs inside the **Windows** Palworld dedicated server and connects it to Takaro.
Players do not install anything.

## Install

You need: the **Windows** Palworld dedicated server (on Linux, under Wine: see below) with file access to `Pal\Binaries\Win64`
(the folder with `PalServer-Win64-Shipping-Cmd.exe`), the server's REST API switched on, and a
Takaro game server of type **Generic** with its registration token.

### 1. Download

From https://takaro.io/connectors/palworld, download
`takaro-palworld-windows-<build>-<version>.zip`, where `<build>` is your server's Steam build. It
includes the UE4SS mod loader, already set up.

### 2. Install

Stop the server. If you already use UE4SS, rename your `ue4ss` folder and `dwmapi.dll` first.
Unzip into `Pal\Binaries\Win64`:

```text
Pal\Binaries\Win64\dwmapi.dll
Pal\Binaries\Win64\ue4ss\Mods\TakaroPalworld\
```

In `Pal\Saved\Config\WindowsServer\PalWorldSettings.ini`, set `RESTAPIEnabled=True` and an
`AdminPassword`. The connector reads the REST port and password from that file and only calls the
API on the same machine; the REST port does not need to be open to the internet.

### 3. Configure

Copy `ue4ss\Mods\TakaroPalworld\TakaroConfig.txt.example` to `TakaroConfig.txt`, set your token
and start the server:

```ini
REGISTRATION_TOKEN=your-registration-token-here
SERVER_NAME=My Palworld server
```

| Optional setting | What it does |
|---|---|
| `COMMAND_ALLOWLIST` | Console commands Takaro may run, e.g. `announce,broadcast,players,save`. Empty = none. |
| `ENABLE_DESTRUCTIVE_COMMANDS` | `true` lets Takaro shut the server down. |
| `SERVER_CHAT_NAME` | Sender name on messages from Takaro, used when none is set for the server in Takaro. |

For a map background, export the client textures `T_WorldMap` and `T_TreeMap` (for example with
FModel) and upload them in Takaro for **Palpagos Islands** and **World Tree** with the bounds left
empty.

### 4. Check that it works

About a minute after start, `ue4ss\Mods\TakaroPalworld\takaro.log` shows
`identified with Takaro as game server …` and the server shows as online in Takaro. If the REST
API is off or the password is wrong, `takaro.log` says so and the server shows as not reachable.

**Upgrading:** stop the server and unzip the new release over `Pal\Binaries\Win64`. Keep
`TakaroConfig.txt`, `TakaroIdentity.txt` and `takaro-codes.txt` (it keeps item and Pal codes the same
after every restart).

### Linux: run the Windows server under Wine

The Linux build of PalServer cannot load UE4SS. On a Linux host, run the Windows server under Wine
(tested with Wine 11.0 from WineHQ) and install the connector exactly as above:

1. Download the Windows server:
   `steamcmd +@sSteamCmdForcePlatformType windows +force_install_dir /path/to/palworld +login anonymous +app_update 2394010 validate +quit`
2. Unzip the release into `Pal/Binaries/Win64`, then set up `PalWorldSettings.ini` (in
   `Pal/Saved/Config/WindowsServer/`) and `TakaroConfig.txt` as in steps 2 and 3.
3. Start the server with a virtual display (for example Xvfb) and tell Wine to load UE4SS's
   `dwmapi.dll`:

   ```sh
   WINEDLLOVERRIDES="dwmapi=n,b" wine Pal/Binaries/Win64/PalServer-Win64-Shipping-Cmd.exe Pal -port=8211 -queryport=27015
   ```

4. To stop it, call the REST API's `/v1/api/save` and then `/v1/api/shutdown`, or use Takaro's
   shutdown action.

## What works, what doesn't

Checked on Palworld v1.1.1.106792 (Steam build 27406539), 2026-12-21. ✅ works, ⚠️ works with a limit, ❌ not supported.

| What | | Notes |
|---|---|---|
| Connection | ✅ | Reconnects; events from an outage are sent afterwards. |
| Player list | ✅ | Steam, Xbox and PlayStation ids, IP and ping. |
| Player location | ✅ | |
| Teleport | ✅ | |
| Player inventory | ✅ | Items, key items, weapons, armour and food. |
| Player level | ✅ | The character level. |
| Item list | ✅ | |
| Entity list | ✅ | Every Pal, with Alpha and other boss variants. |
| Locations | ❌ | Palworld has no named places. |
| World map | ✅ | After the one-time map upload. |
| Send a message | ✅ | To everyone or one player, as a system chat line. |
| Console commands | ⚠️ | Only allowed commands: announce, broadcast, players, info, metrics, settings, save. |
| Kick | ✅ | The kicked player sees "connection lost"; the game shows no reason. |
| Ban and unban | ✅ | Timed and permanent, also offline. |
| Ban list | ✅ | |
| Give an item | ✅ | Up to 9999 per give; not while the player is dead. |
| Shop | ✅ | |
| Shut down the server | ✅ | Needs `ENABLE_DESTRUCTIVE_COMMANDS=true`; saves first. |
| Player joined / left | ✅ | |
| Chat messages | ✅ | Global, say and guild. The admin login line is never sent. |
| Player death | ✅ | |
| Entity killed | ✅ | With the weapon in hand, or the partner Pal's name. |
| Server log lines | ❌ | The server writes its log only to its console. |
| Discord chat bridge | ✅ | Use `chatBridgeNoEcho`. |
| Modules | ✅ | |
| Game name, version and icon | ✅ | |
| Restarts and outages | ✅ | |
| Linux host | ✅ | The Windows server under Wine (see Install). Proton has not been tested. |

## Known issues

- Linux hosts: run the Windows server under Wine (see above). The Linux server build cannot load UE4SS.
- Up to 0.2.2, a server restart could add a second row for the same item or Pal in Takaro (`Cheeseburger` and
  `CheeseBurger`). A new server now lists each one once. After an upgrade, eight items (Cheeseburger, Gunpowder, Three
  Shot Bow, ...) stay listed with both codes, so that shop listings with either code can still be bought.
- If Takaro says a listing holds an item that is no longer available, and only upper and lower case of the code differ,
  add the code of that listing as a line at the end of `takaro-codes.txt` and restart the server.
- If the server is stopped outside Takaro (hosting panel, admin shutdown, crash) while players are online, Takaro gets
  their disconnects when the server starts again.
- After a Palworld update, wait for a connector release for the new game build.

Developers: see [DEVELOPMENT.md](DEVELOPMENT.md).
