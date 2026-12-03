#!/usr/bin/env bash
# Builds the Takaro module for local testing against a real Unturned dedicated-server install.
# Output: bin/Takaro/ (the folder that goes into <server>/Modules/).
#
# UNTURNED_MANAGED=<server>/Unturned_Headless_Data/Managed (required) is the folder the module compiles
# against; BUILDER_IMAGE overrides the pinned mono image. A release zip comes from build-release.sh.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
managed="$(cd "${UNTURNED_MANAGED:?set UNTURNED_MANAGED to <server>/Unturned_Headless_Data/Managed}" && pwd)"
image="${BUILDER_IMAGE:-mono:6.12.0.182}"
out="$here/bin/Takaro"
rm -rf "$out" && mkdir -p "$out/Bin"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/src" -v "$managed:/managed:ro" -w /src "$image" bash -c '
  set -euo pipefail
  mapfile -t sources < <(find mod/src -name "*.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -optimize+ -deterministic -target:library -out:bin/Takaro/Bin/Takaro.Unturned.dll \
    -r:/managed/Assembly-CSharp.dll -r:/managed/com.rlabrecque.steamworks.net.dll -r:/managed/Newtonsoft.Json.dll \
    -r:/managed/UnityEngine.CoreModule.dll -r:/managed/UnityEngine.dll -r:/managed/SDG.NetTransport.dll \
    -r:/usr/lib/mono/4.5/Facades/netstandard.dll -r:System.Net.Http.dll "${sources[@]}"'
cp "$here/mod/Takaro.module" "$out/"
cp "$here/TakaroConfig.txt.example" "$out/"
sha256sum "$out/Bin/Takaro.Unturned.dll"
