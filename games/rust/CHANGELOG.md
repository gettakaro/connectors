# Changelog

## [0.8.4](https://github.com/gettakaro/connectors/compare/rust-v0.8.3...rust-v0.8.4) (2027-01-01)


### Documentation

* no operating system where a connector works on both ([#1488](https://github.com/gettakaro/connectors/issues/1488)) ([a492100](https://github.com/gettakaro/connectors/commit/a49210001848ded3ae854e2a5af0f50076da7e5b))

## [0.8.3](https://github.com/gettakaro/connectors/compare/rust-v0.8.2...rust-v0.8.3) (2026-12-31)


### Bug Fixes

* **rust:** keep staff status, bans and player events safe ([#1457](https://github.com/gettakaro/connectors/issues/1457)) ([75e650e](https://github.com/gettakaro/connectors/commit/75e650eb5b5b6e0c42be3c52d50b4bf3e6ef49f9))

## [0.8.2](https://github.com/gettakaro/connectors/compare/rust-v0.8.1...rust-v0.8.2) (2026-12-25)


### Bug Fixes

* **rust:** keep a teleport just under the ground from killing the player ([#1453](https://github.com/gettakaro/connectors/issues/1453)) ([7badcb4](https://github.com/gettakaro/connectors/commit/7badcb45c457d8cf22d0b207457bd538e286359c))
* **rust:** pin Carbon 2.0.274 ([#1450](https://github.com/gettakaro/connectors/issues/1450)) ([e26b621](https://github.com/gettakaro/connectors/commit/e26b6211d42fc63d0c5527150ef414b2c2d8a1a4))

## [0.8.1](https://github.com/gettakaro/connectors/compare/rust-v0.8.0...rust-v0.8.1) (2026-12-20)


### Bug Fixes

* **rust:** pin Carbon 2.0.273 ([#1390](https://github.com/gettakaro/connectors/issues/1390)) ([0f8b47d](https://github.com/gettakaro/connectors/commit/0f8b47d570e840cd273e9a170b557105254e6032))

## [0.8.0](https://github.com/gettakaro/connectors/compare/rust-v0.7.1...rust-v0.8.0) (2026-12-18)


### Features

* **rust:** target Rust build 27502668 ([#1354](https://github.com/gettakaro/connectors/issues/1354)) ([48622ab](https://github.com/gettakaro/connectors/commit/48622abcf209a0ff4623a9312a5367cfae7b2d5c))
* target Hytale 0.8.3 and Rust build 27466794 ([#1343](https://github.com/gettakaro/connectors/issues/1343)) ([2843ab1](https://github.com/gettakaro/connectors/commit/2843ab1d4b197c006a974e5439943df76dc61ee9))

## [0.7.1](https://github.com/gettakaro/connectors/compare/rust-v0.7.0...rust-v0.7.1) (2026-12-16)


### Bug Fixes

* **rust:** target Rust build 27387971 with Carbon 2.0.271 and pinned hooks ([#1259](https://github.com/gettakaro/connectors/issues/1259)) ([6bdeb98](https://github.com/gettakaro/connectors/commit/6bdeb986361ec107040686989b6a629cee521c94))

## [0.7.0](https://github.com/gettakaro/connectors/compare/rust-v0.6.4...rust-v0.7.0) (2026-12-14)


### Features

* **rust:** push live player positions ([#934](https://github.com/gettakaro/connectors/issues/934)) ([2b2b34f](https://github.com/gettakaro/connectors/commit/2b2b34f83dd7e7e05585cf0a42a2608a4318e56e))


### Documentation

* **rust:** state that the game has no player levels or skills ([#794](https://github.com/gettakaro/connectors/issues/794)) ([d70cc13](https://github.com/gettakaro/connectors/commit/d70cc13643b32dbd02a530fee578a6de419ca358))

## [0.6.4](https://github.com/gettakaro/connectors/compare/rust-v0.6.3...rust-v0.6.4) (2026-12-11)


### Bug Fixes

* **rust:** target Rust build 27241826 ([#1117](https://github.com/gettakaro/connectors/issues/1117)) ([17f79ab](https://github.com/gettakaro/connectors/commit/17f79abd69e6605631dfbb27576fae0c1d8101a7))

## [0.6.3](https://github.com/gettakaro/connectors/compare/rust-v0.6.2...rust-v0.6.3) (2026-12-06)


### Bug Fixes

* **rust:** target Rust build 27148878; report players kicked by shutdown ([#1068](https://github.com/gettakaro/connectors/issues/1068)) ([c7b5d82](https://github.com/gettakaro/connectors/commit/c7b5d821f729c602931f196996e1adaab448433e))


### Continuous Integration

* **rust:** stop failing unrelated pull requests when Steam moves the Rust build ([#843](https://github.com/gettakaro/connectors/issues/843)) ([fab611b](https://github.com/gettakaro/connectors/commit/fab611bb5993ddf7bdc469aac3ca24cdde4bb290))

## [0.6.2](https://github.com/gettakaro/connectors/compare/rust-v0.6.1...rust-v0.6.2) (2026-11-26)


### Bug Fixes

* **rust:** serve map tiles off the game thread ([#996](https://github.com/gettakaro/connectors/issues/996)) ([655a2f9](https://github.com/gettakaro/connectors/commit/655a2f965b7e6cfa66984bee512c3f09b0ff8fb1))
* **rust:** target Rust build 26864795 with Carbon 2.0.267 pinned by asset id ([#988](https://github.com/gettakaro/connectors/issues/988)) ([32f4e12](https://github.com/gettakaro/connectors/commit/32f4e123e1eb26b318bcfa9b31543feabf94139b))
* **rust:** target Rust build 26921919; authenticate asset-id downloads ([#1013](https://github.com/gettakaro/connectors/issues/1013)) ([5f3c4f6](https://github.com/gettakaro/connectors/commit/5f3c4f669ab64be9cc2516dc9b4019cde43a98db))

## [0.6.1](https://github.com/gettakaro/connectors/compare/rust-v0.6.0...rust-v0.6.1) (2026-11-22)


### Bug Fixes

* **rust:** target the Rust update build 26778019 with Carbon 2.0.266 ([#964](https://github.com/gettakaro/connectors/issues/964)) ([b0cd4df](https://github.com/gettakaro/connectors/commit/b0cd4df75bdca77ed326cc90976ab4b8cbefaf5e))

## [0.6.0](https://github.com/gettakaro/connectors/compare/rust-v0.5.0...rust-v0.6.0) (2026-11-12)


### Features

* **rust:** reconnect within 2 s after an established connection drops ([#878](https://github.com/gettakaro/connectors/issues/878)) ([c417e1a](https://github.com/gettakaro/connectors/commit/c417e1a48d2dbe737c57e46432765a16439a7336))


### Bug Fixes

* **rust:** target the Rust hotfix build 26498655 with Carbon 2.0.264 ([#832](https://github.com/gettakaro/connectors/issues/832)) ([143a728](https://github.com/gettakaro/connectors/commit/143a728848534ced74b20b9c07fe54c69144b32a))
* **rust:** target the Rust update build 26431843 with Carbon 2.0.264 ([#804](https://github.com/gettakaro/connectors/issues/804)) ([dd1b6f5](https://github.com/gettakaro/connectors/commit/dd1b6f5a9d8c0dddc32ba2c22b9e716455b01fcd))


### Documentation

* one README layout for every connector ([#703](https://github.com/gettakaro/connectors/issues/703)) ([1b4955d](https://github.com/gettakaro/connectors/commit/1b4955d01385777ea8db589c52adf5eec20173f9))
* shorten every connector README to install steps and the works table ([#740](https://github.com/gettakaro/connectors/issues/740)) ([06696b3](https://github.com/gettakaro/connectors/commit/06696b39af9c7495c3d680dea7870c40607c1be6))

## [0.5.0](https://github.com/gettakaro/connectors/compare/rust-v0.4.0...rust-v0.5.0) (2026-10-30)


### Features

* **rust:** show the configured server chat name on messages from Takaro ([#696](https://github.com/gettakaro/connectors/issues/696)) ([2e7603c](https://github.com/gettakaro/connectors/commit/2e7603cb76270d3fde61d81507fae36ad38417ba))

## [0.4.0](https://github.com/gettakaro/connectors/compare/rust-v0.3.0...rust-v0.4.0) (2026-10-26)


### Features

* **rust:** speak protocol v1 and report the game profile, connector identity and game icon ([#560](https://github.com/gettakaro/connectors/issues/560)) ([ac71cb1](https://github.com/gettakaro/connectors/commit/ac71cb198d759babf8723766d24cc3f70438133e))


### Bug Fixes

* **rust:** list the animals in listEntities again ([#635](https://github.com/gettakaro/connectors/issues/635)) ([0973db3](https://github.com/gettakaro/connectors/commit/0973db3b4a9b26582e8e8cdaee33bb90d68cc630))
* **rust:** name the map Dimension and drop the fake (0, 0, 0) in getPlayerLocation on v1 ([#622](https://github.com/gettakaro/connectors/issues/622)) ([57aed47](https://github.com/gettakaro/connectors/commit/57aed47dd3ad71afeec38f363393ba1332f3cd50))
* **rust:** target the 2026-10-22 Rust update build 26139947 ([#629](https://github.com/gettakaro/connectors/issues/629)) ([1918a20](https://github.com/gettakaro/connectors/commit/1918a20435535e11b834a788da5e007ddffe5d7a))


### Documentation

* **rust:** fix the download step and the downloads-page requirements ([#583](https://github.com/gettakaro/connectors/issues/583)) ([20c45ec](https://github.com/gettakaro/connectors/commit/20c45ec5e3c4565f98518e877d168002b25e2a58))


### Continuous Integration

* **rust:** boot the pinned server and Carbon in the release workflow's verify leg ([#598](https://github.com/gettakaro/connectors/issues/598)) ([19415d5](https://github.com/gettakaro/connectors/commit/19415d5f8eebdba8e17a666d9dbdb541df2cf28b))

## [0.3.0](https://github.com/gettakaro/connectors/compare/rust-v0.2.0...rust-v0.3.0) (2026-10-18)


### Features

* **rust:** serve the world map through getMapInfo and getMapTile ([#482](https://github.com/gettakaro/connectors/issues/482)) ([e033d64](https://github.com/gettakaro/connectors/commit/e033d649bbfd63311e645841969270d9dc948f62))


### Bug Fixes

* **rust:** keep the config in one file the connector creates ([#466](https://github.com/gettakaro/connectors/issues/466)) ([5d2234c](https://github.com/gettakaro/connectors/commit/5d2234c26fc9ab756cbc2bc3232c6648764defab))
* **rust:** mark the staging-only map rows and state one render time ([#506](https://github.com/gettakaro/connectors/issues/506)) ([db4d50a](https://github.com/gettakaro/connectors/commit/db4d50ad462326801da814c4efcc0505a6586d1c))
* **rust:** target the 2026-10-13 Rust update build 25902425 ([#514](https://github.com/gettakaro/connectors/issues/514)) ([98be1d2](https://github.com/gettakaro/connectors/commit/98be1d2fa3a0615f249ade1d6457a9ccbd605d27))

## [0.2.0](https://github.com/gettakaro/connectors/compare/rust-v0.1.4...rust-v0.2.0) (2026-10-11)


### Features

* **rust:** read TakaroConnector.json and apply token changes without a restart ([#435](https://github.com/gettakaro/connectors/issues/435)) ([4da788b](https://github.com/gettakaro/connectors/commit/4da788bc064268703b43468287e93e35062134f9))

## [0.1.4](https://github.com/gettakaro/connectors/compare/rust-v0.1.3...rust-v0.1.4) (2026-10-10)


### Bug Fixes

* **rust:** target the 2026-10-09 Rust update build 25823813 ([#423](https://github.com/gettakaro/connectors/issues/423)) ([ee43910](https://github.com/gettakaro/connectors/commit/ee43910227ce120ed93aba91764ba329d25479af))

## [0.1.3](https://github.com/gettakaro/connectors/compare/rust-v0.1.2...rust-v0.1.3) (2026-10-07)


### Bug Fixes

* **rust:** never send NPCs as Takaro players; full identity on ban entries ([#370](https://github.com/gettakaro/connectors/issues/370)) ([faeb6fc](https://github.com/gettakaro/connectors/commit/faeb6fc95c5056b2ac041f457a0f61efee6c5058))
* **rust:** target the 2026-10-07 Rust hotfix build 25773132 ([#394](https://github.com/gettakaro/connectors/issues/394)) ([8fd4db4](https://github.com/gettakaro/connectors/commit/8fd4db4d8d119454e31b0e284212972e7e4e1e5b))

## [0.1.2](https://github.com/gettakaro/connectors/compare/rust-v0.1.1...rust-v0.1.2) (2026-10-05)


### Bug Fixes

* **rust:** target the 2026-10-02 Rust hotfix build 25681086 ([#355](https://github.com/gettakaro/connectors/issues/355)) ([79c8023](https://github.com/gettakaro/connectors/commit/79c80239506ccedf9759378b312897a70100abd9))

## [0.1.1](https://github.com/gettakaro/connectors/compare/rust-v0.1.0...rust-v0.1.1) (2026-10-01)


### Bug Fixes

* **rust:** restore timed bans, reply before shutdown, target the 2026-10-01 Rust update ([#346](https://github.com/gettakaro/connectors/issues/346)) ([4e85099](https://github.com/gettakaro/connectors/commit/4e85099670420318da88e75892f2e01e5f8d5513))

## [0.1.0](https://github.com/gettakaro/connectors/compare/rust-v0.0.5...rust-v0.1.0) (2026-09-22)


### Features

* **maintenance:** exact Steam targets for the remaining connectors — [#148](https://github.com/gettakaro/connectors/issues/148) phase 2 ([#249](https://github.com/gettakaro/connectors/issues/249)) ([7e5481b](https://github.com/gettakaro/connectors/commit/7e5481be878f4617297afaba121f136fea544c94))


### Miscellaneous Chores

* retire the legacy per-game compose files in favour of dev-servers ([#146](https://github.com/gettakaro/connectors/issues/146)) ([1f20486](https://github.com/gettakaro/connectors/commit/1f20486e470230c3c5ebb531f5827aa94ae4ba67))


### Documentation

* make connector READMEs the source of takaro.io game docs ([#218](https://github.com/gettakaro/connectors/issues/218)) ([b45d6cd](https://github.com/gettakaro/connectors/commit/b45d6cd682a61b11d485b1724e79b1e0b61e5305))

## [0.0.5](https://github.com/gettakaro/connectors/compare/rust-v0.0.4...rust-v0.0.5) (2026-09-16)


### Miscellaneous Chores

* **main:** release rust 0.0.4 ([#132](https://github.com/gettakaro/connectors/issues/132)) ([ae0b3ec](https://github.com/gettakaro/connectors/commit/ae0b3ec001f6983539d94eb9c28b91db5dd1ee11))
* **main:** release rust 0.0.4 ([#133](https://github.com/gettakaro/connectors/issues/133)) ([1f39b3d](https://github.com/gettakaro/connectors/commit/1f39b3dd0b968b62a42e659aa61ef7ac3359b52a))
* **rust:** repair release manifest and changelog after duplicate 0.0.4 release PR ([#134](https://github.com/gettakaro/connectors/issues/134)) ([d158c4a](https://github.com/gettakaro/connectors/commit/d158c4aca21d7ca16dd6df2916437e50b5254f7d))

## [0.0.4](https://github.com/gettakaro/connectors/compare/rust-v0.0.3...rust-v0.0.4) (2026-09-15)


### Bug Fixes

* **rust:** honour ban expiry and report it in listBans ([#128](https://github.com/gettakaro/connectors/issues/128)) ([bdcd411](https://github.com/gettakaro/connectors/commit/bdcd4114594c0e7fdffc79474a97b743ae5db118))


### Code Refactoring

* move connectors under games/&lt;game&gt;/ with a dedicated mod/ folder per game ([#112](https://github.com/gettakaro/connectors/issues/112)) ([fb03711](https://github.com/gettakaro/connectors/commit/fb03711d2bbd2cc45463f9963961adceebbee32b))


### Documentation

* **rust:** README with install steps and current status only ([#120](https://github.com/gettakaro/connectors/issues/120)) ([90c1428](https://github.com/gettakaro/connectors/commit/90c1428f7b1ee3692241bc04ef42669311549cbb))

## [0.0.3](https://github.com/gettakaro/connectors/compare/rust-v0.0.2...rust-v0.0.3) (2026-05-30)


### Miscellaneous Chores

* **deps:** pin dependencies ([be404f6](https://github.com/gettakaro/connectors/commit/be404f652951b72ca7dee4c20933fda5f420741c))
* **deps:** update ubuntu docker tag to v26 ([#45](https://github.com/gettakaro/connectors/issues/45)) ([4ffc306](https://github.com/gettakaro/connectors/commit/4ffc3066cccd13f90716dcfecfc2f8489a9f6bdb))


### Continuous Integration

* automate connector releases with conventional commits ([#4](https://github.com/gettakaro/connectors/issues/4)) ([69e1a43](https://github.com/gettakaro/connectors/commit/69e1a4320ebf2d90f77746c05b619e9b77d014c8))
