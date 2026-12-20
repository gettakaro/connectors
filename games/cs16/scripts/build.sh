#!/usr/bin/env bash
# Runs the tests and builds the plugin for Linux and Windows into <out-dir>/addons/takaro, inside the pinned builder image.
#
#   games/cs16/scripts/build.sh <out-dir> [version]
#
# Needs Docker and no game files. CS16_CACHE=<dir> keeps cargo's downloads and build output between runs.
# CS16_STEPS="linux" builds only that part (test, linux, windows).
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
out="${1:?usage: build.sh <out-dir> [version]}"
version="${2:-$(cat "$root/version.txt")}"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
cache="${CS16_CACHE:-$root/bin/cache}"
mkdir -p "$out" "$cache/cargo" "$cache/target"
out=$(cd -- "$out" && pwd)
cache=$(cd -- "$cache" && pwd)

docker build -q -t takaro-cs16-builder -f "$root/Dockerfile.builder" "$root" >/dev/null
rm -rf "$out/addons/takaro"
mkdir -p "$out/addons/takaro"
read -ra steps <<<"${CS16_STEPS:-test linux windows}"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e CARGO_HOME=/cargo -e CARGO_TARGET_DIR=/target -e CARGO_BUILD_JOBS \
  -e TAKARO_VERSION="$version" -e SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}" \
  -e RUSTFLAGS="--remap-path-prefix=/cargo=cargo --remap-path-prefix=/src=takaro" \
  -v "$cache/cargo:/cargo" -v "$cache/target:/target" -v "$root:/src:ro" -v "$out/addons/takaro:/out" \
  takaro-cs16-builder bash /src/scripts/compile.sh "${steps[@]}"
cp "$root/TakaroConfig.txt.example" "$out/addons/takaro/"
