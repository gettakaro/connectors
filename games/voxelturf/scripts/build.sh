#!/usr/bin/env bash
# Runs the tests and stages the release layout in <out-dir>/stage, inside the pinned builder image:
#   mods/takaro/...                       the Lua mod, for the server's mods folder
#   takaro-relay/takaro-voxelturf.exe     the relay for Windows servers
#   takaro-relay/takaro-voxelturf         the relay for Linux servers
#   takaro-relay/TakaroConfig.txt.example
#
#   games/voxelturf/scripts/build.sh <out-dir> [version]
#
# Needs Docker and no game files. VOXELTURF_CACHE=<dir> keeps cargo's downloads and build output between runs.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
out="${1:?usage: build.sh <out-dir> [version]}"
version="${2:-$(cat "$root/version.txt")}"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
cache="${VOXELTURF_CACHE:-$root/bin/cache}"
mkdir -p "$out" "$cache/cargo" "$cache/target"
out=$(cd -- "$out" && pwd)
cache=$(cd -- "$cache" && pwd)

docker build -q -t takaro-voxelturf-builder -f "$root/Dockerfile.builder" "$root" >/dev/null
rm -rf "$out/stage"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e CARGO_HOME=/cargo -e CARGO_TARGET_DIR=/target \
  -e TAKARO_VERSION="$version" -e SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}" \
  -e RUSTFLAGS="--remap-path-prefix=/cargo=cargo --remap-path-prefix=/src=takaro" \
  -v "$cache/cargo:/cargo" -v "$cache/target:/target" -v "$root:/src:ro" -v "$out:/out" -w /src/relay \
  takaro-voxelturf-builder bash -c '
    set -euo pipefail
    (cd /src && luajit tests/run.lua)
    cargo test --locked
    cargo build --locked --release --target x86_64-unknown-linux-gnu
    cargo build --locked --release --target x86_64-pc-windows-gnu
    stage=/out/stage
    mkdir -p "$stage/mods" "$stage/takaro-relay"
    cp -r ../mod/takaro "$stage/mods/takaro"
    cp /target/x86_64-pc-windows-gnu/release/takaro-voxelturf.exe "$stage/takaro-relay/"
    cp /target/x86_64-unknown-linux-gnu/release/takaro-voxelturf "$stage/takaro-relay/"
    x86_64-w64-mingw32-strip "$stage/takaro-relay/takaro-voxelturf.exe"
    strip "$stage/takaro-relay/takaro-voxelturf"
    cp ../TakaroConfig.txt.example "$stage/takaro-relay/"
  '
