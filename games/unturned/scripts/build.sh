#!/usr/bin/env bash
# Builds the Takaro module for local testing against the real Unturned dedicated-server assemblies.
# Output: bin/Takaro/ (the folder that goes into <server>/Modules/).
#
# By default it compiles in the catalog target's pinned mono image against the target's six pinned
# server assemblies (fetched once into _data/refs/<fingerprint>/).
# Overrides: UNTURNED_MANAGED=<server>/Unturned_Headless_Data/Managed compiles against a server's own
# folder instead, BUILDER_IMAGE=<image> uses another image, --target <id> another target.
# A release zip comes from build-release.sh, not from here.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=lib-target.sh
. "$here/scripts/lib-target.sh"
unturned_parse_target_flag "$@"
if [ -z "${UNTURNED_MANAGED:-}" ] || [ -z "${BUILDER_IMAGE:-}" ]; then
  unturned_resolve_target "$TARGET"
fi
if [ -z "${UNTURNED_MANAGED:-}" ]; then
  UNTURNED_MANAGED="$here/_data/refs/$UNTURNED_FP16"
  unturned_references "$UNTURNED_MANAGED"
fi
managed="$(cd "$UNTURNED_MANAGED" && pwd)"
image="${BUILDER_IMAGE:-$UNTURNED_TOOLCHAIN}"
out="$here/bin/Takaro"
rm -rf "$out" && mkdir -p "$out/Bin"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/src" -v "$managed:/managed:ro" -w /src "$image" bash -c '
  set -euo pipefail
  mapfile -t sources < <(find mod/src -name "*.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -optimize+ -deterministic -target:library -out:bin/Takaro/Bin/Takaro.Unturned.dll \
    -r:/managed/Assembly-CSharp.dll -r:/managed/com.rlabrecque.steamworks.net.dll -r:/managed/Newtonsoft.Json.dll \
    -r:/managed/UnityEngine.CoreModule.dll -r:/managed/UnityEngine.dll -r:/managed/SDG.NetTransport.dll \
    -r:/usr/lib/mono/4.5/Facades/netstandard.dll -r:System.Net.Http.dll \
    -resource:assets/icon-256.png,TakaroUnturned.icon-256.png "${sources[@]}"'
cp "$here/mod/Takaro.module" "$out/"
cp "$here/TakaroConfig.txt.example" "$out/"
sha256sum "$out/Bin/Takaro.Unturned.dll"
