#!/usr/bin/env bash
# Builds and runs the contract tests (fake Takaro + fake game) under Mono.
#
# The game adapter (Game/ScpslGame.cs) and the plugin entry point (Plugin.cs) are the only sources that use game
# types; they are left out, so the tests need no game assembly, only Newtonsoft.Json.dll.
#   NEWTONSOFT=<Newtonsoft.Json.dll (net45)> scripts/test.sh
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
json="$(readlink -f "${NEWTONSOFT:?set NEWTONSOFT to Newtonsoft.Json.dll (net45)}")"
image="${BUILDER_IMAGE:-mono:6.12.0.182}"
mkdir -p "$here/bin/tests"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/src" -v "$json:/json/Newtonsoft.Json.dll:ro" -w /src "$image" bash -c '
  set -euo pipefail
  cp /json/Newtonsoft.Json.dll bin/tests/
  mapfile -t sources < <(find mod/src tests -name "*.cs" ! -path "mod/src/Game/ScpslGame.cs" ! -path "mod/src/Plugin.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -target:exe -out:bin/tests/contract-tests.exe \
    -r:/json/Newtonsoft.Json.dll -r:/usr/lib/mono/4.5/Facades/netstandard.dll -r:System.Net.Http.dll \
    -resource:assets/icon-256.png,TakaroScpsl.icon-256.png "${sources[@]}"
  mono bin/tests/contract-tests.exe capabilities.json'
