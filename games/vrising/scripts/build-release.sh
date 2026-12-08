#!/usr/bin/env bash
# Builds the release zip: runs the contract tests, builds the plugin against a V Rising server's BepInEx folder
# and packs BepInEx/plugins/TakaroVRising/.
#   VRISING_BEPINEX=<server>/BepInEx scripts/build-release.sh <version> [out-dir]
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
version="${1:?usage: build-release.sh <version> [out-dir]}"
out="$(mkdir -p "${2:-$here/dist}" && cd "${2:-$here/dist}" && pwd)"
grep -q "Version = \"$version\"" "$here/mod/src/Plugin.cs" || { echo "Plugin.Version is not $version" >&2; exit 1; }
"$here/scripts/test.sh"
"$here/scripts/build.sh"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
dir="$stage/TakaroVRising"
mkdir -p "$dir"
cp "$here/mod/bin/TakaroVRising.dll" "$here/mod/bin/TakaroVRising.Newtonsoft.dll" "$here/TakaroConfig.txt.example" "$dir/"
zip="$out/takaro-vrising-$version.zip"
rm -f "$zip"
# Fixed order and timestamps, so the same inputs give the same zip.
python3 - "$stage" "$zip" <<'PY'
import os, sys, zipfile
stage, out = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for name in sorted(os.listdir(os.path.join(stage, "TakaroVRising"))):
        info = zipfile.ZipInfo("TakaroVRising/" + name, (1980, 1, 2, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o644 << 16
        with open(os.path.join(stage, "TakaroVRising", name), "rb") as f: z.writestr(info, f.read())
PY
echo "$zip"
