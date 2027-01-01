# Changelog

All notable changes to the Takaro Project Zomboid connector are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/) and the
project adheres to [Semantic Versioning](https://semver.org/).

## [1.10.2](https://github.com/gettakaro/connectors/compare/zomboid-v1.10.1...zomboid-v1.10.2) (2027-01-01)


### Documentation

* no operating system where a connector works on both ([#1488](https://github.com/gettakaro/connectors/issues/1488)) ([a492100](https://github.com/gettakaro/connectors/commit/a49210001848ded3ae854e2a5af0f50076da7e5b))

## [1.10.1](https://github.com/gettakaro/connectors/compare/zomboid-v1.10.0...zomboid-v1.10.1) (2026-12-20)


### Bug Fixes

* **zomboid:** name mod items as in the game and hide wound overlays ([#1393](https://github.com/gettakaro/connectors/issues/1393)) ([976aea3](https://github.com/gettakaro/connectors/commit/976aea38866db6e887ef6da532508d75f836ad5e))

## [1.10.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.9.0...zomboid-v1.10.0) (2026-12-14)


### Features

* **zomboid:** support Project Zomboid 42.23.0 ([#1239](https://github.com/gettakaro/connectors/issues/1239)) ([c2dd0f7](https://github.com/gettakaro/connectors/commit/c2dd0f79a4c96fe8286fed1afe8b4188a31ac61d))

## [1.9.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.8.1...zomboid-v1.9.0) (2026-12-11)


### Features

* **zomboid:** push live player positions ([#939](https://github.com/gettakaro/connectors/issues/939)) ([2a23a9c](https://github.com/gettakaro/connectors/commit/2a23a9c6a224919b834d33f8fd495ce0e0b9b1c7))
* **zomboid:** supply modded item icons with items.icons ([#849](https://github.com/gettakaro/connectors/issues/849)) ([2f3b534](https://github.com/gettakaro/connectors/commit/2f3b534c58e5235e087a191acfd713264629bcae))

## [1.8.1](https://github.com/gettakaro/connectors/compare/zomboid-v1.8.0...zomboid-v1.8.1) (2026-12-10)


### Documentation

* describe the test client neutrally ([#1081](https://github.com/gettakaro/connectors/issues/1081)) ([fd233c9](https://github.com/gettakaro/connectors/commit/fd233c99ad78e87b3464a3ce02e8edfaf6671e8e))


### Continuous Integration

* **zomboid:** boot the pinned server with the built agent in the release workflow's verify leg ([#603](https://github.com/gettakaro/connectors/issues/603)) ([7d0ff29](https://github.com/gettakaro/connectors/commit/7d0ff298b43be398ece1290d8396aaaa4c4499c4))

## [1.8.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.7.1...zomboid-v1.8.0) (2026-11-23)


### Features

* **zomboid:** report perks as player progression and survivors as characters ([#800](https://github.com/gettakaro/connectors/issues/800)) ([0300cd3](https://github.com/gettakaro/connectors/commit/0300cd3ec00ed376481d1dffc290e1b81cd4f657))

## [1.7.1](https://github.com/gettakaro/connectors/compare/zomboid-v1.7.0...zomboid-v1.7.1) (2026-11-13)


### Documentation

* shorten every connector README to install steps and the works table ([#740](https://github.com/gettakaro/connectors/issues/740)) ([06696b3](https://github.com/gettakaro/connectors/commit/06696b39af9c7495c3d680dea7870c40607c1be6))

## [1.7.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.6.0...zomboid-v1.7.0) (2026-11-12)


### Features

* **zomboid:** pin Build 42.22.2 target ([#852](https://github.com/gettakaro/connectors/issues/852)) ([b6b4b99](https://github.com/gettakaro/connectors/commit/b6b4b99ef3d27760e8e45415a957646af15169b4))
* **zomboid:** reconnect within 2 s after an established connection drops ([#884](https://github.com/gettakaro/connectors/issues/884)) ([e9da55b](https://github.com/gettakaro/connectors/commit/e9da55b1fcd8b301d35a0ddfba9e6d878d6ca187))


### Documentation

* one README layout for every connector ([#703](https://github.com/gettakaro/connectors/issues/703)) ([1b4955d](https://github.com/gettakaro/connectors/commit/1b4955d01385777ea8db589c52adf5eec20173f9))
* **zomboid:** research native and silent Takaro commands on Build 42 ([#602](https://github.com/gettakaro/connectors/issues/602)) ([7cb0966](https://github.com/gettakaro/connectors/commit/7cb096632da59e29b84c3c61ce5f72c51a2fc215))

## [1.6.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.5.0...zomboid-v1.6.0) (2026-10-30)


### Features

* **zomboid:** show the configured server chat name as the chat sender ([#702](https://github.com/gettakaro/connectors/issues/702)) ([f1dcea5](https://github.com/gettakaro/connectors/commit/f1dcea51f5319d621434a1c7cfad3b236d37e81b))

## [1.5.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.4.0...zomboid-v1.5.0) (2026-10-26)


### Features

* **zomboid:** report the game profile, connector identity and game icon ([#557](https://github.com/gettakaro/connectors/issues/557)) ([58f0c9e](https://github.com/gettakaro/connectors/commit/58f0c9e22fad87d0dfed6695cc76fc10506aa88b))


### Bug Fixes

* **zomboid:** name the map Dimension in player positions on protocol v1 ([#625](https://github.com/gettakaro/connectors/issues/625)) ([b10820e](https://github.com/gettakaro/connectors/commit/b10820ef224b5fad16d0235c836456995bb3047a))


### Documentation

* **zomboid:** match the install steps to a clean install of the latest release ([#588](https://github.com/gettakaro/connectors/issues/588)) ([427e99f](https://github.com/gettakaro/connectors/commit/427e99f85c0a4a9dfafeae5fb8562e17e03aaff6))

## [1.4.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.3.0...zomboid-v1.4.0) (2026-10-18)


### Features

* **zomboid:** protocol v1 with a world map from the server's own map raster ([#484](https://github.com/gettakaro/connectors/issues/484)) ([d40ba7e](https://github.com/gettakaro/connectors/commit/d40ba7edef08860fb38af7448b0afd02afb9d5c3))


### Bug Fixes

* **zomboid:** keep the config in one file the connector creates ([#460](https://github.com/gettakaro/connectors/issues/460)) ([7f05a66](https://github.com/gettakaro/connectors/commit/7f05a6675e6f1810e757d4b5651fe90060bb78f1))
* **zomboid:** list protocol in the config file and reconnect when it changes ([#501](https://github.com/gettakaro/connectors/issues/501)) ([fcefefe](https://github.com/gettakaro/connectors/commit/fcefefefb5f1afb4428508b7a18d026a5c1dcf48))

## [1.3.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.2.1...zomboid-v1.3.0) (2026-10-11)


### Features

* **zomboid:** ship TakaroConfig.txt in a release zip and apply token changes without a restart ([#437](https://github.com/gettakaro/connectors/issues/437)) ([74aa577](https://github.com/gettakaro/connectors/commit/74aa57791388b2f1599338c11ab525e7187ab925))

## [1.2.1](https://github.com/gettakaro/connectors/compare/zomboid-v1.2.0...zomboid-v1.2.1) (2026-10-08)


### Bug Fixes

* **zomboid:** give non-Steam players a Takaro identity and send steamId with bans ([#373](https://github.com/gettakaro/connectors/issues/373)) ([a91c324](https://github.com/gettakaro/connectors/commit/a91c324edb0b85616d54fe866fb83982afe678a1))

## [1.2.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.1.0...zomboid-v1.2.0) (2026-10-01)


### Features

* **zomboid:** pin Build 42.21.0 target and name vehicles like the game does ([#339](https://github.com/gettakaro/connectors/issues/339)) ([06682da](https://github.com/gettakaro/connectors/commit/06682dad6b71a412d663444693f049b94e8ed67a))

## [1.1.0](https://github.com/gettakaro/connectors/compare/zomboid-v1.0.2...zomboid-v1.1.0) (2026-09-22)


### Features

* **maintenance:** exact Steam targets for the remaining connectors — [#148](https://github.com/gettakaro/connectors/issues/148) phase 2 ([#249](https://github.com/gettakaro/connectors/issues/249)) ([7e5481b](https://github.com/gettakaro/connectors/commit/7e5481be878f4617297afaba121f136fea544c94))


### Documentation

* make connector READMEs the source of takaro.io game docs ([#218](https://github.com/gettakaro/connectors/issues/218)) ([b45d6cd](https://github.com/gettakaro/connectors/commit/b45d6cd682a61b11d485b1724e79b1e0b61e5305))

## [1.0.2](https://github.com/gettakaro/connectors/compare/zomboid-v1.0.1...zomboid-v1.0.2) (2026-09-16)


### Bug Fixes

* **zomboid:** accept explicit JSON null for optional action args ([#137](https://github.com/gettakaro/connectors/issues/137)) ([35e86c4](https://github.com/gettakaro/connectors/commit/35e86c46b52d74940f49ab88b4f52cdf89f67ae4))

## [1.0.1](https://github.com/gettakaro/connectors/compare/zomboid-v1.0.0...zomboid-v1.0.1) (2026-09-16)


### Code Refactoring

* move connectors under games/&lt;game&gt;/ with a dedicated mod/ folder per game ([#112](https://github.com/gettakaro/connectors/issues/112)) ([fb03711](https://github.com/gettakaro/connectors/commit/fb03711d2bbd2cc45463f9963961adceebbee32b))


### Documentation

* **zomboid:** README with install steps and current status only ([#119](https://github.com/gettakaro/connectors/issues/119)) ([49cd5cb](https://github.com/gettakaro/connectors/commit/49cd5cb7c4a82d7670f8650dcf4be2e0e7fbb5f6))

## 1.0.0 (2026-09-14)


### Features

* **zomboid:** add Project Zomboid Takaro connector ([#96](https://github.com/gettakaro/connectors/issues/96)) ([63b2616](https://github.com/gettakaro/connectors/commit/63b261617c53591e980f1688e95e6e97a1fb68e7))


### Bug Fixes

* **zomboid:** keep dead players online and reformat README ([#98](https://github.com/gettakaro/connectors/issues/98)) ([10a1f81](https://github.com/gettakaro/connectors/commit/10a1f817c4fa2550d4105b89b4c67941e66e50b8))
* **zomboid:** record player-disconnected in Takaro ([#99](https://github.com/gettakaro/connectors/issues/99)) ([a362647](https://github.com/gettakaro/connectors/commit/a3626475b74605ac9d7c40b37ed81e919c1c62e3))

## [Unreleased]

### Added — M2 (remaining actions + events + repo integration)

- **All 17 actions implemented** — the five M2 actions no longer throw
  `UnsupportedOperationException`:
  - `shutdown` → `GameServer.rcon("quit")` (the `QuitCommand` path).
  - `listItems` → `ScriptManager.getAllItems()` mapped to
    `{code=fullName, name=displayName, description=displayCategory}`, de-duplicated
    by code and cached ~10 min (5092 `Base.*` items on the live 42.20.4 server).
  - `getPlayerInventory` → `ItemContainer.getItems()` grouped by `getFullType()`
    (summed counts, `quality=condition/conditionMax`).
  - `listEntities` → static `Zombie` + `ScriptManager.getAllGameEntityTemplates()`
    (`GameEntityTemplate`) + `getAllVehicleScripts()` (`VehicleScript`)
    (242 entries on the live server).
  - `listLocations` → safehouses from the static `SafeHouse.safehouseList`
    (empty on a world with no claimed safehouses).
- **Events `entity-killed` and `log` implemented:**
  - `entity-killed` — Advice on `IsoZombie.onKilled`, emitted only when the killer
    is an `IsoPlayer`; `entity="Zombie"`, `weapon=HandWeapon.getFullType()`.
    Token-bucket rate-limited (20/s, burst 50) with a single count-only drop
    warning.
  - `log` — `EventManager.registerCallback(IEventController)` forwarding
    `process(String)`, plus an Advice on the `ZLogger.write(String,String,boolean)`
    funnel filtered to the `user` logger. Off unless `logEvents=true`;
    rate-limited.
- `TokenBucket` rate limiter and `Catalog` (item-catalogue / inventory transforms)
  with unit tests (10 new tests; 57 total).
- `debugCatalog` config flag logs `listItems`/`listEntities`/`listLocations` sizes
  once at start (a server-side catalogue check when no Takaro REST driver exists).
- **Repo integration (shippable):** registered in `dev-servers`
  (`deploy-connector.sh zomboid`, registry row, env-var config), CI workflow
  `zomboid.yml` (JDK 25, SteamCMD jar staging with sha-keyed cache),
  release-please package `zomboid@0.0.0`, `justfile` targets,
  `scripts/build-release.sh`, and the `takaro-zomboid-engineer` skill.

### Added — M1 (core lift + milestone-1 surface)

- **`core/` module** lifted from `minecraft/core` (package
  `io.takaro.zomboid.core`), a WebSocket connector that speaks the Takaro
  protocol over Java-WebSocket + Gson. Three behavioural fixes over the
  Minecraft original:
  - application-level `ping` → `pong` heartbeat (previously fell through to
    "unknown message type");
  - tolerant `gameId` extraction from flat `{gameId}`, nested
    `{player:{gameId}}` / `{playerRef:{gameId}}`, JSON-string args, `{}` and
    `[]`;
  - a 10 s timeout on main-thread actions so a stalled game loop cannot hang a
    Takaro request forever.
  - `PlayerInfo` platform prefix set to `steam:`.
  - `GameAdapter.onConnectionEstablished()` hook so the adapter can re-seed its
    player registry silently on every (re)connect.
- **`agent/` module** — a `-javaagent` (`Premain-Class`) that instruments the
  Project Zomboid B42 (42.20.4) server JVM with ByteBuddy 1.18.13:
  - **Actions:** `testReachability`, `getPlayers`, `getPlayer`,
    `getPlayerLocation`, `sendMessage` (global + targeted),
    `executeConsoleCommand`, `kickPlayer`, `banPlayer`, `unbanPlayer`,
    `listBans`, `teleportPlayer`, `giveItem`.
  - **Events:** `player-connected`, `player-disconnected`, `chat-message`,
    `player-death`.
  - Actions reserved for M2 (`shutdown`, `listItems`, `getPlayerInventory`,
    `listEntities`, `listLocations`) return a clean protocol error rather than
    hanging.
  - Connector starts from the first `RCONServer.update()` tick (not from
    `premain`, which runs three times per container start), on the game main
    thread, after the game classes are loaded. Hooks fail loud via
    first-invocation sentinels and a tick watchdog.
  - Timed bans are tracked in `Takaro/bans.json` and expired by the reconciler
    (Project Zomboid has no native ban expiry).

[Unreleased]: https://github.com/gettakaro/connectors/compare/main...HEAD
