#!/usr/bin/env bash
# Builds the release zip of one Source game served by the shared SourceMod plugin, for one catalog
# target: takaro-<game>-<target>-<version>.zip, unpacked by the operator into the server's game folder
# (left4dead2/ or cstrike/).
#
#   games/source-sm/scripts/build-release.sh <game> <version> <out-dir> [--target <id>]
#
# Each game's games/<game>/scripts/build-release.sh is a one-line wrapper that names the game.
#
# The plugin is games/<game>/.../takaro_<game>.sp, which includes the game-neutral core from
# games/source-sm/scripting. It is compiled with the pinned SourceMod 1.13 spcomp64 inside the pinned
# Debian image, against the Linux ProjectSky extension includes, with zero warnings allowed. A .smx
# runs on both Windows and Linux, so both platform zips carry the same plugin and differ only in the
# extension binaries (32- and 64-bit). Every download is pinned by SHA-256 in the catalog target and
# cached under $TAKARO_MAINT_CACHE/source-sm.
#
# The zip holds addons/sourcemod/{plugins,extensions,scripting,licenses}, the config template
# cfg/sourcemod/takaro_<game>.cfg, addons/sourcemod/data/takaro_<game>_icon.png (the game icon) and
# addons/sourcemod/takaro-target.json (the target identity).
# The unit-test plugins (games/source-sm/tests/*_test.sp) are compiled next to it into the stage's
# out/ folder and never shipped. Set SPCOMP to compile with a local SourceMod compiler instead of the
# pinned image (development only).
set -euo pipefail
shared_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
repo_root=$(cd -- "$shared_root/../.." && pwd)
. "$repo_root/scripts/lib/target.sh"

usage="usage: build-release.sh <game> <version> <out-dir> [--target id]"
game="${1:?$usage}"
version="${2:?$usage}"
out_dir="${3:?$usage}"
shift 3
case "$game" in *[!a-z0-9]*|"") echo "invalid game id '$game'" >&2; exit 2;; esac
project_root="$repo_root/games/$game"
[ -f "$project_root/mod/addons/sourcemod/scripting/takaro_$game.sp" ] \
    || { echo "games/$game has no takaro_$game.sp" >&2; exit 2; }
takaro_parse_target_flag "$@"
takaro_resolve_target "$game" SRC "$TARGET"
case "$version" in *[!A-Za-z0-9._+-]*|"") echo "invalid version '$version'" >&2; exit 2;; esac
case "$SRC_PLATFORM" in linux|windows) ;; *) echo "unknown platform '$SRC_PLATFORM'" >&2; exit 2;; esac
mkdir -p "$out_dir"
out_dir=$(cd -- "$out_dir" && pwd)
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$repo_root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$repo_root" rev-parse HEAD)}"

cache="${TAKARO_MAINT_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/takaro-maint}/source-sm"
mkdir -p "$cache/downloads"

fetch() { # fetch <url> <sha256> <file>
    local url="$1" sha="$2" file="$cache/downloads/$3"
    if [ ! -f "$file" ] || ! echo "$sha  $file" | sha256sum -c --quiet - 2>/dev/null; then
        curl -fsSL --retry 3 "$url" -o "$file.part"
        mv "$file.part" "$file"
    fi
    echo "$sha  $file" | sha256sum -c --quiet - || { echo "checksum mismatch: $url" >&2; exit 1; }
}
fetch "$SRC_DEP_SOURCEMOD_URL" "$SRC_DEP_SOURCEMOD_SHA256" sourcemod-linux.tar.gz
fetch "$SRC_DEP_WEBSOCKET_LINUX_URL" "$SRC_DEP_WEBSOCKET_LINUX_SHA256" websocket-linux.zip
fetch "$SRC_DEP_JSON_LINUX_URL" "$SRC_DEP_JSON_LINUX_SHA256" json-linux.zip
if [ "$SRC_PLATFORM" = windows ]; then
    fetch "$SRC_DEP_WEBSOCKET_WINDOWS_URL" "$SRC_DEP_WEBSOCKET_WINDOWS_SHA256" websocket-windows.zip
    fetch "$SRC_DEP_JSON_WINDOWS_URL" "$SRC_DEP_JSON_WINDOWS_SHA256" json-windows.zip
