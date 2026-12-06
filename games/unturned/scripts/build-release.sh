#!/usr/bin/env bash
# Builds the Unturned release zip for one catalog target:
#   takaro-unturned-<target>-<version>.zip, unpacked by the operator into <server>/Modules
#   (it creates Modules/Takaro/).
#
#   games/unturned/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# Takaro.Unturned.dll is compiled with the Mono C# compiler of the pinned mono image against the
# six server assemblies the target pins (Assembly-CSharp.dll, com.rlabrecque.steamworks.net.dll,
# Newtonsoft.Json.dll, SDG.NetTransport.dll, UnityEngine.CoreModule.dll, UnityEngine.dll), fetched
# from the pinned depot manifest by `takaro-maint steam references` and checked by sha256, plus the
# image's netstandard facade, also checked by sha256. UNTURNED_MANAGED=<dir> (a server's
# Unturned_Headless_Data/Managed, or any directory holding the six assemblies) uses that directory
# instead; it is hash-checked the same way. The contract tests run against the same sources before
# anything is packaged. Building twice gives the same bytes.
set -euo pipefail
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
project_root=$(cd -- "$script_dir/.." && pwd)
repo_root=$(cd -- "$project_root/../.." && pwd)
# shellcheck source=lib-target.sh
. "$script_dir/lib-target.sh"

version="${1:?usage: build-release.sh <version> <out-dir> [--target id]}"
out_dir="${2:?usage: build-release.sh <version> <out-dir> [--target id]}"
shift 2
unturned_parse_target_flag "$@"
unturned_resolve_target "$TARGET"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
mkdir -p "$out_dir"
out_dir=$(cd -- "$out_dir" && pwd)
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$repo_root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$repo_root" rev-parse HEAD)}"

echo "== reference assemblies"
refs="${UNTURNED_MANAGED:-$project_root/_data/refs/$UNTURNED_FP16}"
if [ -n "${UNTURNED_MANAGED:-}" ]; then
    unturned_check_references "$refs"
else
    unturned_references "$refs"
fi
refs=$(cd -- "$refs" && pwd)

# The facade's path inside the image comes from the catalog coordinate (image-file:<tag>:<path>).
facade="${UNTURNED_DEP_NETSTANDARD_DLL_COORDINATE#image-file:*:}"

stage="$project_root/_data/build/stage-${UNTURNED_FP16}"
rm -rf "$stage"
mkdir -p "$stage/out"
cp -r "$project_root/mod" "$project_root/assets" "$project_root/tests" "$project_root/capabilities.json" \
    "$project_root/TakaroConfig.txt.example" "$stage/"

# Stamp the release version into the stage copy. TakaroNexus.cs carries a release-please marker;
# Takaro.module is JSON (no marker possible) and takes the numeric four-part form Unturned's module
# loader parses (0.1.0-dev.abc1234 -> 0.1.0.0).
python3 -I - "$stage" "$version" <<'PY'
import re, sys
stage, version = sys.argv[1:3]
numeric = re.match(r"^([0-9]+)\.([0-9]+)\.([0-9]+)", version)
if not numeric:
    sys.exit(f"version {version} does not start with major.minor.patch")
module_version = ".".join(numeric.groups()) + ".0"
for path, pattern, repl in (
    (f"{stage}/mod/src/TakaroNexus.cs", r'public const string Version = "[^"]*";', f'public const string Version = "{version}";'),
    (f"{stage}/mod/Takaro.module", r'"Version":\s*"[^"]*"', f'"Version": "{module_version}"'),
):
    text = open(path, encoding="utf-8").read()
    text, n = re.subn(pattern, lambda _m: repl, text)
    if n != 1:
        sys.exit(f"{path}: expected exactly one version line, found {n}")
    open(path, "w", encoding="utf-8", newline="").write(text)
PY

