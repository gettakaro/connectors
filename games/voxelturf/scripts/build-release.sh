#!/usr/bin/env bash
# Builds the Voxel Turf release zip for one catalog target: takaro-voxelturf-<server build>-<version>.zip,
# holding mods/takaro (unzip into the server folder) and takaro-relay (the relay for Windows and Linux).
#
#   games/voxelturf/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# Building twice from the same commit gives the same bytes.
set -euo pipefail
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
root=$(cd -- "$script_dir/.." && pwd)
# shellcheck source=lib-target.sh
. "$script_dir/lib-target.sh"

usage="usage: build-release.sh <version> <out-dir> [--target id]"
version="${1:?$usage}"
out="${2:?$usage}"
shift 2
voxelturf_parse_target_flag "$@"
voxelturf_resolve_target "$TARGET"
mkdir -p "$out"
out=$(cd -- "$out" && pwd)
SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$root" rev-parse HEAD)}"
export SOURCE_DATE_EPOCH
work="$root/bin/release"
# Compile from scratch, so that building twice compares two compilations.
export VOXELTURF_CACHE="${VOXELTURF_CACHE:-$root/bin/cache}"
rm -rf "$VOXELTURF_CACHE/target"
"$script_dir/build.sh" "$work" "$version"

zip="$out/${VOXELTURF_ARTIFACT_MOD/\{version\}/$version}"
VOXELTURF_VERSION="$version" VOXELTURF_REVISION_SHA="$revision" python3 -I - "$work/stage" "$zip" <<'PY'
import json, os, sys, time, zipfile
stage, dest = sys.argv[1:3]
env = os.environ
identity = {
    "target": env["VOXELTURF_TARGET"], "fingerprint": env["VOXELTURF_FINGERPRINT"],
    "connectorVersion": env["VOXELTURF_VERSION"], "sourceRevision": env["VOXELTURF_REVISION_SHA"],
    "game": "voxelturf", "platform": env["VOXELTURF_PLATFORM"], "revision": env["VOXELTURF_REVISION"],
}
body = json.dumps(identity, sort_keys=True) + "\n"
with open(os.path.join(stage, "takaro-relay", "takaro-target.json"), "w") as f:
    f.write(body)
stamp = time.gmtime(max(int(env["SOURCE_DATE_EPOCH"]), 315532800))[:6]
names = sorted(os.path.relpath(os.path.join(d, f), stage) for d, _, fs in os.walk(stage) for f in fs)
with zipfile.ZipFile(dest, "w") as z:
    for name in names:
        info = zipfile.ZipInfo(name.replace(os.sep, "/"), stamp)
        mode = 0o755 if name == os.path.join("takaro-relay", "takaro-voxelturf") else 0o644
        info.external_attr = (0o100000 | mode) << 16
        z.writestr(info, open(os.path.join(stage, name), "rb").read(), zipfile.ZIP_DEFLATED, 9)
with open(dest + ".meta.json", "w") as f:
    f.write(body)
PY
sha256sum "$zip"
