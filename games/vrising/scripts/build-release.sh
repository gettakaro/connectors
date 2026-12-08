#!/usr/bin/env bash
# Builds the V Rising release zip for one catalog target:
#   takaro-vrising-<target>-<version>.zip, unpacked by the operator into <server>/BepInEx/plugins
#   (it creates BepInEx/plugins/TakaroVRising/).
#
#   games/vrising/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# The plugin is compiled in the pinned .NET SDK image against the BepInEx core of the pinned pack and the
# interop assemblies of the pinned server build, which are generated once per target into _data/refs/<fingerprint>
# (see vrising_bepinex in lib-target.sh). VRISING_BEPINEX=<server>/BepInEx compiles against a server's own folder
# instead, for local testing. The contract tests run first. Building twice gives the same bytes.
set -euo pipefail
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
project_root=$(cd -- "$script_dir/.." && pwd)
repo_root=$(cd -- "$project_root/../.." && pwd)
# shellcheck source=lib-target.sh
. "$script_dir/lib-target.sh"

version="${1:?usage: build-release.sh <version> <out-dir> [--target id]}"
out_dir="${2:?usage: build-release.sh <version> <out-dir> [--target id]}"
shift 2
vrising_parse_target_flag "$@"
vrising_resolve_target "$TARGET"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-+][A-Za-z0-9.+-]+)?$ ]] || { echo "invalid version '$version'" >&2; exit 2; }
mkdir -p "$out_dir"
out_dir=$(cd -- "$out_dir" && pwd)
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$repo_root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$repo_root" rev-parse HEAD)}"

echo "== contract tests"
BUILDER_IMAGE="$VRISING_TOOLCHAIN" "$script_dir/test.sh"

echo "== BepInEx core and interop"
if [ -n "${VRISING_BEPINEX:-}" ]; then
    bepinex="$VRISING_BEPINEX"
else
    bepinex="$project_root/_data/refs/$VRISING_FP16"
    vrising_bepinex "$bepinex"
fi
bepinex=$(cd -- "$bepinex" && pwd)

stage="$project_root/_data/build/stage-$VRISING_FP16"
rm -rf "$stage"
mkdir -p "$stage/mod" "$stage/tools" "$stage/out"
cp -r "$project_root/mod/src" "$project_root/mod/TakaroVRising.csproj" "$stage/mod/"
cp -r "$project_root/tools/rename-assembly" "$stage/tools/"
cp -r "$project_root/assets" "$stage/"
rm -rf "$stage/tools/rename-assembly/bin" "$stage/tools/rename-assembly/obj"

# Stamp the release version into the stage copy. BepInEx reads the numeric [BepInPlugin] version of a
# development build too, so the constant takes the full version, which is valid SemVer.
python3 -I - "$stage/mod/src/Plugin.cs" "$version" <<'PY'
import re, sys
path, version = sys.argv[1:3]
text = open(path, encoding="utf-8").read()
text, n = re.subn(r'public const string Version = "[^"]*";', lambda _m: f'public const string Version = "{version}";', text)
if n != 1:
    sys.exit(f"{path}: expected exactly one version line, found {n}")
open(path, "w", encoding="utf-8", newline="").write(text)
PY

echo "== compile ($VRISING_TOOLCHAIN)"
docker run --rm -u "$(id -u):$(id -g)" --tmpfs /tmp:exec,mode=1777 -e HOME=/tmp/home -e DOTNET_NOLOGO=1 \
  -e NUGET_PACKAGES=/tmp/nuget \
  -e NEWTONSOFT_SHA256="$VRISING_DEP_NEWTONSOFT_JSON_SHA256" -e CECIL_SHA256="$VRISING_DEP_MONO_CECIL_SHA256" \
  -v "$stage:/stage" -v "$bepinex:/bepinex:ro" -w /stage "$VRISING_TOOLCHAIN" bash -c '
    set -euo pipefail
    mkdir -p /tmp/home
    dotnet restore mod/TakaroVRising.csproj -p:BepInExDir=/bepinex -v:q
    dotnet restore tools/rename-assembly/rename-assembly.csproj -v:q
    sha256sum --check --quiet - <<SUMS
$NEWTONSOFT_SHA256  /tmp/nuget/newtonsoft.json/13.0.3/newtonsoft.json.13.0.3.nupkg
$CECIL_SHA256  /tmp/nuget/mono.cecil/0.11.6/mono.cecil.0.11.6.nupkg
SUMS
    dotnet build mod/TakaroVRising.csproj --no-restore -c Release -o out -p:BepInExDir=/bepinex \
      -p:Deterministic=true -p:ContinuousIntegrationBuild=true -p:PathMap=/stage=/takaro -p:DebugType=none \
      -p:IncludeSourceRevisionInInformationalVersion=false -nologo -v:q -clp:ErrorsOnly
    dotnet run --project tools/rename-assembly --no-restore -c Release -- out TakaroVRising Newtonsoft.Json TakaroVRising.Newtonsoft
  '

echo "== package"
name="${VRISING_ARTIFACT_PLUGIN/\{version\}/$version}"
VRISING_CONNECTOR_VERSION="$version" VRISING_EPOCH="$epoch" VRISING_REVISION_SHA="$revision" \
python3 -I - "$stage" "$project_root" "$out_dir/$name" <<'PY'
import hashlib, json, os, sys, time, zipfile
stage, project, dest = sys.argv[1:4]
env = os.environ
stamp = time.gmtime(max(int(env["VRISING_EPOCH"]), 315532800))[:6]
read = lambda *parts: open(os.path.join(*parts), "rb").read()
files = {
    "TakaroVRising.dll": read(stage, "out", "TakaroVRising.dll"),
    "TakaroVRising.Newtonsoft.dll": read(stage, "out", "TakaroVRising.Newtonsoft.dll"),
    "TakaroConfig.txt.example": read(project, "TakaroConfig.txt.example"),
}
identity = {
    "target": env["VRISING_TARGET"], "fingerprint": env["VRISING_FINGERPRINT"],
    "connectorVersion": env["VRISING_CONNECTOR_VERSION"], "sourceRevision": env["VRISING_REVISION_SHA"],
    "game": "vrising", "platform": env["VRISING_PLATFORM"], "revision": env["VRISING_REVISION"],
}
files["takaro-target.json"] = (json.dumps(identity, sort_keys=True) + "\n").encode()
files["PROVENANCE.txt"] = (
    f"takaro-vrising {identity['connectorVersion']} for the V Rising dedicated server, Steam build {identity['revision']}\n"
    + "".join(f"{dll} sha256 {hashlib.sha256(files[dll]).hexdigest()}\n" for dll in sorted(files) if dll.endswith(".dll"))
    + f"compiled in {env['VRISING_TOOLCHAIN']}\n"
    f"against BepInEx from {env['VRISING_DEP_BEPINEX_PACK_COORDINATE']} (sha256 {env['VRISING_DEP_BEPINEX_PACK_SHA256']})\n"
    f"TakaroVRising.Newtonsoft.dll is {env['VRISING_DEP_NEWTONSOFT_JSON_COORDINATE']} (MIT) under another assembly name\n"
).encode()
with zipfile.ZipFile(dest, "w") as z:
    for name in sorted(files):
        entry = zipfile.ZipInfo("TakaroVRising/" + name, stamp)
        entry.external_attr = 0o100644 << 16
        z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
open(dest + ".meta.json", "w").write(json.dumps(identity, sort_keys=True) + "\n")
PY
sha256sum "$stage"/out/TakaroVRising*.dll "$out_dir/$name"
