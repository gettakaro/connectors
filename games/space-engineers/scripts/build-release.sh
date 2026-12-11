#!/usr/bin/env bash
# Builds the Space Engineers release zip for one catalog target:
#   takaro-space-engineers-<target>-<version>.zip, unpacked by the operator into a folder of the
#   server (it creates Takaro/), whose Takaro/Takaro.SpaceEngineers.dll is then listed under
#   <Plugins> in SpaceEngineers-Dedicated.cfg.
#
#   games/space-engineers/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# Takaro.SpaceEngineers.dll is compiled with the Mono C# compiler of the pinned mono image against
# the image's .NET Framework 4.8 reference assemblies (mscorlib, System, System.Core, System.Xml,
# each checked by sha256) and the server assemblies the target pins (the files scripts/references.txt
# names), fetched from the pinned depot manifest by `takaro-maint steam references` and checked by
# sha256. SE_BIN=<dir> (a server's DedicatedServer64, or any directory holding those assemblies)
# uses that directory instead; it is hash-checked the same way. The contract tests run against the
# same sources before anything is packaged. Building twice gives the same bytes.
set -euo pipefail
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
project_root=$(cd -- "$script_dir/.." && pwd)
repo_root=$(cd -- "$project_root/../.." && pwd)
# shellcheck source=lib-target.sh
. "$script_dir/lib-target.sh"

version="${1:?usage: build-release.sh <version> <out-dir> [--target id]}"
out_dir="${2:?usage: build-release.sh <version> <out-dir> [--target id]}"
shift 2
se_parse_target_flag "$@"
se_resolve_target "$TARGET"
se_check_references_list
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
mkdir -p "$out_dir"
out_dir=$(cd -- "$out_dir" && pwd)
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$repo_root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$repo_root" rev-parse HEAD)}"

echo "== reference assemblies"
refs="${SE_BIN:-$project_root/_data/refs/$SE_FP16}"
if [ -n "${SE_BIN:-}" ]; then
    se_check_references "$refs"
else
    se_references "$refs"
fi
refs=$(cd -- "$refs" && pwd)

# The image files the build trusts, as "<path> <sha256>" lines; each path comes from the catalog
# coordinate (image-file:<tag>:<path>).
image_deps=""
for key in MSCORLIB_DLL SYSTEM_DLL SYSTEM_CORE_DLL SYSTEM_XML_DLL FACADE_NETSTANDARD_DLL; do
    coordinate_var="SE_DEP_${key}_COORDINATE" sha_var="SE_DEP_${key}_SHA256"
    image_deps+="${!coordinate_var#image-file:*:} ${!sha_var}"$'\n'
done
facade="${SE_DEP_FACADE_NETSTANDARD_DLL_COORDINATE#image-file:*:}"

stage="$project_root/_data/build/stage-${SE_FP16}"
rm -rf "$stage"
mkdir -p "$stage/out"
cp -r "$project_root/mod" "$project_root/assets" "$project_root/tests" "$project_root/capabilities.json" \
    "$project_root/TakaroConfig.txt.example" "$project_root/scripts/references.txt" "$stage/"

# Stamp the release version into the stage copy; TakaroPlugin.cs carries a release-please marker.
python3 -I - "$stage" "$version" <<'PY'
import re, sys
stage, version = sys.argv[1:3]
path = f"{stage}/mod/src/TakaroPlugin.cs"
text = open(path, encoding="utf-8").read()
text, n = re.subn(r'public const string Version = "[^"]*";', lambda _m: f'public const string Version = "{version}";', text)
if n != 1:
    sys.exit(f"{path}: expected exactly one version line, found {n}")
open(path, "w", encoding="utf-8", newline="").write(text)
PY

