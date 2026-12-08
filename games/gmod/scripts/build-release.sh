#!/usr/bin/env bash
# Builds the Garry's Mod release zip for one catalog target:
#   takaro-gmod-<target>-<version>.zip, unpacked by the operator into the server's garrysmod/ folder.
#
#   games/gmod/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# The connector is plain Lua, so nothing is compiled. The zip holds addons/takaro (the addon, its icon, the licences and
# takaro-target.json) and lua/bin with the two third-party server modules for the target's platform, 32- and 64-bit.
# Every download is pinned by SHA-256 in the catalog target and cached under $TAKARO_MAINT_CACHE/gmod.
# The unit tests run first, in the pinned Debian image; set LUAJIT to use a local interpreter instead.
set -euo pipefail
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
project_root=$(cd -- "$script_dir/.." && pwd)
repo_root=$(cd -- "$project_root/../.." && pwd)
. "$script_dir/lib-target.sh"

usage="usage: build-release.sh <version> <out-dir> [--target id]"
version="${1:?$usage}"
out_dir="${2:?$usage}"
shift 2
gmod_parse_target_flag "$@"
gmod_resolve_target "$TARGET"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
case "$GMOD_PLATFORM" in
    linux) archs="LINUX LINUX64";;
    windows) archs="WIN32 WIN64";;
    *) echo "unknown platform '$GMOD_PLATFORM'" >&2; exit 2;;
esac
mkdir -p "$out_dir"
out_dir=$(cd -- "$out_dir" && pwd)
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$repo_root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$repo_root" rev-parse HEAD)}"
cache="${TAKARO_MAINT_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/takaro-maint}/gmod"
mkdir -p "$cache/downloads"

fetch() { # fetch <url> <sha256> <file>
    local url="$1" sha="$2" file="$cache/downloads/$3"
    if [ ! -f "$file" ] || ! echo "$sha  $file" | sha256sum -c --quiet - 2>/dev/null; then
        curl -fsSL --retry 3 "$url" -o "$file.part"
        mv "$file.part" "$file"
    fi
    echo "$sha  $file" | sha256sum -c --quiet - || { echo "checksum mismatch: $url" >&2; exit 1; }
}
modules=()
for module in GWSOCKETS ENGINESPEW; do
    url="GMOD_DEP_${module}_LICENSE_URL" sha="GMOD_DEP_${module}_LICENSE_SHA256"
    fetch "${!url}" "${!sha}" "LICENSE-${module,,}.txt"
    for arch in $archs; do
        url="GMOD_DEP_${module}_${arch}_URL" sha="GMOD_DEP_${module}_${arch}_SHA256"
        fetch "${!url}" "${!sha}" "gmsv_${module,,}_${arch,,}.dll"
        modules+=("gmsv_${module,,}_${arch,,}.dll")
    done
done

echo "== unit tests"
"$script_dir/test.sh"

echo "== package"
name="${GMOD_ARTIFACT_ADDON/\{version\}/$version}"
GMOD_VERSION="$version" GMOD_EPOCH="$epoch" GMOD_REVISION_SHA="$revision" \
python3 -I - "$project_root" "$cache/downloads" "$out_dir/$name" "${modules[@]}" <<'PY'
import json, os, re, sys, time, zipfile
project, downloads, dest, *modules = sys.argv[1:]
stamp = time.gmtime(max(int(os.environ["GMOD_EPOCH"]), 315532800))[:6]
version = os.environ["GMOD_VERSION"]
read = lambda *p: open(os.path.join(*p), "rb").read()

files = {}
addon = os.path.join(project, "mod", "addons", "takaro")
for dirpath, _dirs, names in os.walk(addon):
    for f in names:
        path = os.path.join(dirpath, f)
        files["addons/takaro/" + os.path.relpath(path, addon).replace(os.sep, "/")] = read(path)
files["addons/takaro/data_static/takaro/icon.png"] = read(project, "assets", "icon-256.png")
# The release version goes into the packed copy; the tracked source keeps its own.
main = "addons/takaro/lua/autorun/server/takaro.lua"
text, n = re.subn(rb'(?m)^local VERSION = "[^"]*"', b'local VERSION = "' + version.encode() + b'"', files[main])
if n != 1:
    sys.exit("takaro.lua: expected exactly one VERSION line")
files[main] = text
for m in modules:
    files["lua/bin/" + m] = read(downloads, m)
for m in ("gwsockets", "enginespew"):
    files[f"addons/takaro/licenses/LICENSE-{m}.txt"] = read(downloads, f"LICENSE-{m}.txt")
identity = {
    "target": os.environ["GMOD_TARGET"], "fingerprint": os.environ["GMOD_FINGERPRINT"],
    "connectorVersion": version, "sourceRevision": os.environ["GMOD_REVISION_SHA"],
    "game": "gmod", "platform": os.environ["GMOD_PLATFORM"], "revision": os.environ["GMOD_REVISION"],
}
files["addons/takaro/takaro-target.json"] = (json.dumps(identity, sort_keys=True) + "\n").encode()

with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for name in sorted(files):
        entry = zipfile.ZipInfo(name, stamp)
        entry.external_attr = 0o100644 << 16
        z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
open(dest + ".meta.json", "w").write(json.dumps(identity, sort_keys=True) + "\n")
PY
sha256sum "$out_dir/$name"
