#!/usr/bin/env bash
# Runs the tests and builds the @takaro server mod into <out-dir>/@takaro, inside the pinned builder image.
#
#   games/arma3/scripts/build.sh <out-dir> [version]
#
# Needs Docker and no game files. ARMA3_CACHE=<dir> keeps cargo's downloads and build output between runs.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
out="${1:?usage: build.sh <out-dir> [version]}"
version="${2:-$(cat "$root/version.txt")}"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
cache="${ARMA3_CACHE:-$root/bin/cache}"
mkdir -p "$out" "$cache/cargo" "$cache/target"
out=$(cd -- "$out" && pwd)
cache=$(cd -- "$cache" && pwd)

docker build -q -t takaro-arma3-builder -f "$root/Dockerfile.builder" "$root" >/dev/null
rm -rf "$out/@takaro"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e CARGO_HOME=/cargo -e CARGO_TARGET_DIR=/target \
  -e TAKARO_VERSION="$version" -e SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}" \
  -e RUSTFLAGS="--remap-path-prefix=/cargo=cargo --remap-path-prefix=/src=takaro" \
  -v "$cache/cargo:/cargo" -v "$cache/target:/target" -v "$root:/src:ro" -v "$out:/out" -w /src/extension \
  takaro-arma3-builder bash -c '
    set -euo pipefail
    python3 -I ../tools/check_sqf.py ../addon
    cargo test --locked
    cargo build --locked --release --target x86_64-unknown-linux-gnu
    cargo build --locked --release --target x86_64-pc-windows-gnu
    mod=/out/@takaro
    mkdir -p "$mod/addons"
    python3 -I ../tools/pack_pbo.py ../addon "$mod/addons/takaro_server.pbo" --prefix takaro_server
    cp /target/x86_64-unknown-linux-gnu/release/libtakaro.so "$mod/takaro_x64.so"
    cp /target/x86_64-pc-windows-gnu/release/takaro.dll "$mod/takaro_x64.dll"
    strip "$mod/takaro_x64.so"
    x86_64-w64-mingw32-strip "$mod/takaro_x64.dll"
    cp ../mod.cpp ../TakaroConfig.txt.example "$mod/"
  '