echo "== compile and contract tests ($SE_TOOLCHAIN)"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e SOURCE_DATE_EPOCH="$epoch" \
  -e IMAGE_DEPS="$image_deps" -e FACADE="$facade" \
  -v "$stage:/stage" -v "$refs:/refs:ro" -w /stage \
  "$SE_TOOLCHAIN" bash -c '
    set -euo pipefail
    while read -r path sha; do
        [ -n "$path" ] && echo "$sha  $path" | sha256sum --check --quiet -
    done <<< "$IMAGE_DEPS"
    # .NET Framework 4.8 API, not Mono'"'"'s own class library: that one has methods the real server lacks.
    api=/usr/lib/mono/4.8-api
    refs=(-nostdlib -noconfig -r:$api/mscorlib.dll -r:$api/System.dll -r:$api/System.Core.dll -r:$api/System.Xml.dll)
    for a in $(cat references.txt); do refs+=("-r:/refs/$a"); done
    icon=(-resource:assets/icon-256.png,TakaroSpaceEngineers.icon-256.png)
    mapfile -t sources < <(find mod/src -name "*.cs" | LC_ALL=C sort)
    csc -nologo -langversion:7.3 -optimize+ -deterministic -debug- -pathmap:/stage=/takaro -platform:x64 \
      -target:library -out:out/Takaro.SpaceEngineers.dll "${refs[@]}" "${icon[@]}" "${sources[@]}"
    # The contract tests leave out the two sources that touch game types (as scripts/test.sh does),
    # so they need only Newtonsoft.Json.dll at run time.
    mkdir -p out/tests
    cp /refs/Newtonsoft.Json.dll out/tests/
    mapfile -t tested < <(find mod/src tests -name "*.cs" ! -path "mod/src/Game/SpaceEngineersGame.cs" ! -path "mod/src/TakaroPlugin.cs" | LC_ALL=C sort)
    csc -nologo -langversion:7.3 -target:exe -out:out/tests/contract-tests.exe \
      -r:/refs/Newtonsoft.Json.dll -r:"$FACADE" "${icon[@]}" "${tested[@]}"
    mono out/tests/contract-tests.exe capabilities.json
  '

echo "== package"
name="${SE_ARTIFACT_MOD/\{version\}/$version}"
SE_VERSION="$version" SE_EPOCH="$epoch" SE_REVISION_SHA="$revision" \
python3 -I - "$stage" "$out_dir/$name" <<'PY'
import hashlib, json, os, sys, time, zipfile
stage, dest = sys.argv[1:3]
version = os.environ["SE_VERSION"]
stamp = time.gmtime(max(int(os.environ["SE_EPOCH"]), 315532800))[:6]
MOD = "Takaro"
DLL = f"{MOD}/Takaro.SpaceEngineers.dll"

files = {
    DLL: open(os.path.join(stage, "out", "Takaro.SpaceEngineers.dll"), "rb").read(),
    f"{MOD}/TakaroConfig.txt.example": open(os.path.join(stage, "TakaroConfig.txt.example"), "rb").read(),
}
identity = {
    "target": os.environ["SE_TARGET"], "fingerprint": os.environ["SE_FINGERPRINT"],
    "connectorVersion": version, "sourceRevision": os.environ["SE_REVISION_SHA"],
    "game": "space-engineers", "platform": os.environ["SE_PLATFORM"], "revision": os.environ["SE_REVISION"],
}
files[f"{MOD}/takaro-target.json"] = (json.dumps(identity, sort_keys=True) + "\n").encode()
references = "".join(f"  {entry.replace(':', ' sha256 ', 1)}\n" for entry in os.environ["SE_REFERENCES"].split(";"))
files[f"{MOD}/PROVENANCE.txt"] = (
    f"takaro-space-engineers {version} for the Space Engineers dedicated server, Steam build {os.environ['SE_REVISION']}\n"
    f"Takaro.SpaceEngineers.dll sha256 {hashlib.sha256(files[DLL]).hexdigest()}\n"
    f"compiled with csc from {os.environ['SE_TOOLCHAIN']} (.NET Framework 4.8 reference assemblies) against:\n"
    f"{references}").encode()

for name in files:
    parts = name.split("/")
    if parts[1] in ("TakaroConfig.txt", "players.json", "bans.json", "Logs"):
        sys.exit(f"refusing to package operator state {name}")
with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for name in sorted(files):
        entry = zipfile.ZipInfo(name, stamp)
        entry.compress_type = zipfile.ZIP_DEFLATED
        entry.external_attr = (0o100644 << 16)
        z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
open(dest + ".meta.json", "w").write(json.dumps(identity, sort_keys=True) + "\n")
PY
sha256sum "$stage/out/Takaro.SpaceEngineers.dll" "$out_dir/$name"
