#!/usr/bin/env bash
# Builds the Arma 3 release zip for one catalog target: takaro-arma3-<server build>-<version>.zip,
# holding the @takaro folder for Linux and Windows servers.
#
#   games/arma3/scripts/build-release.sh <version> <out-dir> [--target <id>]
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
arma3_parse_target_flag "$@"
arma3_resolve_target "$TARGET"
mkdir -p "$out"
out=$(cd -- "$out" && pwd)
SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$root" log -1 --format=%ct)}"
revision="${TAKARO_SOURCE_REVISION:-$(git -C "$root" rev-parse HEAD)}"
export SOURCE_DATE_EPOCH
stage="$root/bin/release"
# Compile from scratch, so that building twice compares two compilations.
export ARMA3_CACHE="${ARMA3_CACHE:-$root/bin/cache}"
rm -rf "$ARMA3_CACHE/target"
"$script_dir/build.sh" "$stage" "$version"

zip="$out/${ARMA3_ARTIFACT_MOD/\{version\}/$version}"
ARMA3_VERSION="$version" ARMA3_REVISION_SHA="$revision" python3 -I - "$stage" "$zip" <<'PY'
import json, os, sys, time, zipfile
stage, dest = sys.argv[1:3]
env = os.environ
identity = {
    "target": env["ARMA3_TARGET"], "fingerprint": env["ARMA3_FINGERPRINT"],
    "connectorVersion": env["ARMA3_VERSION"], "sourceRevision": env["ARMA3_REVISION_SHA"],
    "game": "arma3", "platform": env["ARMA3_PLATFORM"], "revision": env["ARMA3_REVISION"],
}
body = json.dumps(identity, sort_keys=True) + "\n"
with open(os.path.join(stage, "@takaro", "takaro-target.json"), "w") as f:
    f.write(body)
stamp = time.gmtime(max(int(env["SOURCE_DATE_EPOCH"]), 315532800))[:6]
names = sorted(os.path.relpath(os.path.join(d, f), stage) for d, _, fs in os.walk(os.path.join(stage, "@takaro")) for f in fs)
with zipfile.ZipFile(dest, "w") as z:
    for name in names:
        info = zipfile.ZipInfo(name, stamp)
        info.external_attr = 0o100644 << 16
        z.writestr(info, open(os.path.join(stage, name), "rb").read(), zipfile.ZIP_DEFLATED, 9)
with open(dest + ".meta.json", "w") as f:
    f.write(body)
PY
sha256sum "$zip"
