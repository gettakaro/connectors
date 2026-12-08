#!/usr/bin/env bash
# Builds and runs the contract tests (fake Takaro, coverage drift, names, progression) in the .NET SDK image.
# Needs no game files: the game half of the connector is proven on a live server.
#   scripts/test.sh            run the tests
#   scripts/test.sh --write    regenerate capabilities.json from mod/src/Core/Coverage.cs
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
mode="${1:-}"
mkdir -p "$here/.nuget"
docker run --rm -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/src/.nuget -e DOTNET_NOLOGO=1 -e MODE="$mode" \
  -v "$here:/src" -w /src/tests "${BUILDER_IMAGE:-mcr.microsoft.com/dotnet/sdk:8.0}" \
  bash -c 'dotnet build -c Release -o /tmp/tests -nologo -v:q -clp:ErrorsOnly && cp /src/TakaroConfig.txt.example /tmp/tests/ 2>/dev/null; rc=0
    if [ "$MODE" = --write ]; then dotnet /tmp/tests/contract-tests.dll --write /src/capabilities.json || rc=$?; else dotnet /tmp/tests/contract-tests.dll /src/capabilities.json || rc=$?; fi
    rm -rf /src/tests/bin /src/tests/obj; chown -R '"$(id -u):$(id -g)"' /src/.nuget /src/capabilities.json 2>/dev/null; exit $rc'
