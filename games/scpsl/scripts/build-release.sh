#!/usr/bin/env bash
# Builds the SCP:SL release zip for one catalog target:
#   takaro-scpsl-<target>-<version>.zip, unpacked by the operator into the server's LabAPI folder.
#
#   games/scpsl/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# Takaro.ScpSl.dll is compiled with the Mono C# compiler of the pinned mono image against the server
# assemblies the target pins (fetched from the pinned depot manifest, checked by sha256) and the
# pinned Newtonsoft.Json package, which the zip ships. SCPSL_MANAGED=<server>/SCPSL_Data/Managed uses
# that directory instead; it is hash-checked the same way. The contract tests run before anything is
# packaged. Building twice gives the same bytes.
set -euo pipefail
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
project_root=$(cd -- "$script_dir/.." && pwd)
repo_root=$(cd -- "$project_root/../.." && pwd)
# shellcheck source=lib-target.sh
. "$script_dir/lib-target.sh"

version="${1:?usage: build-release.sh <version> <out-dir> [--target id]}"
out_dir="${2:?usage: build-release.sh <version> <out-dir> [--target id]}"
shift 2
scpsl_parse_target_flag "$@"
scpsl_resolve_target "$TARGET"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
mkdir -p "$out_dir"
out_dir=$(cd -- "$out_dir" && pwd)
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$repo_root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$repo_root" rev-parse HEAD)}"

echo "== reference assemblies"
refs="${SCPSL_MANAGED:-$project_root/_data/refs/$SCPSL_FP16}"
if [ -n "${SCPSL_MANAGED:-}" ]; then
    scpsl_check_references "$refs"
else
    scpsl_references "$refs"
fi
refs=$(cd -- "$refs" && pwd)
json_dir="$project_root/_data/deps/$SCPSL_FP16"
scpsl_newtonsoft "$json_dir"

stage="$project_root/_data/build/stage-${SCPSL_FP16}"
rm -rf "$stage"
mkdir -p "$stage"
cp -r "$project_root/mod" "$project_root/assets" "$project_root/tests" "$project_root/scripts" \
    "$project_root/capabilities.json" "$project_root/TakaroConfig.txt.example" "$stage/"

# Stamp the release version into the stage copy (Plugin.cs carries the release-please marker).
python3 -I - "$stage/mod/src/Plugin.cs" "$version" <<'PY'
import re, sys
path, version = sys.argv[1:3]
text = open(path, encoding="utf-8").read()
text, n = re.subn(r'(const string ConnectorVersion = )"[^"]*";', lambda m: f'{m.group(1)}"{version}";', text)
if n != 1:
    sys.exit(f"{path}: expected exactly one version line, found {n}")
open(path, "w", encoding="utf-8", newline="").write(text)
PY

echo "== contract tests and compile ($SCPSL_TOOLCHAIN)"
BUILDER_IMAGE="$SCPSL_TOOLCHAIN" NEWTONSOFT="$json_dir/Newtonsoft.Json.dll" "$stage/scripts/test.sh"
SOURCE_DATE_EPOCH="$epoch" BUILDER_IMAGE="$SCPSL_TOOLCHAIN" SCPSL_MANAGED="$refs" \
    NEWTONSOFT="$json_dir/Newtonsoft.Json.dll" "$stage/scripts/build.sh"

echo "== package"
name="${SCPSL_ARTIFACT_MOD/\{version\}/$version}"
SCPSL_VERSION="$version" SCPSL_EPOCH="$epoch" SCPSL_REVISION_SHA="$revision" \
python3 -I - "$stage" "$out_dir/$name" <<'PY'
import hashlib, json, os, sys, time, zipfile
stage, dest = sys.argv[1:3]
version = os.environ["SCPSL_VERSION"]
stamp = time.gmtime(max(int(os.environ["SCPSL_EPOCH"]), 315532800))[:6]
CONFIG = "configs/global/Takaro"
DLL = "plugins/global/Takaro.ScpSl.dll"

def read(*parts):
    with open(os.path.join(stage, *parts), "rb") as handle:
        return handle.read()

files = {
    DLL: read("bin", "Takaro.ScpSl.dll"),
    "dependencies/global/Newtonsoft.Json.dll": read("bin", "Newtonsoft.Json.dll"),
    f"{CONFIG}/TakaroConfig.txt.example": read("TakaroConfig.txt.example"),
}
identity = {
    "target": os.environ["SCPSL_TARGET"], "fingerprint": os.environ["SCPSL_FINGERPRINT"],
    "connectorVersion": version, "sourceRevision": os.environ["SCPSL_REVISION_SHA"],
    "game": "scpsl", "platform": os.environ["SCPSL_PLATFORM"], "revision": os.environ["SCPSL_REVISION"],
}
files[f"{CONFIG}/takaro-target.json"] = (json.dumps(identity, sort_keys=True) + "\n").encode()
references = "".join(f"  {entry.replace(':', ' sha256 ', 1)}\n" for entry in os.environ["SCPSL_REFERENCES"].split(";"))
files[f"{CONFIG}/PROVENANCE.txt"] = (
    f"takaro-scpsl {version} for the SCP: Secret Laboratory dedicated server, Steam build {os.environ['SCPSL_REVISION']}\n"
    f"{DLL} sha256 {hashlib.sha256(files[DLL]).hexdigest()}\n"
    f"compiled with csc from {os.environ['SCPSL_TOOLCHAIN']} against:\n{references}").encode()

with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for name in sorted(files):
        entry = zipfile.ZipInfo(name, stamp)
        entry.compress_type = zipfile.ZIP_DEFLATED
        entry.external_attr = (0o100644 << 16)
        z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
open(dest + ".meta.json", "w").write(json.dumps(identity, sort_keys=True) + "\n")
PY
sha256sum "$stage/bin/Takaro.ScpSl.dll" "$out_dir/$name"
