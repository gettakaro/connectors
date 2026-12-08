#!/usr/bin/env bash
# Runs the unit tests with LuaJIT, the interpreter inside Garry's Mod. Needs docker, or LUAJIT=<path to luajit>.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
if [ -n "${LUAJIT:-}" ]; then exec "$LUAJIT" tests/run.lua; fi
. scripts/lib-target.sh
gmod_resolve_target "${TARGET:-}"
docker run --rm -v "$PWD:/w:ro" -w /w "$GMOD_TOOLCHAIN" bash -c '
    (apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq luajit) >/tmp/apt.log 2>&1 || { cat /tmp/apt.log; exit 1; }
    luajit tests/run.lua'
