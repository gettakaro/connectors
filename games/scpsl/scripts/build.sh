#!/usr/bin/env bash
# Builds the Takaro plugin for local testing against a dedicated server's own assemblies.
# Output: bin/Takaro.ScpSl.dll (into LabAPI/plugins/) and bin/Newtonsoft.Json.dll (into LabAPI/dependencies/).
#   SCPSL_MANAGED=<server>/SCPSL_Data/Managed NEWTONSOFT=<Newtonsoft.Json.dll> scripts/build.sh
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
managed="$(cd "${SCPSL_MANAGED:?set SCPSL_MANAGED to <server>/SCPSL_Data/Managed}" && pwd)"
json="$(readlink -f "${NEWTONSOFT:?set NEWTONSOFT to Newtonsoft.Json.dll (net45)}")"
image="${BUILDER_IMAGE:-mono:6.12.0.182}"
mkdir -p "$here/bin"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}" -v "$here:/src" -v "$managed:/managed:ro" -v "$json:/json/Newtonsoft.Json.dll:ro" -w /src "$image" bash -c '
  set -euo pipefail
  mapfile -t sources < <(find mod/src -name "*.cs" | LC_ALL=C sort)
  csc -nologo -langversion:7.3 -optimize+ -deterministic -debug- -pathmap:/src=/takaro -target:library -out:bin/Takaro.ScpSl.dll \
    -r:/managed/Assembly-CSharp.dll -r:/managed/LabApi.dll -r:/managed/CommandSystem.Core.dll -r:/managed/Mirror.dll \
    -r:/managed/UnityEngine.CoreModule.dll -r:/managed/UnityEngine.PhysicsModule.dll -r:/managed/netstandard.dll -r:/json/Newtonsoft.Json.dll -r:System.Net.Http.dll \
    -resource:assets/icon-256.png,TakaroScpsl.icon-256.png "${sources[@]}"'
cp "$json" "$here/bin/Newtonsoft.Json.dll"
sha256sum "$here/bin/Takaro.ScpSl.dll"
