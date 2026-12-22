# Takaro Game Server Connectors

Monorepo for connector plugins that implement the [Takaro Generic Connector Protocol](https://docs.takaro.io/advanced/generic-connector-protocol) for different game servers.

## Connectors

| Connector | Directory | Language | Build |
|-----------|-----------|----------|-------|
| Rust | [`games/rust/`](games/rust/) | C# | None (Carbon runtime compile) |
| Minecraft | [`games/minecraft/`](games/minecraft/) | Java 21 | Gradle |
| 7D2D | [`games/7d2d/`](games/7d2d/) | C# / .NET Framework 4.8 | Dockerized Mono `msbuild` |
| Project Zomboid | [`games/zomboid/`](games/zomboid/) | Java 25 (`-javaagent`, ByteBuddy) | Gradle |
| Conan Exiles | [`games/conan-exiles/`](games/conan-exiles/) | C++ (`LD_PRELOAD` native connector, `winmm.dll` proxy on Windows) | `debian:buster` g++ + zig cross-compile |
| Terraria | [`games/terraria/`](games/terraria/) | C# / .NET 9 | TShock reference build |
| Valheim | [`games/valheim/`](games/valheim/) | C# / .NET | BepInEx dedicated-server plugin |
| Enshrouded | [`games/enshrouded/`](games/enshrouded/) | C++ (`dbghelp.dll` proxy) + TypeScript sidecar | zig cross-compile + Node.js |
| RuneScape: Dragonwilds | [`games/dragonwilds/`](games/dragonwilds/) | C++ (`LD_PRELOAD` native connector) | `debian:bookworm` g++ |
| VEIN | [`games/vein/`](games/vein/) | C++ (`LD_PRELOAD` native connector) | `debian:bookworm` g++ |
| Dune: Awakening | [`games/dune/`](games/dune/) | TypeScript sidecar + optional C++ (`LD_PRELOAD` native plugin) | Node.js + `debian:bookworm` g++ |
| SCUM | [`games/scum/`](games/scum/) | Lua + C++ (UE4SS mod inside `SCUMServer.exe`) | clang-cl cross-compile (`debian:13.7`) |
| StarRupture | [`games/starrupture/`](games/starrupture/) | C++ (ModLoader plugin inside the dedicated server) | clang-cl cross-compile |
| Team Fortress 2 | [`games/tf2/`](games/tf2/) | SourcePawn (SourceMod plugin + ProjectSky websocket/json extensions) | SourceMod 1.13 `spcomp64` (`debian:13.7`) |
| Left 4 Dead 2 | [`games/l4d2/`](games/l4d2/) | SourcePawn (shared Source SourceMod plugin in [`games/source-sm/`](games/source-sm/) + ProjectSky websocket/json extensions) | SourceMod 1.13 `spcomp64` (`debian:13.7`) |
| Counter-Strike: Source | [`games/css/`](games/css/) | SourcePawn (shared Source SourceMod plugin in [`games/source-sm/`](games/source-sm/) + ProjectSky websocket/json extensions) | SourceMod 1.13 `spcomp64` (`debian:13.7`) |
| Empyrion - Galactic Survival | [`games/empyrion/`](games/empyrion/) | C# (mod loaded by the game's own mod loader) | Mono `csc` (`mono:6.12.0.182`) |
| ARK: Survival Ascended | [`games/ark-ascended/`](games/ark-ascended/) | C++ (AsaApi plugin inside `ArkAscendedServer.exe`) | MSVC on `windows-2022` |
| Hytale | [`games/hytale/`](games/hytale/) | Java (server plugin in `mods/`) | Maven (`maven:3.10.0-eclipse-temurin-25`) |
| DayZ | [`games/dayz/`](games/dayz/) | Enforce Script (`-serverMod=` PBO) + TypeScript sidecar | Python PBO packer + Node.js (`node:22.23.2-bookworm`) |
| Palworld | [`games/palworld/`](games/palworld/) | Lua + C++ (UE4SS mod inside `PalServer`) | clang-cl cross-compile (`debian:13.7`) |
| Unturned | [`games/unturned/`](games/unturned/) | C# (module loaded by the game's own module loader) | Mono `csc` (`mono:6.12.0.182`) |
| Garry's Mod | [`games/gmod/`](games/gmod/) | Lua (server addon + GWSockets and enginespew modules) | None (packaging only) |
| V Rising | [`games/vrising/`](games/vrising/) | C# (BepInEx 6 IL2CPP plugin) | .NET SDK (`dotnet/sdk:8.0.425-bookworm-slim`) |
| Arma 3 | [`games/arma3/`](games/arma3/) | SQF (`-serverMod=` PBO) + Rust (server extension) | Cargo (`rust:1.90-bullseye`) |
| Counter-Strike 2 | [`games/counter-strike2/`](games/counter-strike2/) | C# / .NET 10 (CounterStrikeSharp server plugin) | .NET SDK (`dotnet/sdk:10.0`) |
| Space Engineers | [`games/space-engineers/`](games/space-engineers/) | C# (plugin loaded by the dedicated server's own plugin loader) | Mono `csc` (`mono:6.12.0.182`) |
| Voxel Turf | [`games/voxelturf/`](games/voxelturf/) | Lua (server mod in `mods/takaro`) + Rust (relay next to the server) | Cargo (`rust:1.90-bullseye`) |
| Astroneer | [`games/astroneer/`](games/astroneer/) | Lua + C++ (UE4SS mod inside `AstroServer-Win64-Shipping.exe`) | clang-cl cross-compile (`debian:13.7`) |
| Counter-Strike 1.6 | [`games/cs16/`](games/cs16/) | C++ (Metamod plugin) + Rust (Takaro core, linked into it) | Cargo + g++ / MinGW (`rust:1.90-bullseye`) |
| SCP: Secret Laboratory | [`games/scpsl/`](games/scpsl/) | C# (LabAPI plugin) | Mono `csc` (`mono:6.12.0.182`) |

Each connector is self-contained with its own Docker dev environment, build system, and scripts. See each connector's README for details.

## Setup

```bash
cp .env.example .env    # Fill in TAKARO_REGISTRATION_TOKEN at minimum
```

## Commands

All operations are in the `justfile`. Run `just --list` to see available commands.

## Maintenance

Every connector is built, verified and released against exact, reviewed server targets recorded in
[`catalog/`](catalog/README.md). One command, [`takaro-maint`](maintenance/README.md), resolves a target, installs its
pinned inputs, builds and validates the artifact, deploys it and proves it runs — on a laptop, in
[`dev-servers/`](dev-servers/README.md) and in CI alike. A scheduled run watches every upstream source, files a
maintenance issue when something new appears, and closes it only once a stable release demonstrably ships the target
([lifecycle](maintenance/docs/lifecycle.md)). Operators start at [operations](maintenance/docs/operations.md) and
[recovery](maintenance/docs/recovery.md); the [support policy](maintenance/docs/support-policy.md) says what is
maintained, what is retained and how a target retires; private deployments follow the
[integration contract](maintenance/docs/integration.md).

## Test Environment

[`dev-servers/`](dev-servers/README.md) is a unified Docker Compose environment that runs a
game server for every connector in this repo — plus Palworld through a third-party bridge —
with the real connector or server mod installed and configured, not just the base game.

```bash
cp dev-servers/.env.example dev-servers/.env   # fill in TAKARO_REGISTRATION_TOKEN
just dev-install-all                           # installs games one at a time
just dev-start minecraft-paper                 # start what you need
just dev-status                                # what is running and what it costs
```

Each game has its own Compose file, its own ports and its own `_data/` tree, and the
scripts refuse to start more games than the host's RAM budget allows. The per-connector
environments under `games/rust/`, `games/minecraft/` and `games/7d2d/` are unaffected.

## Releasing

Connectors are versioned and released independently through Release Please. Merging a connector's release PR is the only human gate. Release Please then creates the version tag and the GitHub release **as a draft**, the connector's workflow builds and verifies every target from that tag's source, attaches the whole set, reads it back from GitHub, and only then publishes the release. Nothing is downloadable until the complete set is there. To force a specific version, add a `Release-As: X.Y.Z` footer to a commit on `main`.

Every release carries, besides its artifacts: `SHA256SUMS`, a compatibility record (`takaro-<connector>-<version>.compat.json`) naming the exact inputs, source commit, target fingerprint, verification level and hash of everything in it, and one verification report per target. Connectors with several server targets name their artifacts per target (`takaro-minecraft-mod-fabric-26.2-0.1.2.jar`). A connector whose earlier releases used unversioned asset names ships byte-identical copies under those names for two stable releases after it moves to the catalog (`legacyAssetAliases` in its `game.json`). An alias is only allowed while its platform has exactly one live build; once there is a second, every asset must carry the game build in its name, so nobody installs the wrong build by accident. Minecraft's `takaro-paper-<version>.jar` and `takaro-neoforge-<version>.jar` are carried this way; `takaro-fabric-<version>.jar` is not, because Fabric has several builds.

If a release ends up missing its assets, re-run the connector's workflow against the existing tag — it rebuilds from that tag's source, skips anything already there with identical bytes, and refuses to overwrite anything that differs:

```bash
gh workflow run minecraft.yml --ref main -f tag=minecraft-v0.1.2 -f version=0.1.2
```

Pre-release builds (`<connector>-dev` on every push to `main`, `pr-<n>-<connector>` on every push to a PR) are replaced atomically: the whole replacement is staged and verified before the old one is removed, so a dev build is never half-updated. PR builds are deleted when the PR closes.

See [`maintenance/docs/release.md`](maintenance/docs/release.md) for the full picture.

Build release artifacts locally with:

```bash
just build-release-rust 1.0.1
just build-release-minecraft 1.2.3
just build-release-7d2d 1.4.0
just build-release-zomboid 0.0.1
just build-release-conan 1.0.0
just build-release-terraria 0.1.0
just build-release-valheim 2.0.0
just build-release-tf2 0.1.0 dist windows-27429231
just build-release-l4d2 0.1.0
just build-release-css 0.1.0
just build-release-empyrion 0.1.0
TAKARO_ASA_DLL=TakaroAsa.dll just build-release-ark-ascended 0.1.0
just build-release-hytale 0.1.0
just build-release-dayz 0.1.0
just build-release-palworld 0.1.0
just build-release-unturned 0.1.0
just build-release-gmod 0.1.0 dist windows-27128718
just build-release-vrising 0.1.0
just build-release-arma3 0.1.0
just build-release-starrupture 0.1.0
just build-release-space-engineers 0.1.0
just build-release-voxelturf 0.1.0
just build-release-astroneer 0.1.0
just build-release-cs16 0.1.0
just build-release-scpsl 0.1.0
```

## Connector Notes

- `games/rust/` and `games/minecraft/` use the shared root [`.env.example`](.env.example) pattern.
- `games/7d2d/` keeps its runtime config in `Config.xml` generated by the mod and stores local state under `games/7d2d/_data/`.
- `games/zomboid/` is an in-game mod delivered as a Java agent (`-javaagent`) injected into the Project Zomboid B42 server JVM; it reads its Takaro config from environment variables and stores local build references under `games/zomboid/_deps/`.
- `games/conan-exiles/` is a native library inside the dedicated server process (`LD_PRELOAD` on Linux, a `winmm.dll` proxy on Windows) that holds the Takaro WebSocket itself; no sidecar, no RCON, no mod.
- `games/terraria/` is a server-side TShock plugin that emits Takaro event markers and
  coordinate helper commands. It stores local build references under `games/terraria/_data/`.
- [`games/valheim/`](games/valheim/README.md) is a BepInEx dedicated-server plugin. Players join with a vanilla client; chat, deaths and kills are observed on the server.
- [`games/scum/`](games/scum/README.md) is a UE4SS mod inside the Windows dedicated server (Lua + a small C++ WebSocket DLL); the release zip bundles the pinned UE4SS build. No sidecar, players install nothing.
- [`games/starrupture/`](games/starrupture/README.md) is a ModLoader plugin inside the Windows dedicated server that holds the Takaro connection itself. No sidecar, players install nothing.
- [`games/tf2/`](games/tf2/README.md) is a SourceMod plugin inside the TF2 dedicated server (Linux or Windows), with the ProjectSky websocket and json extensions holding the Takaro connection. No sidecar, players install nothing.
- [`games/l4d2/`](games/l4d2/README.md) and [`games/css/`](games/css/README.md) are SourceMod plugins inside the Left 4 Dead 2 and Counter-Strike: Source dedicated servers (tested on Linux), built from one game-neutral plugin core in [`games/source-sm/`](games/source-sm/) plus a small adapter per game, with the ProjectSky websocket and json extensions holding the Takaro connection. No sidecar, players install nothing.
- [`games/empyrion/`](games/empyrion/README.md) is a C# mod loaded by the game's own mod loader in the Windows dedicated server. No sidecar, players install nothing.
- [`games/ark-ascended/`](games/ark-ascended/README.md) is a C++ AsaApi plugin inside the Windows dedicated server; the release zip bundles the pinned AsaApi build. No sidecar, players install nothing.
- [`games/palworld/`](games/palworld/README.md) is a UE4SS mod inside the Windows dedicated server (Lua + a small C++ DLL for the Takaro WebSocket and the server's own REST API on loopback); the release zip bundles the pinned UE4SS build. No sidecar, players install nothing.
- [`games/hytale/`](games/hytale/README.md) is a Java plugin in the Hytale dedicated server's `mods/` folder (MIT, see its [LICENSE](games/hytale/LICENSE)). No sidecar, players install nothing.
- [`games/dayz/`](games/dayz/README.md) is an Enforce Script server mod (`@TakaroIntegration`, loaded with `-serverMod=`) plus a small Node.js sidecar on the same host that holds the Takaro WebSocket, because DayZ scripts have HTTP but no WebSocket client. MIT, see its [LICENSE](games/dayz/LICENSE). Players install nothing.
- [`games/unturned/`](games/unturned/README.md) is a plain Unturned module (`Modules/Takaro`) loaded by the game's own module loader in the dedicated server (tested on Linux), holding the Takaro WebSocket itself. No sidecar, no RocketMod or OpenMod, players install nothing.
- [`games/gmod/`](games/gmod/README.md) is a Lua addon inside the Garry's Mod dedicated server (Linux or Windows), with the GWSockets module holding the Takaro connection and enginespew reading the server console. No sidecar, players install nothing.
- [`games/vrising/`](games/vrising/README.md) is a BepInEx 6 IL2CPP plugin in the V Rising dedicated server (tested on the Windows server under Wine on Linux), holding the Takaro WebSocket itself. No sidecar, players install nothing.
- [`games/arma3/`](games/arma3/README.md) is a server mod (`@takaro`, loaded with `-serverMod=`): a small SQF addon plus a native extension for Linux and Windows that holds the Takaro WebSocket inside the server process. No sidecar, no BattlEye RCon, players install nothing.
- [`games/counter-strike2/`](games/counter-strike2/README.md) is a CounterStrikeSharp plugin inside the CS2 dedicated server (tested on Linux), holding the Takaro WebSocket itself. No sidecar, players install nothing.
- [`games/space-engineers/`](games/space-engineers/README.md) is a .NET Framework server plugin (`Takaro.SpaceEngineers.dll`) loaded by the stock Space Engineers dedicated server from the `<Plugins>` list in `SpaceEngineers-Dedicated.cfg` (tested on Windows), holding the Takaro WebSocket itself. No sidecar, no Torch, players install nothing.
- [`games/voxelturf/`](games/voxelturf/README.md) is a Lua mod in the Voxel Turf dedicated server's `mods/takaro` folder plus a small relay program (`takaro-voxelturf`, tested on Windows) that holds the Takaro WebSocket. The server's Lua has no network access, so the relay talks to the mod over the server's own external UDP interface on the same machine. Players install nothing.
- [`games/astroneer/`](games/astroneer/README.md) is a UE4SS mod inside the Astroneer dedicated server (tested on Windows): Lua for the game side and a small native library that holds the Takaro WebSocket and reads the server's own admin console. No sidecar, players install nothing.
- [`games/cs16/`](games/cs16/README.md) is a Metamod plugin inside the Counter-Strike 1.6 dedicated server (tested on Linux with ReHLDS), holding the Takaro WebSocket itself: one 32-bit library with a small C++ game part and a Rust core. No sidecar, no AMX Mod X needed, players install nothing.
- [`games/scpsl/`](games/scpsl/README.md) is a LabAPI plugin inside the SCP: Secret Laboratory dedicated server (tested on Linux), holding the Takaro WebSocket itself. No sidecar, players install nothing.

## Documentation

- [Generic Connector Protocol](https://docs.takaro.io/advanced/generic-connector-protocol)
- [Connection Architecture](https://docs.takaro.io/advanced/connection-architecture)
- [Adding Support for a New Game](https://docs.takaro.io/advanced/adding-support-for-a-new-game)

## License

The connectors are licensed under the [GNU Affero General Public License v3.0](LICENSE) (AGPL-3.0-only), with an
additional permission that lets you load them into the game servers they are built for. See [`NOTICE`](NOTICE) for the
additional permission, attribution requirements and third-party components.

This license covers the code in this repository only. It grants no rights to the games themselves.