echo "== compile and contract tests ($UNTURNED_TOOLCHAIN)"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e SOURCE_DATE_EPOCH="$epoch" \
  -e FACADE="$facade" -e FACADE_SHA256="$UNTURNED_DEP_NETSTANDARD_DLL_SHA256" \
  -v "$stage:/stage" -v "$refs:/refs:ro" -w /stage \
  "$UNTURNED_TOOLCHAIN" bash -c '
    set -euo pipefail
    echo "$FACADE_SHA256  $FACADE" | sha256sum --check --quiet -
    refs=(-r:/refs/Assembly-CSharp.dll -r:/refs/com.rlabrecque.steamworks.net.dll -r:/refs/Newtonsoft.Json.dll
          -r:/refs/UnityEngine.CoreModule.dll -r:/refs/UnityEngine.dll -r:/refs/SDG.NetTransport.dll
          -r:"$FACADE" -r:System.Net.Http.dll)
    icon=(-resource:assets/icon-256.png,TakaroUnturned.icon-256.png)
    mapfile -t sources < <(find mod/src -name "*.cs" | LC_ALL=C sort)
    csc -nologo -langversion:7.3 -optimize+ -deterministic -debug- -pathmap:/stage=/takaro -target:library \
      -out:out/Takaro.Unturned.dll "${refs[@]}" "${icon[@]}" "${sources[@]}"
    # The contract tests leave out the two sources that touch game types (as scripts/test.sh does),
    # so they need only Newtonsoft.Json.dll at run time.
    mkdir -p out/tests
    cp /refs/Newtonsoft.Json.dll out/tests/
    mapfile -t tested < <(find mod/src tests -name "*.cs" ! -path "mod/src/Game/UnturnedGame.cs" ! -path "mod/src/TakaroNexus.cs" | LC_ALL=C sort)
    csc -nologo -langversion:7.3 -target:exe -out:out/tests/contract-tests.exe \
      -r:/refs/Newtonsoft.Json.dll -r:"$FACADE" -r:System.Net.Http.dll "${icon[@]}" "${tested[@]}"
    mono out/tests/contract-tests.exe capabilities.json
  '

echo "== package"
name="${UNTURNED_ARTIFACT_MOD/\{version\}/$version}"
UNTURNED_VERSION="$version" UNTURNED_EPOCH="$epoch" UNTURNED_REVISION_SHA="$revision" \
python3 -I - "$stage" "$out_dir/$name" <<'PY'
import hashlib, json, os, sys, time, zipfile
stage, dest = sys.argv[1:3]
version = os.environ["UNTURNED_VERSION"]
stamp = time.gmtime(max(int(os.environ["UNTURNED_EPOCH"]), 315532800))[:6]
MOD = "Takaro"
DLL = f"{MOD}/Bin/Takaro.Unturned.dll"

files = {
    DLL: open(os.path.join(stage, "out", "Takaro.Unturned.dll"), "rb").read(),
    f"{MOD}/Takaro.module": open(os.path.join(stage, "mod", "Takaro.module"), "rb").read(),
    f"{MOD}/TakaroConfig.txt.example": open(os.path.join(stage, "TakaroConfig.txt.example"), "rb").read(),
}
identity = {
    "target": os.environ["UNTURNED_TARGET"], "fingerprint": os.environ["UNTURNED_FINGERPRINT"],
    "connectorVersion": version, "sourceRevision": os.environ["UNTURNED_REVISION_SHA"],
    "game": "unturned", "platform": os.environ["UNTURNED_PLATFORM"], "revision": os.environ["UNTURNED_REVISION"],
}
files[f"{MOD}/takaro-target.json"] = (json.dumps(identity, sort_keys=True) + "\n").encode()
references = "".join(f"  {entry.replace(':', ' sha256 ', 1)}\n" for entry in os.environ["UNTURNED_REFERENCES"].split(";"))
files[f"{MOD}/PROVENANCE.txt"] = (
    f"takaro-unturned {version} for the Unturned dedicated server, Steam build {os.environ['UNTURNED_REVISION']}\n"
    f"Bin/Takaro.Unturned.dll sha256 {hashlib.sha256(files[DLL]).hexdigest()}\n"
    f"compiled with csc from {os.environ['UNTURNED_TOOLCHAIN']} against:\n{references}").encode()

for name in files:
    parts = name.split("/")
    if parts[1] in ("TakaroConfig.txt", "players.json", "Logs"):
        sys.exit(f"refusing to package operator state {name}")
with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for name in sorted(files):
        entry = zipfile.ZipInfo(name, stamp)
        entry.compress_type = zipfile.ZIP_DEFLATED
        entry.external_attr = (0o100644 << 16)
        z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
open(dest + ".meta.json", "w").write(json.dumps(identity, sort_keys=True) + "\n")
PY
sha256sum "$stage/out/Takaro.Unturned.dll" "$out_dir/$name"
