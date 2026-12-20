# Changelog

## [0.12.2](https://github.com/gettakaro/connectors/compare/vein-v0.12.1...vein-v0.12.2) (2026-12-20)


### Bug Fixes

* **vein:** report players as disconnected when the server stops ([#1385](https://github.com/gettakaro/connectors/issues/1385)) ([b3e6a44](https://github.com/gettakaro/connectors/commit/b3e6a444a0616df6a36f7a0306357e1f60ad98ee))
* **vein:** support server build 27535638 (0.026h3) ([#1379](https://github.com/gettakaro/connectors/issues/1379)) ([d7a0dc6](https://github.com/gettakaro/connectors/commit/d7a0dc6bb21ab3dcb100988b89d56b8e3070208d))

## [0.12.1](https://github.com/gettakaro/connectors/compare/vein-v0.12.0...vein-v0.12.1) (2026-12-18)


### Bug Fixes

* **vein:** support server build 27466189 (0.026h2) ([#1331](https://github.com/gettakaro/connectors/issues/1331)) ([70d3134](https://github.com/gettakaro/connectors/commit/70d313480d9e71f681130d0db1ac2b51cf51ce3e))

## [0.12.0](https://github.com/gettakaro/connectors/compare/vein-v0.11.2...vein-v0.12.0) (2026-12-14)


### Features

* **vein:** push live player positions ([#944](https://github.com/gettakaro/connectors/issues/944)) ([ebed8ca](https://github.com/gettakaro/connectors/commit/ebed8ca7b33605f7b018f1cb2d77452d34066292))

## [0.11.2](https://github.com/gettakaro/connectors/compare/vein-v0.11.1...vein-v0.11.2) (2026-12-06)


### Documentation

* say which server OS was tested, not OS-only ([#1035](https://github.com/gettakaro/connectors/issues/1035)) ([5ddf7ca](https://github.com/gettakaro/connectors/commit/5ddf7ca493260b503ef7ec949f973460e44ed622))

## [0.11.1](https://github.com/gettakaro/connectors/compare/vein-v0.11.0...vein-v0.11.1) (2026-11-26)


### Bug Fixes

* **vein:** answer no location instead of an error while a player is on the character screen ([#999](https://github.com/gettakaro/connectors/issues/999)) ([1fab367](https://github.com/gettakaro/connectors/commit/1fab3675b328de8faf3b466b22504cda8aee6e68))

## [0.11.0](https://github.com/gettakaro/connectors/compare/vein-v0.10.0...vein-v0.11.0) (2026-11-23)


### Features

* **vein:** report player skills as progression ([#807](https://github.com/gettakaro/connectors/issues/807)) ([9efd937](https://github.com/gettakaro/connectors/commit/9efd9378b9edc3b8e745f289b91da1af75365c41))

## [0.10.0](https://github.com/gettakaro/connectors/compare/vein-v0.9.0...vein-v0.10.0) (2026-11-12)


### Features

* **vein:** reconnect within a second after an established connection drops ([#883](https://github.com/gettakaro/connectors/issues/883)) ([2029df8](https://github.com/gettakaro/connectors/commit/2029df8ffade6c754b24940dd83e51a36fd4c1ed))


### Miscellaneous Chores

* license connectors under AGPL-3.0 ([#820](https://github.com/gettakaro/connectors/issues/820)) ([2da9b8e](https://github.com/gettakaro/connectors/commit/2da9b8e10709398871f1bdf7310fc7ab0d8d543c))


### Documentation

* one README layout for every connector ([#703](https://github.com/gettakaro/connectors/issues/703)) ([1b4955d](https://github.com/gettakaro/connectors/commit/1b4955d01385777ea8db589c52adf5eec20173f9))
* shorten every connector README to install steps and the works table ([#740](https://github.com/gettakaro/connectors/issues/740)) ([06696b3](https://github.com/gettakaro/connectors/commit/06696b39af9c7495c3d680dea7870c40607c1be6))

## [0.9.0](https://github.com/gettakaro/connectors/compare/vein-v0.8.0...vein-v0.9.0) (2026-10-30)


### Features

* **vein:** show the server chat name as the sender of Takaro messages ([#701](https://github.com/gettakaro/connectors/issues/701)) ([5c574cd](https://github.com/gettakaro/connectors/commit/5c574cd4cc67107d1da23307b10b8041edeecdb6))

## [0.8.0](https://github.com/gettakaro/connectors/compare/vein-v0.7.0...vein-v0.8.0) (2026-10-26)


### Features

* **vein:** report the game profile and connector identity to Takaro ([#559](https://github.com/gettakaro/connectors/issues/559)) ([4b6ef44](https://github.com/gettakaro/connectors/commit/4b6ef44e3d6f4cc443a22d5a7ce9f6c528a5f1ba))


### Bug Fixes

* **vein:** keep a player connected when the game swaps their player state ([#642](https://github.com/gettakaro/connectors/issues/642)) ([730740a](https://github.com/gettakaro/connectors/commit/730740ac35ae0851cec2b0face84d024db558aa1))
* **vein:** report no player location while on the character screen ([#626](https://github.com/gettakaro/connectors/issues/626)) ([0811a7d](https://github.com/gettakaro/connectors/commit/0811a7d89a6d32b713cce1db539bce3dab1ccb9f))


### Miscellaneous Chores

* **vein:** research native and silent chat commands (off-by-default probe) ([#599](https://github.com/gettakaro/connectors/issues/599)) ([44954c9](https://github.com/gettakaro/connectors/commit/44954c9b146748dbb41f44891135df6552b00bdf))


### Documentation

* **vein:** describe the two-file install everywhere and refresh the README checks ([#590](https://github.com/gettakaro/connectors/issues/590)) ([cdbdfe0](https://github.com/gettakaro/connectors/commit/cdbdfe0fee9fad3d9df261fce396c3f4a306988a))

## [0.7.0](https://github.com/gettakaro/connectors/compare/vein-v0.6.0...vein-v0.7.0) (2026-10-18)


### Features

* **vein:** declare the map as a protocol v1 Dimension instead of shipping client tiles ([#489](https://github.com/gettakaro/connectors/issues/489)) ([800e79f](https://github.com/gettakaro/connectors/commit/800e79f5b6d8bbcc92668036c92886a3f647fa54))


### Bug Fixes

* **vein:** apply TAKARO_PROTOCOL on save and align its docs ([#515](https://github.com/gettakaro/connectors/issues/515)) ([5ee9fb4](https://github.com/gettakaro/connectors/commit/5ee9fb4556e55db4e366395e5797879627b48fe6))
* **vein:** keep the config in one file the connector creates ([#463](https://github.com/gettakaro/connectors/issues/463)) ([24c76cc](https://github.com/gettakaro/connectors/commit/24c76cc3103f0af537e0cf875fb2c8e5bc3c1ba1))

## [0.6.0](https://github.com/gettakaro/connectors/compare/vein-v0.5.0...vein-v0.6.0) (2026-10-11)


### Features

* **vein:** ship takaro.cfg and apply token changes without a restart ([#434](https://github.com/gettakaro/connectors/issues/434)) ([2a74b0f](https://github.com/gettakaro/connectors/commit/2a74b0f57a362e742a2e213ff9f1668176f3e800))

## [0.5.0](https://github.com/gettakaro/connectors/compare/vein-v0.4.1...vein-v0.5.0) (2026-10-10)


### Features

* **vein:** install on any Linux panel with three files (libsteam.so loader, takaro.cfg, console status) ([#428](https://github.com/gettakaro/connectors/issues/428)) ([5e0877c](https://github.com/gettakaro/connectors/commit/5e0877c61ccd9b3393826346ad0916037388bd67))

## [0.4.1](https://github.com/gettakaro/connectors/compare/vein-v0.4.0...vein-v0.4.1) (2026-10-08)


### Bug Fixes

* **vein:** report one player-connected per join and cap plugin.log ([#402](https://github.com/gettakaro/connectors/issues/402)) ([f1cd903](https://github.com/gettakaro/connectors/commit/f1cd903a2338c78f45d20ae5d45e2a57f3a71971))

## [0.4.0](https://github.com/gettakaro/connectors/compare/vein-v0.3.1...vein-v0.4.0) (2026-10-05)


### Features

* **vein:** support server build 25708939 (0.025h2) and fix live-test defects ([#364](https://github.com/gettakaro/connectors/issues/364)) ([201b49b](https://github.com/gettakaro/connectors/commit/201b49b454475854db6d001336ff1eb6b24bb57c))

## [0.3.1](https://github.com/gettakaro/connectors/compare/vein-v0.3.0...vein-v0.3.1) (2026-09-29)


### Documentation

* **vein:** record native v0.3.0 verification in the works table ([#336](https://github.com/gettakaro/connectors/issues/336)) ([02ffc2d](https://github.com/gettakaro/connectors/commit/02ffc2d3fc92e0243be8a1f06dd199afd2a88a0b))

## [0.3.0](https://github.com/gettakaro/connectors/compare/vein-v0.2.3...vein-v0.3.0) (2026-09-29)


### Features

* **vein:** connect the Linux plugin directly to Takaro ([#299](https://github.com/gettakaro/connectors/issues/299)) ([d6141aa](https://github.com/gettakaro/connectors/commit/d6141aa7a18d1ea7a58f24a0be86a936dd5a193b))

## [0.2.3](https://github.com/gettakaro/connectors/compare/vein-v0.2.2...vein-v0.2.3) (2026-09-23)


### Documentation

* **vein:** fix release download link ([#262](https://github.com/gettakaro/connectors/issues/262)) ([f4b0d45](https://github.com/gettakaro/connectors/commit/f4b0d45260cd3f75099d6be6b17d45915f971301))

## [0.2.2](https://github.com/gettakaro/connectors/compare/vein-v0.2.1...vein-v0.2.2) (2026-09-22)


### Documentation

* make connector READMEs the source of takaro.io game docs ([#218](https://github.com/gettakaro/connectors/issues/218)) ([b45d6cd](https://github.com/gettakaro/connectors/commit/b45d6cd682a61b11d485b1724e79b1e0b61e5305))

## [0.2.1](https://github.com/gettakaro/connectors/compare/vein-v0.2.0...vein-v0.2.1) (2026-09-17)


### Bug Fixes

* **vein:** release packaging and install docs ([#185](https://github.com/gettakaro/connectors/issues/185)) ([eb85b8d](https://github.com/gettakaro/connectors/commit/eb85b8daf3a87341e1ed4da142579b8e7f8be5de))

## [0.2.0](https://github.com/gettakaro/connectors/compare/vein-v0.1.0...vein-v0.2.0) (2026-09-17)


### Features

* **vein:** VEIN connector (LD_PRELOAD plugin + sidecar) ([#182](https://github.com/gettakaro/connectors/issues/182)) ([da272a2](https://github.com/gettakaro/connectors/commit/da272a2d58223eb36af84ccefa645eae72fd32e4))

## 0.1.0 (2026-09-17)

### Features

* **vein:** initial VEIN connector — `libtakaro-vein.so` (LD_PRELOAD native plugin for the Linux
  dedicated server, resolving the game's own code by symbol table / depot symbols / signature scan
  and serving a loopback HTTP API) plus a TypeScript sidecar speaking the Takaro Generic Connector
  Protocol. Players, positions, inventories, items, entities, chat, broadcasts and whispers,
  gives, teleports, kicks, timed and permanent bans, shutdown, a connector-provided console
  command set, and the join/leave/chat/death/kill events. See README.md for what is proven and
  what is not.
* **vein:** guaranteed event delivery across a Takaro outage — every game event is held until
  Takaro's heartbeat confirms it arrived, and anything unconfirmed when the socket dies is re-sent
  in order after the reconnect.
* **vein:** the plugin self-checks every resolved game address at load; a feature a game update
  broke reports `degraded` in `/health` and in Takaro's reachability reason while the server and
  every other feature keep running.
* **vein:** the connector restarts itself into the game container's new network namespace after a
  game-container restart (`SIDECAR_EXIT_AFTER_UNREACHABLE_MS`), and lifts timed bans itself at
  expiry because the game has no ban expiry of its own.

### Bug Fixes

* **vein:** kill events are attributed from the game's own damage instigator instead of "the only
  player online", so the AI's kills among itself are no longer reported as player kills, and every
  kill event carries the killer's held item as the required `weapon` string (`unknown` when nothing
  identifiable was held, `debug` for a debug-endpoint kill).
* **vein:** a fall or drowning death no longer reports the victim as their own attacker; the cause
  is carried in the death message instead.
* **vein:** items VEIN stores as one object per unit (corn, MREs, insulin, jambalaya) are handled
  correctly — a give of N delivers N objects instead of one, and the inventory reports one row per
  item with the units summed instead of N rows of one.
* **vein:** the inventory is read from the character's own inventory component on the controller's
  pawn, so corpse containers and the offline-character cache can no longer be picked up, and a
  player with no character answers "no character" instead of an empty inventory.
