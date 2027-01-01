# Changelog

## [3.12.1](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.12.0...conan-exiles-v3.12.1) (2027-01-01)


### Documentation

* no operating system where a connector works on both ([#1488](https://github.com/gettakaro/connectors/issues/1488)) ([a492100](https://github.com/gettakaro/connectors/commit/a49210001848ded3ae854e2a5af0f50076da7e5b))

## [3.12.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.11.1...conan-exiles-v3.12.0) (2026-12-19)


### Features

* **conan-exiles:** support Steam build 27518758 ([#1366](https://github.com/gettakaro/connectors/issues/1366)) ([63204ac](https://github.com/gettakaro/connectors/commit/63204aced403ab8095c3bfe5985392fcc31eb8f8))

## [3.11.1](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.11.0...conan-exiles-v3.11.1) (2026-12-14)


### Tests

* **conan-exiles:** tolerate equal backoff gaps in the rejected-identify wire test ([#1211](https://github.com/gettakaro/connectors/issues/1211)) ([4b2cb97](https://github.com/gettakaro/connectors/commit/4b2cb979b1acf76709249c70331eacc858a981db))

## [3.11.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.10.0...conan-exiles-v3.11.0) (2026-12-14)


### Features

* **conan-exiles:** push live player positions ([#937](https://github.com/gettakaro/connectors/issues/937)) ([35e3ba6](https://github.com/gettakaro/connectors/commit/35e3ba606197489d5a47ef84d9c6962513375652))
* **conan-exiles:** support Steam build 27317456 ([#1205](https://github.com/gettakaro/connectors/issues/1205)) ([c477581](https://github.com/gettakaro/connectors/commit/c47758113be41d3f77e012a2dd8e4d62064d59b2))

## [3.10.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.9.1...conan-exiles-v3.10.0) (2026-12-10)


### Features

* **conan-exiles:** support Steam build 27042000 ([#1048](https://github.com/gettakaro/connectors/issues/1048)) ([bf1b827](https://github.com/gettakaro/connectors/commit/bf1b827b7f1a148f050e3f8214a376b0ab187ba6))


### Continuous Integration

* **conan-exiles:** boot each Linux target with the native library in CI ([#610](https://github.com/gettakaro/connectors/issues/610)) ([f096d84](https://github.com/gettakaro/connectors/commit/f096d84bfbd51f05b9d45f1186aafce24e99eb17))

## [3.9.1](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.9.0...conan-exiles-v3.9.1) (2026-11-26)


### Bug Fixes

* **conan-exiles:** free a log pacing slot only after Takaro confirmed the event ([#992](https://github.com/gettakaro/connectors/issues/992)) ([4daa292](https://github.com/gettakaro/connectors/commit/4daa292fb5a7309c1b94d891fec707db8551d178))
* **conan-exiles:** keep the stream position on events sent while the Linux server exits ([#1000](https://github.com/gettakaro/connectors/issues/1000)) ([1e26e60](https://github.com/gettakaro/connectors/commit/1e26e605fff4b71b6a6ba3869a87ac919d2f8da0))

## [3.9.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.8.0...conan-exiles-v3.9.0) (2026-11-24)


### Features

* **conan-exiles:** report character level, experience and attributes as player progression ([#802](https://github.com/gettakaro/connectors/issues/802)) ([064097f](https://github.com/gettakaro/connectors/commit/064097f8fabc8ec4c2a31ff5fbca47eba0879ef7))
* **conan-exiles:** support Steam build 26672347 ([#949](https://github.com/gettakaro/connectors/issues/949)) ([0bbf2b1](https://github.com/gettakaro/connectors/commit/0bbf2b1ec0ee1be17e3833f1a500edcd2a3f475e))

## [3.8.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.7.0...conan-exiles-v3.8.0) (2026-11-13)


### Features

* **conan-exiles:** support Steam build 26552396 ([#911](https://github.com/gettakaro/connectors/issues/911)) ([a5cc4b7](https://github.com/gettakaro/connectors/commit/a5cc4b7165d3e9d6de6b6d50fc07cf63218d0c7c))

## [3.7.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.6.0...conan-exiles-v3.7.0) (2026-11-12)


### Features

* **conan-exiles:** reconnect within about a second after an established connection drops ([#880](https://github.com/gettakaro/connectors/issues/880)) ([97eab8c](https://github.com/gettakaro/connectors/commit/97eab8c2ffebadc9f00616380cfcae075aa9b09d))


### Build System

* **conan-exiles:** retry apt fetches from the pinned Debian snapshot ([#785](https://github.com/gettakaro/connectors/issues/785)) ([bad843b](https://github.com/gettakaro/connectors/commit/bad843bdca5ead783b3c6f629466ed3b9e48ef32))


### Documentation

* one README layout for every connector ([#703](https://github.com/gettakaro/connectors/issues/703)) ([1b4955d](https://github.com/gettakaro/connectors/commit/1b4955d01385777ea8db589c52adf5eec20173f9))
* shorten every connector README to install steps and the works table ([#740](https://github.com/gettakaro/connectors/issues/740)) ([06696b3](https://github.com/gettakaro/connectors/commit/06696b39af9c7495c3d680dea7870c40607c1be6))

## [3.6.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.5.1...conan-exiles-v3.6.0) (2026-10-30)


### Features

* **conan-exiles:** use the configured server chat name as the chat sender ([#691](https://github.com/gettakaro/connectors/issues/691)) ([13f3d81](https://github.com/gettakaro/connectors/commit/13f3d819131fd505acd512a0c1554ab867644556))

## [3.5.1](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.5.0...conan-exiles-v3.5.1) (2026-10-26)


### Bug Fixes

* **conan:** sync locations without a player online ([#631](https://github.com/gettakaro/connectors/issues/631)) ([df997d5](https://github.com/gettakaro/connectors/commit/df997d5cc430c066c9b101715d4fd1f116bbdcbd))


### Documentation

* **conan-exiles:** link the downloads page and close install gaps in the README ([#585](https://github.com/gettakaro/connectors/issues/585)) ([12acd65](https://github.com/gettakaro/connectors/commit/12acd651548a1adbc83a4d60850fa6888349d223))
* **conan-exiles:** research silent namespaced Takaro commands via the native chat hook ([#600](https://github.com/gettakaro/connectors/issues/600)) ([5e357a7](https://github.com/gettakaro/connectors/commit/5e357a7d202e7f571bad8eccab775f5dd5968f4e))

## [3.5.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.4.0...conan-exiles-v3.5.0) (2026-10-25)


### Features

* **conan-exiles:** game profile and connector identity ([#550](https://github.com/gettakaro/connectors/issues/550)) ([ed4e866](https://github.com/gettakaro/connectors/commit/ed4e8666b4eed5279da69dcded797270341953d3))

## [3.4.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.3.0...conan-exiles-v3.4.0) (2026-10-18)


### Features

* **conan-exiles:** protocol v1 with a map Dimension calibrated from the server's RegionDataTable ([#485](https://github.com/gettakaro/connectors/issues/485)) ([97ec59c](https://github.com/gettakaro/connectors/commit/97ec59c7870b42b09204e084ff5fe2e2abfdaf06))


### Bug Fixes

* **conan-exiles:** keep the config in one file the connector creates ([#468](https://github.com/gettakaro/connectors/issues/468)) ([7f6f401](https://github.com/gettakaro/connectors/commit/7f6f401da64913d8281003316c4ff2b593e1e71d))
* **conan-exiles:** show protocol in takaro.json and apply it on save ([#512](https://github.com/gettakaro/connectors/issues/512)) ([f090a6b](https://github.com/gettakaro/connectors/commit/f090a6b4786f8897afa431dc8467f9829d502996))

## [3.3.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.2.0...conan-exiles-v3.3.0) (2026-10-11)


### Features

* **conan-exiles:** ship takaro.json and apply token changes without a restart ([#445](https://github.com/gettakaro/connectors/issues/445)) ([059f735](https://github.com/gettakaro/connectors/commit/059f735f4bbbe42b611678fe65f84d4d9558dd3e))

## [3.2.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.1.0...conan-exiles-v3.2.0) (2026-10-10)


### Features

* **conan-exiles:** support Steam build 25792439 ([#414](https://github.com/gettakaro/connectors/issues/414)) ([b7d0493](https://github.com/gettakaro/connectors/commit/b7d0493588711963a2df7089eec055a68dcf353b))

## [3.1.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v3.0.0...conan-exiles-v3.1.0) (2026-10-07)


### Features

* **conan-exiles:** support Steam build 25738716 ([#385](https://github.com/gettakaro/connectors/issues/385)) ([f48cea2](https://github.com/gettakaro/connectors/commit/f48cea22de6934b4d562dc4155a449ea21500d51))

## [3.0.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v2.0.0...conan-exiles-v3.0.0) (2026-10-05)


### ⚠ BREAKING CHANGES

* **conan-exiles:** remove the legacy Node.js bridge ([#365](https://github.com/gettakaro/connectors/issues/365))

### Miscellaneous Chores

* **conan-exiles:** remove the legacy Node.js bridge ([#365](https://github.com/gettakaro/connectors/issues/365)) ([2c2e121](https://github.com/gettakaro/connectors/commit/2c2e121d0b0fa1466ef874870b56b50381db054d))

## [2.0.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v1.1.0...conan-exiles-v2.0.0) (2026-10-05)


### ⚠ BREAKING CHANGES

* **conan-exiles:** fully native connector (Linux + Windows), no sidecar, no RCON ([#362](https://github.com/gettakaro/connectors/issues/362))

### Features

* **conan-exiles:** add target for Steam build 25488622 ([#324](https://github.com/gettakaro/connectors/issues/324)) ([e6162d2](https://github.com/gettakaro/connectors/commit/e6162d204fe605d27bff4c02a16f06c351a33b9a))
* **conan-exiles:** fully native connector (Linux + Windows), no sidecar, no RCON ([#362](https://github.com/gettakaro/connectors/issues/362)) ([8ea5e44](https://github.com/gettakaro/connectors/commit/8ea5e44eb66dae5cd6ca8164fc8baeed8d1d6d6d))

## [1.1.0](https://github.com/gettakaro/connectors/compare/conan-exiles-v1.0.2...conan-exiles-v1.1.0) (2026-09-22)


### Features

* **maintenance:** exact Steam targets for the remaining connectors — [#148](https://github.com/gettakaro/connectors/issues/148) phase 2 ([#249](https://github.com/gettakaro/connectors/issues/249)) ([7e5481b](https://github.com/gettakaro/connectors/commit/7e5481be878f4617297afaba121f136fea544c94))


### Documentation

* make connector READMEs the source of takaro.io game docs ([#218](https://github.com/gettakaro/connectors/issues/218)) ([b45d6cd](https://github.com/gettakaro/connectors/commit/b45d6cd682a61b11d485b1724e79b1e0b61e5305))

## [1.0.2](https://github.com/gettakaro/connectors/compare/conan-exiles-v1.0.1...conan-exiles-v1.0.2) (2026-09-16)


### Miscellaneous Chores

* remove internal plans, handoffs and evidence from the public repo ([#139](https://github.com/gettakaro/connectors/issues/139)) ([a78bfc2](https://github.com/gettakaro/connectors/commit/a78bfc2cc972eeeff40a20177a93996e9c755077))

## [1.0.1](https://github.com/gettakaro/connectors/compare/conan-exiles-v1.0.0...conan-exiles-v1.0.1) (2026-09-15)


### Bug Fixes

* **conan-exiles:** ship the mod helper in the bridge release ([#127](https://github.com/gettakaro/connectors/issues/127)) ([2f9c0ea](https://github.com/gettakaro/connectors/commit/2f9c0ea6adfc2757ae3109c7ffba5f99d1bdce53))


### Code Refactoring

* move connectors under games/&lt;game&gt;/ with a dedicated mod/ folder per game ([#112](https://github.com/gettakaro/connectors/issues/112)) ([fb03711](https://github.com/gettakaro/connectors/commit/fb03711d2bbd2cc45463f9963961adceebbee32b))


### Documentation

* **conan-exiles:** README with install steps and current status only ([#124](https://github.com/gettakaro/connectors/issues/124)) ([d55808f](https://github.com/gettakaro/connectors/commit/d55808f44af19211e72c579b124afb43bafbadb4))

## 1.0.0 (2026-09-01)


### Features

* **conan-exiles:** add Conan Exiles connector ([#73](https://github.com/gettakaro/connectors/issues/73)) ([608f306](https://github.com/gettakaro/connectors/commit/608f3063c05f938209297d3c9fbaa51e50a61882))
* **conan-exiles:** add TakaroConan final mod gates ([#80](https://github.com/gettakaro/connectors/issues/80)) ([fe33123](https://github.com/gettakaro/connectors/commit/fe33123b62cbd231cd2a012cfdcf7c62bc20a9eb))

## Changelog
