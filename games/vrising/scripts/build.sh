#!/usr/bin/env bash
# Builds the plugin against a V Rising server's BepInEx folder (core + generated interop).
#   VRISING_BEPINEX=<server>/BepInEx scripts/build.sh   -> mod/bin/TakaroVRising.dll (+ Newtonsoft.Json.dll)
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
bep="${VRISING_BEPINEX:?set VRISING_BEPINEX to the server BepInEx folder (needs interop/, generated on first boot)}"
[ -d "$bep/interop" ] || { echo "no $bep/interop: boot the server with BepInEx once first" >&2; exit 1; }
mkdir -p "$here/.nuget"
docker run --rm -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/src/.nuget -e DOTNET_NOLOGO=1 \
  -v "$here:/src" -v "$(cd "$bep" && pwd):/bepinex:ro" -w /src/mod "${BUILDER_IMAGE:-mcr.microsoft.com/dotnet/sdk:8.0}" \
  bash -c "dotnet build -c Release -p:BepInExDir=/bepinex -o /src/mod/bin -nologo -v:q -clp:ErrorsOnly && dotnet run --project /src/tools/rename-assembly -c Release -- /src/mod/bin TakaroVRising Newtonsoft.Json TakaroVRising.Newtonsoft; rc=\$?; rm -rf /src/tools/rename-assembly/bin /src/tools/rename-assembly/obj; chown -R $(id -u):$(id -g) /src/mod /src/.nuget; exit \$rc"
ls -la "$here/mod/bin/TakaroVRising.dll"
