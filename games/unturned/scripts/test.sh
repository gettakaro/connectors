#!/usr/bin/env bash
# Builds and runs the contract tests (fake Takaro + fake game) under Mono.
#
# The game adapter (Game/UnturnedGame.cs) and the module entry point (TakaroNexus.cs) are the only sources that
# use game types; they are left out, so the tests need no game assembly, only Newtonsoft.Json.dll.
# Overrides: UNTURNED_MANAGED=<dir holding Newtonsoft.Json.dll> (default: a local server's
# Unturned_Headless_Data/Managed, mounted read-only), BUILDER_IMAGE=<image> uses another mono image.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
managed="$(cd "${UNTURNED_MANAGED:-/srv/servers/unturned/Unturned_Headless_Data/Managed}" && pwd)"
[ -f "$managed/Newtonsoft.Json.dll" ] || { echo "no Newtonsoft.Json.dll in $managed (set UNTURNED_MANAGED)" >&2; exit 1; }
image="${BUILDER_IMAGE:-mono:6.12.0.182}"
mkdir -p "$here/bin/tests"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/src" -v "$managed:/managed:ro" -w /src "$image" bash -c '
  set -euo pipefail
  cp /managed/Newtonsoft.Json.dll bin/tests/
  mapfile -t sources < <(find mod/src tests -name "*.cs" ! -path "mod/src/Game/UnturnedGame.cs" ! -path "mod/src/TakaroNexus.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -target:exe -out:bin/tests/contract-tests.exe \
    -r:/managed/Newtonsoft.Json.dll -r:/usr/lib/mono/4.5/Facades/netstandard.dll -r:System.Net.Http.dll \
    -resource:assets/icon-256.png,TakaroUnturned.icon-256.png "${sources[@]}"
  mono bin/tests/contract-tests.exe capabilities.json'
