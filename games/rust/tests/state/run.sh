#!/usr/bin/env bash
# Compiles the parts of the connector that keep state about players on their own and runs them:
# the event buffer (nothing collected without a token, dropped when the token, identity or URL
# changes, kept across reconnects) and the bans (expiry, staff status, unreadable and unwritable
# ban files).
#
# The regions in mod/TakaroConnector.cs compile as a plain console project inside the catalog
# target's pinned .NET SDK image, against the Newtonsoft.Json.dll the pinned Rust build ships.
# tests/state/Host.cs stands in for the plugin around them and for Rust's ServerUsers.
#
# Usage: run.sh [--target <catalog target id>]
set -euo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
PROJECT_ROOT=$(cd -- "${SCRIPT_DIR}/../.." && pwd)
# shellcheck source=../../scripts/lib-target.sh
. "${PROJECT_ROOT}/scripts/lib-target.sh"

rust_parse_target_flag "$@"
rust_resolve_target "${TARGET}"

cd "${PROJECT_ROOT}"
GAME_REFS="_data/rust-binaries/${RUST_REFERENCES_KEY}"
[ -f "${GAME_REFS}/Newtonsoft.Json.dll" ] || { echo "error: ${GAME_REFS}/Newtonsoft.Json.dll is missing; run ./scripts/setup-environment.sh first" >&2; exit 2; }

WORK="_data/state-tests/${RUST_FP16}"
rm -rf "${WORK}"
mkdir -p "${WORK}"

{
    for ns in System System.Collections.Generic System.Globalization System.IO System.Linq System.Text \
        System.Threading System.Threading.Tasks Newtonsoft.Json Newtonsoft.Json.Linq; do
        echo "using ${ns};"
    done
    echo
    echo 'internal sealed partial class Plugin'
    echo '{'
    for region in config protocol reconnect identity account events bans; do
        grep -q "takaro:${region}-begin" mod/TakaroConnector.cs || { echo "error: the ${region} region markers are gone from mod/TakaroConnector.cs" >&2; exit 5; }
        sed -n "/\/\/ takaro:${region}-begin/,/\/\/ takaro:${region}-end/p" mod/TakaroConnector.cs
    done
    echo '}'
} > "${WORK}/Plugin.cs"

cp tests/state/Program.cs tests/state/Host.cs "${WORK}/"

cat > "${WORK}/State.Tests.csproj" <<CSPROJ
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <InvariantGlobalization>true</InvariantGlobalization>
    <EnableDefaultItems>false</EnableDefaultItems>
    <RestorePackages>false</RestorePackages>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Plugin.cs" />
    <Compile Include="Host.cs" />
    <Compile Include="Program.cs" />
    <Reference Include="Newtonsoft.Json" HintPath="/work/games/rust/${GAME_REFS}/Newtonsoft.Json.dll" />
  </ItemGroup>
</Project>
CSPROJ

REPO_ROOT="$(rust_repo_root)"
echo "Running the state harness for ${RUST_TARGET} in ${RUST_TOOLCHAIN}..."
docker run --rm \
    --user "$(id -u):$(id -g)" \
    -e HOME=/tmp \
    -e TZ=America/New_York \
    -e DOTNET_CLI_HOME=/tmp \
    -e DOTNET_NOLOGO=1 \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    -v "${REPO_ROOT}:/work" \
    -w "/work/games/rust/${WORK}" \
    "${RUST_TOOLCHAIN}" \
    dotnet run -c Release

echo "Event buffer and ban checks pass for ${RUST_TARGET}"
