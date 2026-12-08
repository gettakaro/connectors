#!/usr/bin/env bash
# Builds the plugin for local testing; output: _data/dist/TakaroVRising/ (the folder that goes into BepInEx/plugins).
#   scripts/build.sh                                      against the pinned target (generates its interop once)
#   VRISING_BEPINEX=<server>/BepInEx scripts/build.sh     against a server's own BepInEx folder
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
out="$here/_data/dist/local"
rm -rf "$out" "$here/_data/dist/TakaroVRising"
"$here/scripts/build-release.sh" "$(cat "$here/version.txt")" "$out" "$@"
python3 -I -c 'import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extractall(sys.argv[2])' "$out"/takaro-vrising-*.zip "$here/_data/dist"
ls -la "$here/_data/dist/TakaroVRising"
