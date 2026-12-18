#!/usr/bin/env bash
# Lua and relay tests and both relay builds; the same as a release build without the zip.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
"$root/scripts/build.sh" "$root/bin/out"
