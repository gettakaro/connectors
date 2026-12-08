#!/usr/bin/env bash
# The catalog target every V Rising script builds against.
#
# Source it, do not run it. `vrising_resolve_target [target-id]` exports the VRISING_* keys
# `takaro-maint targets resolve` produces (toolchain image, pinned inputs, artifact name), so no
# script here hard-codes a game build, an image digest or a download.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
vrising_repo_root() { takaro_repo_root; }
vrising_resolve_target() { takaro_resolve_target vrising VRISING "${1:-}"; }
vrising_parse_target_flag() { takaro_parse_target_flag "$@"; }

# vrising_fetch <url> <sha256> <dest> -- download one pinned file, or keep the one already there.
vrising_fetch() {
    local url="${1:?}" sha="${2:?}" dest="${3:?}"
    if [ -f "$dest" ] && printf '%s  %s\n' "$sha" "$dest" | sha256sum --check --status; then return 0; fi
    mkdir -p "$(dirname -- "$dest")"
    curl -fsSL --retry 5 --retry-delay 5 --retry-all-errors --connect-timeout 20 --max-time 600 -o "$dest.part" "$url"
    if ! printf '%s  %s\n' "$sha" "$dest.part" | sha256sum --check --status; then
        rm -f "$dest.part"
        echo "error: $url is not the file ${VRISING_TARGET} pins (sha256 $sha)" >&2
        return 5
    fi
    mv -f "$dest.part" "$dest"
}

# vrising_bepinex <dest> -- a BepInEx folder to compile against: core/ from the pinned pack and interop/,
# the assemblies BepInEx generates on a server's first boot, generated here from the pinned server files by
# tools/generate-interop. Takes several minutes once per target; a finished folder is reused.
vrising_bepinex() {
    local dest="${1:?vrising_bepinex <dest>}" project work stamp
    project="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
    # The fingerprint covers the pinned inputs, the stamp covers the code that turns them into assemblies.
    stamp="$(cat "$project/scripts/lib-target.sh" "$project"/tools/generate-interop/*.cs* | sha256sum | cut -d' ' -f1)"
    if [ -f "$dest/.complete" ] && [ "$(cat "$dest/.complete")" = "$stamp" ]; then return 0; fi
    work="$project/_data/interop-work-${VRISING_FP16}"
    rm -rf "$dest" "$work"
    mkdir -p "$dest/interop" "$work/unity" "$work/pack"
    "${TAKARO_MAINT}" steam references --game vrising --target "${VRISING_TARGET}" --dest "$work/game" >/dev/null
    vrising_fetch "${VRISING_DEP_BEPINEX_PACK_URL}" "${VRISING_DEP_BEPINEX_PACK_SHA256}" "$work/pack.zip"
    vrising_fetch "${VRISING_DEP_UNITY_LIBS_URL}" "${VRISING_DEP_UNITY_LIBS_SHA256}" "$work/unity.zip"
    python3 -I - "$work" "$dest" <<'PY'
import pathlib, sys, zipfile
work, dest = map(pathlib.Path, sys.argv[1:3])
zipfile.ZipFile(work / "unity.zip").extractall(work / "unity")
prefix = "BepInExPack_V_Rising/"
with zipfile.ZipFile(work / "pack.zip") as pack:
    for name in pack.namelist():
        if name.startswith(prefix + "BepInEx/core/") and not name.endswith("/"):
            target = dest / "core" / name.rsplit("/", 1)[1]
        elif name == prefix + "dotnet/Microsoft.Extensions.Logging.Abstractions.dll":
            target = work / "pack" / name.rsplit("/", 1)[1]
        else:
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(pack.read(name))
PY
    echo "== generating the interop assemblies for ${VRISING_TARGET} (several minutes)" >&2
    docker run --rm -u "$(id -u):$(id -g)" --tmpfs /tmp:exec,mode=1777 -e HOME=/tmp/home -e DOTNET_NOLOGO=1 \
        -e UNITY_VERSION="${VRISING_DEP_UNITY_LIBS_COORDINATE##*:}" \
        -v "$project/tools/generate-interop:/tool:ro" -v "$work:/work:ro" -v "$dest:/bepinex" \
        "${VRISING_TOOLCHAIN}" bash -c '
            set -euo pipefail
            mkdir -p /tmp/home && cp -r /tool /tmp/tool && cd /tmp/tool
            dotnet build -c Release -o /tmp/generator -p:BepInExCore=/bepinex/core -p:LoggingDir=/work/pack -nologo -v:q -clp:ErrorsOnly
            dotnet /tmp/generator/generate-interop.dll /work/game/GameAssembly.dll /work/game/global-metadata.dat \
                "$UNITY_VERSION" /work/unity /bepinex/interop' >&2
    [ -f "$dest/interop/ProjectM.dll" ] || { echo "error: the generator wrote no ProjectM.dll" >&2; return 1; }
    rm -rf "$work"
    printf '%s\n' "$stamp" > "$dest/.complete"
}