fi
fetch "$SRC_DEP_WEBSOCKET_LICENSE_URL" "$SRC_DEP_WEBSOCKET_LICENSE_SHA256" LICENSE-sm-ext-websocket.txt
fetch "$SRC_DEP_JSON_LICENSE_URL" "$SRC_DEP_JSON_LICENSE_SHA256" LICENSE-sm-ext-json.txt

stage="$project_root/_data/build/stage-${SRC_FP16}"
rm -rf "$stage"
mkdir -p "$stage/src" "$stage/include" "$stage/sm" "$stage/out"
unzip_to() { python3 -I -m zipfile -e "$1" "$2"; }
for ext in websocket json; do
    mkdir -p "$stage/ext-$ext-linux"
    unzip_to "$cache/downloads/$ext-linux.zip" "$stage/ext-$ext-linux"
    cp -r "$stage/ext-$ext-linux/addons/sourcemod/scripting/include/." "$stage/include/"
    if [ "$SRC_PLATFORM" = windows ]; then
        mkdir -p "$stage/ext-$ext-windows"
        unzip_to "$cache/downloads/$ext-windows.zip" "$stage/ext-$ext-windows"
    fi
done
tar -xzf "$cache/downloads/sourcemod-linux.tar.gz" -C "$stage/sm" addons/sourcemod/scripting

# The shipped sources: the game's plugin and includes plus the shared core. The release version goes
# into the plugin the server reports; the tracked source keeps its own.
scripting="$project_root/mod/addons/sourcemod/scripting"
cp "$scripting"/takaro_"$game".sp "$scripting"/takaro_"$game"_*.inc "$shared_root"/scripting/takaro_source_*.inc "$stage/src/"
(cd "$stage/src" && ls) > "$stage/shipped-sources.txt"
cp "$shared_root"/tests/*_test.sp "$stage/src/"
python3 -I - "$stage/src/takaro_$game.sp" "$version" <<'PY'
import re, sys
path, version = sys.argv[1:3]
text = open(path, encoding="utf-8").read()
text, n = re.subn(r'(?m)^#define PLUGIN_VERSION "[^"]*"', f'#define PLUGIN_VERSION "{version}"', text)
if n != 1:
    sys.exit(f"{path}: expected exactly one PLUGIN_VERSION line")
open(path, "w", encoding="utf-8").write(text)
PY
plugins="takaro_$game"
for test_plugin in "$shared_root"/tests/*_test.sp; do
    test_plugin="${test_plugin##*/}"
    plugins="$plugins ${test_plugin%.sp}"
done

echo "== takaro_$game.smx (SourceMod spcomp64)"
if [ -n "${SPCOMP:-}" ]; then
    for plugin in $plugins; do
        "$SPCOMP" "$stage/src/$plugin.sp" -i "$stage/src" -i "$stage/include" \
            -i "$stage/sm/addons/sourcemod/scripting/include" -o "$stage/out/$plugin.smx" >>"$stage/spcomp.log" 2>&1 \
            || { cat "$stage/spcomp.log" >&2; exit 1; }
    done
else
    docker run --rm -e OWNER="$(id -u):$(id -g)" -e PLUGINS="$plugins" -v "$stage:/stage" "$SRC_TOOLCHAIN" bash -c '
        set -euo pipefail
        trap "chown -R $OWNER /stage" EXIT
        cd /stage
        for plugin in $PLUGINS; do
            sm/addons/sourcemod/scripting/spcomp64 src/$plugin.sp -i src -i include \
                -i sm/addons/sourcemod/scripting/include -o out/$plugin.smx >>spcomp.log 2>&1 \
                || { cat spcomp.log >&2; exit 1; }
        done
    '
fi
if grep -qi "warning" "$stage/spcomp.log"; then
    cat "$stage/spcomp.log" >&2
    echo "spcomp warnings are not allowed" >&2
    exit 1
fi
# spcomp stamps the wall-clock __DATE__/__TIME__ into the plugin's version block (SourceMod's
# core.inc) and has no SOURCE_DATE_EPOCH support. The .smx is uncompressed and unchecksummed, so the
# two same-length strings are set to the commit time; the build is then byte-for-byte reproducible.
python3 -I - "$stage/out/takaro_$game.smx" "$epoch" <<'PY'
import re, sys, time
path, epoch = sys.argv[1], int(sys.argv[2])
data = open(path, "rb").read()
if data[:4] != b"FFPS" or data[6] != 0:
    sys.exit(f"{path}: not an uncompressed SMX file")
