# Provenance of third-party and ported code in TakaroSoulmask

| Component | Source | Version / commit | Licence | Local changes |
| --- | --- | --- | --- | --- |
| `native/src/transport*.{h,cpp}` | gettakaro/connectors `games/palworld/native/src/` (our own code, from `games/scum` and `games/enshrouded`) | origin/main | MIT | log function, JSON helpers (`jsonmini.h`), user agent `Takaro-Soulmask/<version>` |
| `native/src/ue4ss_abi.hpp` | hand-written to match RE-UE4SS `UE4SS/include/Mod/CppUserModBase.hpp` and `deps/first/LuaMadeSimple/include/LuaMadeSimple/LuaMadeSimple.hpp` | v4.0.0 (unchanged since 8333063595fa3c49ad307f3b0f732accbb760d25) | MIT | declarations only; no UE4SS code copied, no Re-UE4SS/UEPseudo |
| `native/ue4ss/UE4SS.def` | export table of `UE4SS.dll` from release `v4.0.0` asset `UE4SS_v4.0.0.zip` | v4.0.0 | MIT | subset of the exports used by main.dll |
| `mod/TakaroSoulmask/Scripts/takaro/json.lua` | rxi/json.lua | dbf4b2dd2eb7c23be2773c89eb059dadd6436f94 (sha256 of the original file 0eaccda57fabc0330736de25f45cf589821a42b5e0fe02e4e3125f7dc0bf2b7e) | MIT | `json.null`, `json.object()`, sorted object keys |

The import check `native/check-imports.py <main.dll> <UE4SS.dll>` must pass against the pinned UE4SS.dll before a
release: every UE4SS symbol main.dll imports must be exported by it.

Release builds (`scripts/build-release.sh`) compile main.dll with clang-cl/lld-link 19 against the MSVC CRT 14.44.17.14
and Windows SDK 10.0.26100 (fetched by xwin 0.10.0, tree digest pinned in the catalog target) and bundle the UE4SS zip
above unmodified except `UE4SS-settings.ini` (hooks, `native/ue4ss/UE4SS-settings.required.txt`), `Mods/mods.txt` and the
added `MemberVariableLayout.ini` (`native/ue4ss/`).
