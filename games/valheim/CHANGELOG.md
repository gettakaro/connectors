# Changelog

## [4.9.1](https://github.com/gettakaro/connectors/compare/valheim-v4.9.0...valheim-v4.9.1) (2027-01-01)


### Documentation

* no operating system where a connector works on both ([#1488](https://github.com/gettakaro/connectors/issues/1488)) ([a492100](https://github.com/gettakaro/connectors/commit/a49210001848ded3ae854e2a5af0f50076da7e5b))

## [4.9.0](https://github.com/gettakaro/connectors/compare/valheim-v4.8.1...valheim-v4.9.0) (2026-12-11)


### Features

* **valheim:** push live player positions ([#935](https://github.com/gettakaro/connectors/issues/935)) ([3e61dc2](https://github.com/gettakaro/connectors/commit/3e61dc270b6c1946b017327cc01a3c1473bf7559))


### Bug Fixes

* **valheim:** reuse the seq of an unsent position snapshot ([#1175](https://github.com/gettakaro/connectors/issues/1175)) ([6396967](https://github.com/gettakaro/connectors/commit/6396967ee757f5517e53630f54db7a43f5218702))


### Documentation

* say which server OS was tested, check platform wording in CI ([#1171](https://github.com/gettakaro/connectors/issues/1171)) ([b745e37](https://github.com/gettakaro/connectors/commit/b745e37a5f2df1e74e2a359cb6565c658438cb84))

## [4.8.1](https://github.com/gettakaro/connectors/compare/valheim-v4.8.0...valheim-v4.8.1) (2026-12-01)


### Bug Fixes

* **valheim:** target Steam build 27032955 (Valheim 1.0.32) ([#1033](https://github.com/gettakaro/connectors/issues/1033)) ([78f8935](https://github.com/gettakaro/connectors/commit/78f8935938ce7b856848265ff42567f3f1d4242c))


### Documentation

* say which server OS was tested, not OS-only ([#1035](https://github.com/gettakaro/connectors/issues/1035)) ([5ddf7ca](https://github.com/gettakaro/connectors/commit/5ddf7ca493260b503ef7ec949f973460e44ed622))

## [4.8.0](https://github.com/gettakaro/connectors/compare/valheim-v4.7.0...valheim-v4.8.0) (2026-11-26)


### Features

* **valheim:** add target for Steam build 26870897 (Valheim 1.0.30) ([#1006](https://github.com/gettakaro/connectors/issues/1006)) ([8a9cf34](https://github.com/gettakaro/connectors/commit/8a9cf3412ad4733d0743b34c00be58abb70e9ad2))


### Bug Fixes

* **valheim:** target Steam build 26949048 (Valheim 1.0.31) ([#1015](https://github.com/gettakaro/connectors/issues/1015)) ([37d9f60](https://github.com/gettakaro/connectors/commit/37d9f60cc76017d497805eef427f2169d9b7bf30))

## [4.7.0](https://github.com/gettakaro/connectors/compare/valheim-v4.6.1...valheim-v4.7.0) (2026-11-23)


### Features

* **valheim:** report player skills as progression tracks ([#798](https://github.com/gettakaro/connectors/issues/798)) ([f75594c](https://github.com/gettakaro/connectors/commit/f75594c0472b01511e5851c77259ffd76516522b))


### Bug Fixes

* **valheim:** end timed bans and leave creature gear out of the item list ([#978](https://github.com/gettakaro/connectors/issues/978)) ([7fa22f9](https://github.com/gettakaro/connectors/commit/7fa22f9c48939c06b24f9f694ebf911f9fd0aaa7))

## [4.6.1](https://github.com/gettakaro/connectors/compare/valheim-v4.6.0...valheim-v4.6.1) (2026-11-13)


### Bug Fixes

* **valheim:** never send an id as a ban name in listBans ([#920](https://github.com/gettakaro/connectors/issues/920)) ([fff18d9](https://github.com/gettakaro/connectors/commit/fff18d92301de963cafb740087f16dfdcba82ffb))

## [4.6.0](https://github.com/gettakaro/connectors/compare/valheim-v4.5.0...valheim-v4.6.0) (2026-11-13)


### Features

* **valheim:** reconnect within a second after an established connection drops ([#882](https://github.com/gettakaro/connectors/issues/882)) ([141b66d](https://github.com/gettakaro/connectors/commit/141b66d439b9d7b30c8f96a2ea8f946207ab2f57))


### Documentation

* one README layout for every connector ([#703](https://github.com/gettakaro/connectors/issues/703)) ([1b4955d](https://github.com/gettakaro/connectors/commit/1b4955d01385777ea8db589c52adf5eec20173f9))
* shorten every connector README to install steps and the works table ([#740](https://github.com/gettakaro/connectors/issues/740)) ([06696b3](https://github.com/gettakaro/connectors/commit/06696b39af9c7495c3d680dea7870c40607c1be6))

## [4.5.0](https://github.com/gettakaro/connectors/compare/valheim-v4.4.0...valheim-v4.5.0) (2026-10-30)


### Features

* **valheim:** add target for Steam build 26266951 (Valheim 1.0.21) ([#675](https://github.com/gettakaro/connectors/issues/675)) ([29b8a58](https://github.com/gettakaro/connectors/commit/29b8a582840ba2b852a8d95c6acf5e8015f4f420))


### Documentation

* **valheim:** use a version placeholder in the example zip name ([#663](https://github.com/gettakaro/connectors/issues/663)) ([c39b86b](https://github.com/gettakaro/connectors/commit/c39b86b822ef236f238b723d89cf275474e17027))

## [4.4.0](https://github.com/gettakaro/connectors/compare/valheim-v4.3.0...valheim-v4.4.0) (2026-10-26)


### Features

* **valheim:** list the notable places as map locations ([#632](https://github.com/gettakaro/connectors/issues/632)) ([e991f64](https://github.com/gettakaro/connectors/commit/e991f648844718da1498e4f4267e9a595c32e9b9))


### Bug Fixes

* **valheim:** keep the settings of an older version on upgrade ([#649](https://github.com/gettakaro/connectors/issues/649)) ([4869d71](https://github.com/gettakaro/connectors/commit/4869d71aa476a718303cd30503dd8a8ebde939bc))


### Documentation

* **valheim:** re-verify the README on Valheim 1.0.20 and add an upgrade guide ([#594](https://github.com/gettakaro/connectors/issues/594)) ([b024327](https://github.com/gettakaro/connectors/commit/b02432706aa3d560702e83f76d92b321986896c2))
* **valheim:** research native /takaro commands in the client companion ([#597](https://github.com/gettakaro/connectors/issues/597)) ([b7a003a](https://github.com/gettakaro/connectors/commit/b7a003a0403872ef14bd7249dfa92b816678bea9))


### Continuous Integration

* **valheim:** boot the pinned server with the built plugin in the release workflow's verify leg ([#609](https://github.com/gettakaro/connectors/issues/609)) ([c30ead8](https://github.com/gettakaro/connectors/commit/c30ead8f6587bbb67e497bafa571c32bccce2f93))

## [4.3.0](https://github.com/gettakaro/connectors/compare/valheim-v4.2.0...valheim-v4.3.0) (2026-10-21)


### Features

* **valheim:** add target for Steam build 25909431 (Valheim 1.0.20) ([#526](https://github.com/gettakaro/connectors/issues/526)) ([cd6e46a](https://github.com/gettakaro/connectors/commit/cd6e46a3a321a2817426281c818f3bf3fc95488f))
* **valheim:** protocol v1, Game Profile and the v1 world map ([#561](https://github.com/gettakaro/connectors/issues/561)) ([0785418](https://github.com/gettakaro/connectors/commit/0785418977cca501b9bb4d6f9b2bcc5ee40a3c9b))
* **valheim:** serve a world map through getMapInfo and getMapTile ([#486](https://github.com/gettakaro/connectors/issues/486)) ([59955ee](https://github.com/gettakaro/connectors/commit/59955ee95097d810787d16dd4d0468fc274e13b0))


### Bug Fixes

* **valheim:** keep the config in one file the connector creates ([#459](https://github.com/gettakaro/connectors/issues/459)) ([70d73df](https://github.com/gettakaro/connectors/commit/70d73df9207d5af3f4054be531a77f75a0f736e0))
* **valheim:** mark the staging-only map as not yet verified on takaro.io ([#507](https://github.com/gettakaro/connectors/issues/507)) ([e596500](https://github.com/gettakaro/connectors/commit/e596500de29f23c5a9a8ac0b97ee77d1d56e75ff))

## [4.2.0](https://github.com/gettakaro/connectors/compare/valheim-v4.1.1...valheim-v4.2.0) (2026-10-11)


### Features

* **valheim:** ship takaro.cfg in the plugin folder and apply token changes without a restart ([#436](https://github.com/gettakaro/connectors/issues/436)) ([fdacdc2](https://github.com/gettakaro/connectors/commit/fdacdc26c56d6c3cefeacf759bbff1d5c3bc4fa7))

## [4.1.1](https://github.com/gettakaro/connectors/compare/valheim-v4.1.0...valheim-v4.1.1) (2026-10-08)


### Bug Fixes

* **valheim:** readable catalogue names for prefabs the game never translates ([#399](https://github.com/gettakaro/connectors/issues/399)) ([aa8bab1](https://github.com/gettakaro/connectors/commit/aa8bab109f9d674a9639430e72941d56a5c858e1))


### Miscellaneous Chores

* **valheim:** promote linux-1.0.17 to maintained ([#400](https://github.com/gettakaro/connectors/issues/400)) ([977f1b5](https://github.com/gettakaro/connectors/commit/977f1b5feec66ae32c04e383f09e4984ad7a5866))

## [4.1.0](https://github.com/gettakaro/connectors/compare/valheim-v4.0.0...valheim-v4.1.0) (2026-10-07)


### Features

* **valheim:** add target for Steam build 25730807 (Valheim 1.0.17) ([#387](https://github.com/gettakaro/connectors/issues/387)) ([c666e63](https://github.com/gettakaro/connectors/commit/c666e63ceb0ffea5b4c05df7b561c01e3660f5a2))


### Bug Fixes

* **valheim:** xboxLiveId for Xbox players, platform ids and real names on ban entries ([#372](https://github.com/gettakaro/connectors/issues/372)) ([5a969b7](https://github.com/gettakaro/connectors/commit/5a969b7dc2365df1bcfbf2097318ba5d95a27fdd))

## [4.0.0](https://github.com/gettakaro/connectors/compare/valheim-v3.1.0...valheim-v4.0.0) (2026-10-05)


### ⚠ BREAKING CHANGES

* **valheim:** server-only connector, drop the client companion ([#353](https://github.com/gettakaro/connectors/issues/353))

### Features

* **valheim:** add target for Steam build 25527701 ([#326](https://github.com/gettakaro/connectors/issues/326)) ([9c0c9da](https://github.com/gettakaro/connectors/commit/9c0c9da6b9d09aa78616320b56d348ca71ef26ec))
* **valheim:** server-only connector, drop the client companion ([#353](https://github.com/gettakaro/connectors/issues/353)) ([6763f05](https://github.com/gettakaro/connectors/commit/6763f054665e27f3ea3dad086e2a517f293b8f95))

## [3.1.0](https://github.com/gettakaro/connectors/compare/valheim-v3.0.3...valheim-v3.1.0) (2026-09-22)


### Features

* **maintenance:** exact Steam targets for the remaining connectors — [#148](https://github.com/gettakaro/connectors/issues/148) phase 2 ([#249](https://github.com/gettakaro/connectors/issues/249)) ([7e5481b](https://github.com/gettakaro/connectors/commit/7e5481be878f4617297afaba121f136fea544c94))


### Documentation

* make connector READMEs the source of takaro.io game docs ([#218](https://github.com/gettakaro/connectors/issues/218)) ([b45d6cd](https://github.com/gettakaro/connectors/commit/b45d6cd682a61b11d485b1724e79b1e0b61e5305))

## [3.0.3](https://github.com/gettakaro/connectors/compare/valheim-v3.0.2...valheim-v3.0.3) (2026-09-16)


### Miscellaneous Chores

* remove internal plans, handoffs and evidence from the public repo ([#139](https://github.com/gettakaro/connectors/issues/139)) ([a78bfc2](https://github.com/gettakaro/connectors/commit/a78bfc2cc972eeeff40a20177a93996e9c755077))

## [3.0.2](https://github.com/gettakaro/connectors/compare/valheim-v3.0.1...valheim-v3.0.2) (2026-09-16)


### Bug Fixes

* **valheim:** default companionMode to disabled so vanilla players are not kicked ([#129](https://github.com/gettakaro/connectors/issues/129)) ([0f3f115](https://github.com/gettakaro/connectors/commit/0f3f1150937525c51ac258c237b71f8a01979d2f))


### Code Refactoring

* move connectors under games/&lt;game&gt;/ with a dedicated mod/ folder per game ([#112](https://github.com/gettakaro/connectors/issues/112)) ([fb03711](https://github.com/gettakaro/connectors/commit/fb03711d2bbd2cc45463f9963961adceebbee32b))


### Documentation

* **valheim:** README with install steps and current status only ([#125](https://github.com/gettakaro/connectors/issues/125)) ([8c90777](https://github.com/gettakaro/connectors/commit/8c90777b599c07beb6cdc90d5c72b94d07027558))

## [3.0.1](https://github.com/gettakaro/connectors/compare/valheim-v3.0.0...valheim-v3.0.1) (2026-09-11)


### Bug Fixes

* **valheim:** read serverAssignedDisplayName from UserInfo for Valheim 1.0.7 ([#94](https://github.com/gettakaro/connectors/issues/94)) ([fcf25ec](https://github.com/gettakaro/connectors/commit/fcf25ec20fd1d933373c4c606ba19bffc207c089))

## [3.0.0](https://github.com/gettakaro/connectors/compare/valheim-v2.0.0...valheim-v3.0.0) (2026-09-02)


### ⚠ BREAKING CHANGES

* **valheim:** deliver shop and giveItem purchases into the player's inventory ([#91](https://github.com/gettakaro/connectors/issues/91))

### Features

* **valheim:** deliver shop and giveItem purchases into the player's inventory ([#91](https://github.com/gettakaro/connectors/issues/91)) ([6bb0147](https://github.com/gettakaro/connectors/commit/6bb0147fdc6c4204d6edbe9413699aec79335058))


### Bug Fixes

* **valheim:** show Takaro server messages in chat ([#85](https://github.com/gettakaro/connectors/issues/85)) ([ab16dfe](https://github.com/gettakaro/connectors/commit/ab16dfef24d884a5bb155d6acc517c194c7bbe1e))

## [2.0.0](https://github.com/gettakaro/connectors/compare/valheim-v1.0.0...valheim-v2.0.0) (2026-07-13)


### ⚠ BREAKING CHANGES

* **valheim:** Valheim servers using companion-backed capabilities must install the matching server package and distribute the Takaro-owned companion package to every graphical client.

### Features

* **valheim:** add required owned client companion ([#83](https://github.com/gettakaro/connectors/issues/83)) ([2736474](https://github.com/gettakaro/connectors/commit/273647414caa641ea779cfe12ee88fc7bf65a411))

## 1.0.0 (2026-07-11)


### Features

* **valheim:** add Valheim server connector ([31bfc20](https://github.com/gettakaro/connectors/commit/31bfc20ce405e7c86bafc94db46d37dbf4c9f721))


### Bug Fixes

* **valheim:** consolidate server-only connector ([#82](https://github.com/gettakaro/connectors/issues/82)) ([bd3728b](https://github.com/gettakaro/connectors/commit/bd3728b8f7881ad6344c5150a3eaaec1d23a48dd))

## Changelog