stamp = time.gmtime(epoch)
date, clock = time.strftime("%m/%d/%Y", stamp).encode(), time.strftime("%H:%M:%S", stamp).encode()
data, n = re.subn(rb"\n[0-9]{2}/[0-9]{2}/[0-9]{4}\x08[0-9]{2}:[0-9]{2}:[0-9]{2}", b"\n" + date + b"\x08" + clock, data)
if n != 1:
    sys.exit(f"{path}: expected one compile date/time stamp, found {n}")
open(path, "wb").write(data)
PY

echo "== package"
name="${SRC_ARTIFACT_PLUGIN/\{version\}/$version}"
SRC_GAME="$game" SRC_VERSION="$version" SRC_EPOCH="$epoch" SRC_REVISION_SHA="$revision" \
python3 -I - "$project_root" "$stage" "$cache/downloads" "$out_dir/$name" <<'PY'
import json, os, sys, time, zipfile
project, stage, downloads, dest = sys.argv[1:5]
game = os.environ["SRC_GAME"]
platform = os.environ["SRC_PLATFORM"]
plugin = f"takaro_{game}"
stamp = time.gmtime(max(int(os.environ["SRC_EPOCH"]), 315532800))[:6]
SM = "addons/sourcemod"

files = {}
for ext in ("websocket", "json"):
    root = os.path.join(stage, f"ext-{ext}-{platform}", SM, "extensions")
    for dirpath, _dirs, names in os.walk(root):
        for f in names:
            path = os.path.join(dirpath, f)
            rel = os.path.relpath(path, root).replace(os.sep, "/")
            files[f"{SM}/extensions/{rel}"] = open(path, "rb").read()
files[f"{SM}/plugins/{plugin}.smx"] = open(os.path.join(stage, "out", f"{plugin}.smx"), "rb").read()
for f in open(os.path.join(stage, "shipped-sources.txt")).read().split():
    files[f"{SM}/scripting/{f}"] = open(os.path.join(stage, "src", f), "rb").read()
# The game's own icon (from the dedicated server's resource/game.ico), served by getGameIcon.
files[f"{SM}/data/{plugin}_icon.png"] = open(os.path.join(project, "assets", "icon.png"), "rb").read()
files[f"cfg/sourcemod/{plugin}.cfg"] = open(os.path.join(project, "mod", "cfg", "sourcemod", f"{plugin}.cfg"), "rb").read()
for f in ("LICENSE-sm-ext-websocket.txt", "LICENSE-sm-ext-json.txt"):
    files[f"{SM}/licenses/{f}"] = open(os.path.join(downloads, f), "rb").read()
identity = {
    "target": os.environ["SRC_TARGET"], "fingerprint": os.environ["SRC_FINGERPRINT"],
    "connectorVersion": os.environ["SRC_VERSION"], "sourceRevision": os.environ["SRC_REVISION_SHA"],
    "game": game, "platform": platform, "revision": os.environ["SRC_REVISION"],
}
files[f"{SM}/takaro-target.json"] = (json.dumps(identity, sort_keys=True) + "\n").encode()

expected = ".ext.so" if platform == "linux" else ".ext.dll"
for ext in ("websocket", "json"):
    for arch in ("", "x64/"):
        if f"{SM}/extensions/{arch}{ext}{expected}" not in files:
            sys.exit(f"the {ext} extension zip has no {arch}{ext}{expected}")
if any(name.endswith("_test.sp") or name.endswith("_test.smx") for name in files):
    sys.exit("refusing to package a unit-test plugin")
if f"{SM}/data/{plugin}_bans.txt" in files:
    sys.exit("refusing to package connector state")

with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for name in sorted(files):
        entry = zipfile.ZipInfo(name, stamp)
        entry.compress_type = zipfile.ZIP_DEFLATED
        entry.external_attr = 0o100644 << 16
        z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
open(dest + ".meta.json", "w").write(json.dumps(identity, sort_keys=True) + "\n")
PY
sha256sum "$stage/out/takaro_$game.smx" "$out_dir/$name"
