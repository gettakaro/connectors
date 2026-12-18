# Changelog

## [0.12.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.11.0...minecraft-v0.12.0) (2026-12-18)


### Features

* **minecraft:** add Fabric 26.4.1 target ([#1338](https://github.com/gettakaro/connectors/issues/1338)) ([449e976](https://github.com/gettakaro/connectors/commit/449e976cf56436dec299a4b3bf5905d3f2c52c36))

## [0.11.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.10.0...minecraft-v0.11.0) (2026-12-14)


### Features

* **minecraft:** push live player positions ([#938](https://github.com/gettakaro/connectors/issues/938)) ([e15bfef](https://github.com/gettakaro/connectors/commit/e15bfef32fdc424e798ecf31718e968883c3c46e))

## [0.10.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.9.0...minecraft-v0.10.0) (2026-12-11)


### Features

* **minecraft:** add Fabric 26.4 target ([#1108](https://github.com/gettakaro/connectors/issues/1108)) ([0bdd910](https://github.com/gettakaro/connectors/commit/0bdd910111861815310db89899e1f0e499e98294))

## [0.9.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.8.0...minecraft-v0.9.0) (2026-11-23)


### Features

* **minecraft:** report the XP level as player progression ([#803](https://github.com/gettakaro/connectors/issues/803)) ([203587e](https://github.com/gettakaro/connectors/commit/203587edfcb2616ac642d25d315330ba6cf8d190))

## [0.8.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.7.0...minecraft-v0.8.0) (2026-11-12)


### Features

* **minecraft:** reconnect within about 2 s after an established connection drops ([#886](https://github.com/gettakaro/connectors/issues/886)) ([847f539](https://github.com/gettakaro/connectors/commit/847f53900d891b3e70fb9c8f921e526c5b400593))
* **minecraft:** serve modded item icons from mod jars ([#846](https://github.com/gettakaro/connectors/issues/846)) ([15387ac](https://github.com/gettakaro/connectors/commit/15387ac4b0ef3b07155c2639a21c81a708d66896))


### Documentation

* one README layout for every connector ([#703](https://github.com/gettakaro/connectors/issues/703)) ([1b4955d](https://github.com/gettakaro/connectors/commit/1b4955d01385777ea8db589c52adf5eec20173f9))
* shorten every connector README to install steps and the works table ([#740](https://github.com/gettakaro/connectors/issues/740)) ([06696b3](https://github.com/gettakaro/connectors/commit/06696b39af9c7495c3d680dea7870c40607c1be6))

## [0.7.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.6.0...minecraft-v0.7.0) (2026-10-30)


### Features

* **minecraft:** show the configured server chat name on Takaro messages ([#697](https://github.com/gettakaro/connectors/issues/697)) ([54289ec](https://github.com/gettakaro/connectors/commit/54289ec3f7c08c236a8351b617ae869f7af34c98))

## [0.6.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.5.0...minecraft-v0.6.0) (2026-10-26)


### Features

* **minecraft:** report the game profile and connector identity to Takaro ([#554](https://github.com/gettakaro/connectors/issues/554)) ([6a647bf](https://github.com/gettakaro/connectors/commit/6a647bfb203dcb1d92fb54a5364cf3a754664e1f))


### Bug Fixes

* **minecraft:** report failed gives and teleports, lift expired timed bans ([#644](https://github.com/gettakaro/connectors/issues/644)) ([a81ee40](https://github.com/gettakaro/connectors/commit/a81ee4074ccc5d4d938fd98bfbd4c6a922fd22a9))


### Documentation

* **minecraft:** re-verify the README on Fabric, Paper and NeoForge ([#593](https://github.com/gettakaro/connectors/issues/593)) ([5ec7e21](https://github.com/gettakaro/connectors/commit/5ec7e215253cf1b8063441451ccf964ad6f55637))

## [0.5.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.4.0...minecraft-v0.5.0) (2026-10-18)


### Features

* **minecraft:** world map from the server's region files over Takaro protocol v1 ([#487](https://github.com/gettakaro/connectors/issues/487)) ([0cf3e7e](https://github.com/gettakaro/connectors/commit/0cf3e7e568a6ea2c3ee20938015af1a7ca30acea))


### Bug Fixes

* **minecraft:** keep the config in one file the connector creates ([#465](https://github.com/gettakaro/connectors/issues/465)) ([d032ccf](https://github.com/gettakaro/connectors/commit/d032ccff02538a5ce5071e35dc1fe50443a7a502))
* **minecraft:** list the map switch in the config files and README ([#502](https://github.com/gettakaro/connectors/issues/502)) ([3a57b18](https://github.com/gettakaro/connectors/commit/3a57b1801b5a277fbced9a6773ac3fd181cff369))

## [0.4.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.3.0...minecraft-v0.4.0) (2026-10-11)


### Features

* **minecraft:** pick up config file changes without a restart and default the Takaro URL ([#439](https://github.com/gettakaro/connectors/issues/439)) ([b9956b5](https://github.com/gettakaro/connectors/commit/b9956b5954deac78049ba150dad81543315e6579))

## [0.3.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.2.0...minecraft-v0.3.0) (2026-10-07)


### Features

* **minecraft:** add Fabric 26.3 target ([#260](https://github.com/gettakaro/connectors/issues/260)) ([f57ae8a](https://github.com/gettakaro/connectors/commit/f57ae8a73697e3b2e0939f783030b138e284f1ef))


### Bug Fixes

* **minecraft:** send the XUID of Geyser/Floodgate Bedrock players as xboxLiveId ([#375](https://github.com/gettakaro/connectors/issues/375)) ([6ceab0c](https://github.com/gettakaro/connectors/commit/6ceab0ca68a2e926efda9c5fba26dda38d4b351d))

## [0.2.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.1.1...minecraft-v0.2.0) (2026-09-21)


### Features

* **minecraft:** multiversion targets and portable maintenance — [#148](https://github.com/gettakaro/connectors/issues/148) phase 1 ([#239](https://github.com/gettakaro/connectors/issues/239)) ([c53b1d3](https://github.com/gettakaro/connectors/commit/c53b1d3b9aa6b5ade55abf5790d81a64ea283c3c))


### Miscellaneous Chores

* retire the legacy per-game compose files in favour of dev-servers ([#146](https://github.com/gettakaro/connectors/issues/146)) ([1f20486](https://github.com/gettakaro/connectors/commit/1f20486e470230c3c5ebb531f5827aa94ae4ba67))


### Documentation

* make connector READMEs the source of takaro.io game docs ([#218](https://github.com/gettakaro/connectors/issues/218)) ([b45d6cd](https://github.com/gettakaro/connectors/commit/b45d6cd682a61b11d485b1724e79b1e0b61e5305))

## [0.1.1](https://github.com/gettakaro/connectors/compare/minecraft-v0.1.0...minecraft-v0.1.1) (2026-09-16)


### Code Refactoring

* move connectors under games/&lt;game&gt;/ with a dedicated mod/ folder per game ([#112](https://github.com/gettakaro/connectors/issues/112)) ([fb03711](https://github.com/gettakaro/connectors/commit/fb03711d2bbd2cc45463f9963961adceebbee32b))


### Documentation

* **minecraft:** README with install steps and current status only ([#121](https://github.com/gettakaro/connectors/issues/121)) ([d176a78](https://github.com/gettakaro/connectors/commit/d176a78c6d7a4aebd6f90ae7e2e54871bdf2d48e))

## [0.1.0](https://github.com/gettakaro/connectors/compare/minecraft-v0.0.3...minecraft-v0.1.0) (2026-09-14)


### ⚠ BREAKING CHANGES

* **minecraft:** run the Fabric connector on Minecraft 26.2 (Java 25) ([#102](https://github.com/gettakaro/connectors/issues/102))

### Features

* **minecraft:** run the Fabric connector on Minecraft 26.2 (Java 25) ([#102](https://github.com/gettakaro/connectors/issues/102)) ([5be44de](https://github.com/gettakaro/connectors/commit/5be44de2775c4bc9f5c8b3ab6c23b38ad2ed9b92))

## [0.0.3](https://github.com/gettakaro/connectors/compare/minecraft-v0.0.2...minecraft-v0.0.3) (2026-06-05)


### Miscellaneous Chores

* **deps:** update itzg/minecraft-server docker digest to 90c8f84 ([#62](https://github.com/gettakaro/connectors/issues/62)) ([16531cc](https://github.com/gettakaro/connectors/commit/16531ccb1d0aae4081a257652945c16c63e41dea))
* **deps:** update itzg/minecraft-server docker digest to aedec59 ([#58](https://github.com/gettakaro/connectors/issues/58)) ([3007a0e](https://github.com/gettakaro/connectors/commit/3007a0e3fe98778619a33eb8c1e5b8326f55c1c9))
* **deps:** update itzg/minecraft-server docker digest to bf790e4 ([#53](https://github.com/gettakaro/connectors/issues/53)) ([519410e](https://github.com/gettakaro/connectors/commit/519410e0341f1596555c6fd36d51663f6f6baf78))
* **deps:** update itzg/minecraft-server docker digest to f29173c ([#64](https://github.com/gettakaro/connectors/issues/64)) ([2231382](https://github.com/gettakaro/connectors/commit/22313822a7476837a8a054887c8e11da47f9a877))
* **deps:** update minecraft platform ([#32](https://github.com/gettakaro/connectors/issues/32)) ([18c822b](https://github.com/gettakaro/connectors/commit/18c822b80feaa21dccd8d1e2cbfcccee6c7d23cc))

## [0.0.2](https://github.com/gettakaro/connectors/compare/minecraft-v0.0.1...minecraft-v0.0.2) (2026-05-30)


### Miscellaneous Chores

* **deps:** pin dependencies ([be404f6](https://github.com/gettakaro/connectors/commit/be404f652951b72ca7dee4c20933fda5f420741c))
* **deps:** update dependency com.google.code.gson:gson to v2.14.0 ([#23](https://github.com/gettakaro/connectors/issues/23)) ([d572608](https://github.com/gettakaro/connectors/commit/d572608bbc3581e107148c1ffa2c84be085fd717))
* **deps:** update dependency com.gradleup.shadow to v9.4.2 ([#24](https://github.com/gettakaro/connectors/issues/24)) ([d793f4a](https://github.com/gettakaro/connectors/commit/d793f4a8967adbf243b896e3fedc901f9eb7b445))
* **deps:** update dependency express to v4.22.2 ([#17](https://github.com/gettakaro/connectors/issues/17)) ([5f0e39c](https://github.com/gettakaro/connectors/commit/5f0e39cb263e6bd53f8acd13787e793978645478))
* **deps:** update dependency express to v5 ([#39](https://github.com/gettakaro/connectors/issues/39)) ([7057a7b](https://github.com/gettakaro/connectors/commit/7057a7b0a0425eaeaa88f3674e0e34d3078b8611))
* **deps:** update dependency mineflayer to v4.37.1 ([#27](https://github.com/gettakaro/connectors/issues/27)) ([0b99905](https://github.com/gettakaro/connectors/commit/0b99905c4c77c469bb6af88d587134d4678f8001))
* **deps:** update dependency org.apache.logging.log4j:log4j-api to v2.26.0 ([2337892](https://github.com/gettakaro/connectors/commit/23378924251ee80a506fe1b9e67dbfe016287014))
* **deps:** update dependency org.junit.jupiter:junit-jupiter to v5.14.4 ([c8b6440](https://github.com/gettakaro/connectors/commit/c8b6440aea637232598ac19812125ad014368704))
* **deps:** update dependency org.junit.jupiter:junit-jupiter to v6 ([#42](https://github.com/gettakaro/connectors/issues/42)) ([0b05d54](https://github.com/gettakaro/connectors/commit/0b05d542f0f248a6e8926720ce426239c0eee3e1))
* **deps:** update gradle to v9.5.1 ([#33](https://github.com/gettakaro/connectors/issues/33)) ([ac79ace](https://github.com/gettakaro/connectors/commit/ac79ace60d0565d831c57c4d3c9ec1273cd6d04a))
* **deps:** update minecraft platform ([8b58050](https://github.com/gettakaro/connectors/commit/8b58050e95eb221c54f3d066666d99ee0a186add))
* **deps:** update node.js to v24 ([#44](https://github.com/gettakaro/connectors/issues/44)) ([6b2623f](https://github.com/gettakaro/connectors/commit/6b2623fd4f57eb5eb949c7ba5d6cd89fef615fab))


### Continuous Integration

* automate connector releases with conventional commits ([#4](https://github.com/gettakaro/connectors/issues/4)) ([69e1a43](https://github.com/gettakaro/connectors/commit/69e1a4320ebf2d90f77746c05b619e9b77d014c8))
