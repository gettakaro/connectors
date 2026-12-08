#!/usr/bin/env bash
# Builds and runs the contract tests (fake Takaro, coverage drift, names, progression) in the .NET SDK image.
# Needs no game files: the game half of the connector is proven on a live server.
#   scripts/test.sh            run the tests
#   scripts/test.sh --write    regenerate capabilities.json from mod/src/Core/Coverage.cs
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
mode="${1:-}"
if [ -z "${BUILDER_IMAGE:-}" ]; then
  # shellcheck source=lib-target.sh
  . "$here/scripts/lib-target.sh"
  vrising_resolve_target
  BUILDER_IMAGE="$VRISING_TOOLCHAIN"
fi
docker run --rm -u "$(id -u):$(id -g)" --tmpfs /tmp:exec,mode=1777 -e HOME=/tmp/home -e DOTNET_NOLOGO=1 -e MODE="$mode" \
  -v "$here:/src" "$BUILDER_IMAGE" bash -c '
    set -euo pipefail
    mkdir -p /tmp/home /tmp/work/mod
    cp -r /src/tests /src/assets /tmp/work/ && cp -r /src/mod/src /tmp/work/mod/
    rm -rf /tmp/work/tests/bin /tmp/work/tests/obj
    cd /tmp/work/tests
    dotnet build -c Release -o /tmp/tests -nologo -v:q -clp:ErrorsOnly
    cp /src/TakaroConfig.txt.example /tmp/tests/
    if [ "$MODE" = --write ]; then set -- --write; else set --; fi
    dotnet /tmp/tests/contract-tests.dll "$@" /src/capabilities.json'
