#!/usr/bin/env bash
# The catalog target every Unturned script builds against.
#
# Source it, do not run it. `unturned_resolve_target [target-id]` exports the UNTURNED_* keys
# `takaro-maint targets resolve` produces (toolchain image, reference hashes, artifact name), so
# no script here hard-codes a game build, an image digest or a reference assembly.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
unturned_repo_root() { takaro_repo_root; }
unturned_resolve_target() { takaro_resolve_target unturned UNTURNED "${1:-}"; }
unturned_parse_target_flag() { takaro_parse_target_flag "$@"; }

# unturned_references <dest> -- the six server assemblies the module compiles against
# (Assembly-CSharp.dll, com.rlabrecque.steamworks.net.dll, Newtonsoft.Json.dll, SDG.NetTransport.dll,
# UnityEngine.CoreModule.dll, UnityEngine.dll), fetched from the pinned depot manifest by
# `takaro-maint steam references` (the Managed subset only, never the whole depot), then checked
# against the catalog hashes. Needs unturned_resolve_target first.
unturned_references() {
    local dest="${1:?unturned_references <dest>}"
    "${TAKARO_MAINT}" steam references --game unturned --target "${UNTURNED_TARGET}" --dest "$dest" >/dev/null
    unturned_check_references "$dest"
}

# unturned_check_references <dir> -- every pinned reference in <dir> hashes to the catalog value.
# UNTURNED_REFERENCES is "<file>:<sha256>;..." for each file build.references selects.
unturned_check_references() {
    local dir="${1:?unturned_check_references <dir>}" entry name sha
    local -a entries
    [ -n "${UNTURNED_REFERENCES:-}" ] || { echo "UNTURNED_REFERENCES is not set; resolve the target first" >&2; return 2; }
    IFS=';' read -r -a entries <<< "${UNTURNED_REFERENCES}"
    for entry in "${entries[@]}"; do
        name="${entry%%:*}"
        sha="${entry#*:}"
        if ! printf '%s  %s\n' "$sha" "${dir}/${name}" | sha256sum --check --status; then
            echo "error: ${dir}/${name} is not the ${name} that ${UNTURNED_TARGET} pins (sha256 ${sha})" >&2
            return 5
        fi
    done
}
