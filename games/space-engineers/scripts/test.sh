#!/usr/bin/env bash
# Builds and runs the contract tests (fake Takaro + fake game) under Mono.
#
# The game adapter (Game/SpaceEngineersGame.cs) and the entry point (TakaroPlugin.cs) are the only sources that use
# game types; they are left out, so the tests need no game assembly, only Newtonsoft.Json.dll.
# SE_BIN=<dir holding Newtonsoft.Json.dll>, for example <server>/DedicatedServer64. BUILDER_IMAGE=<image> uses
# another mono image.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
managed="$(cd "${SE_BIN:?set SE_BIN to <server>/DedicatedServer64}" && pwd)"
[ -f "$managed/Newtonsoft.Json.dll" ] || { echo "no Newtonsoft.Json.dll in $managed" >&2; exit 1; }
image="${BUILDER_IMAGE:-mono:6.12.0.182}"
mkdir -p "$here/bin/tests"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/src" -v "$managed:/refs:ro" -w /src "$image" bash -c '
  set -euo pipefail
  cp /refs/Newtonsoft.Json.dll bin/tests/
  mapfile -t sources < <(find mod/src tests -name "*.cs" ! -path "mod/src/Game/SpaceEngineersGame.cs" ! -path "mod/src/TakaroPlugin.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -target:exe -out:bin/tests/contract-tests.exe \
    -r:/refs/Newtonsoft.Json.dll -r:/usr/lib/mono/4.5/Facades/netstandard.dll \
    -resource:assets/icon-256.png,TakaroSpaceEngineers.icon-256.png "${sources[@]}"
  mono bin/tests/contract-tests.exe capabilities.json'
