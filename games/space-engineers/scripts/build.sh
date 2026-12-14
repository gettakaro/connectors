#!/usr/bin/env bash
# Builds the plugin for local testing against the assemblies of an installed Space Engineers dedicated server.
# Output: bin/Takaro/ (the folder that goes next to the server, see README.md).
#
# SE_BIN=<server>/DedicatedServer64 is required. BUILDER_IMAGE=<image> uses another mono image.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
managed="$(cd "${SE_BIN:?set SE_BIN to <server>/DedicatedServer64}" && pwd)"
image="${BUILDER_IMAGE:-mono:6.12.0.182}"
out="$here/bin/Takaro"
rm -rf "$out" && mkdir -p "$out"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/src" -v "$managed:/refs:ro" -w /src "$image" bash -c '
  set -euo pipefail
  # .NET Framework 4.8 API, not Mono'"'"'s own class library: that one has methods the real server lacks.
  api=/usr/lib/mono/4.8-api
  refs=(-nostdlib -noconfig -r:$api/mscorlib.dll -r:$api/System.dll -r:$api/System.Core.dll -r:$api/System.Xml.dll)
  for a in $(cat scripts/references.txt); do refs+=("-r:/refs/$a"); done
  mapfile -t sources < <(find mod/src -name "*.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -optimize+ -deterministic -platform:x64 -target:library -out:bin/Takaro/Takaro.SpaceEngineers.dll \
    "${refs[@]}" -resource:assets/icon-256.png,TakaroSpaceEngineers.icon-256.png "${sources[@]}"'
cp "$here/TakaroConfig.txt.example" "$out/"
sha256sum "$out/Takaro.SpaceEngineers.dll"
