#!/usr/bin/env bash
# The catalog target every Space Engineers script builds against.
#
# Source it, do not run it. `se_resolve_target [target-id]` exports the SE_* keys
# `takaro-maint targets resolve` produces (toolchain image, reference hashes, artifact name), so
# no script here hard-codes a game build, an image digest or a reference assembly.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
se_repo_root() { takaro_repo_root; }
se_resolve_target() { takaro_resolve_target space-engineers SE "${1:-}"; }
se_parse_target_flag() { takaro_parse_target_flag "$@"; }

# se_references <dest> -- the server assemblies the plugin compiles against (the files
# scripts/references.txt names, all from DedicatedServer64), fetched from the pinned depot manifest
# by `takaro-maint steam references` (that subset only, never the 8 GB depot), then checked
# against the catalog hashes. Needs se_resolve_target first.
se_references() {
    local dest="${1:?se_references <dest>}"
    "${TAKARO_MAINT}" steam references --game space-engineers --target "${SE_TARGET}" --dest "$dest" >/dev/null
    se_check_references "$dest"
}

# se_check_references <dir> -- every pinned reference in <dir> hashes to the catalog value.
# SE_REFERENCES is "<file>:<sha256>;..." for each file build.references selects.
se_check_references() {
    local dir="${1:?se_check_references <dir>}" entry name sha
    local -a entries
    [ -n "${SE_REFERENCES:-}" ] || { echo "SE_REFERENCES is not set; resolve the target first" >&2; return 2; }
    IFS=';' read -r -a entries <<< "${SE_REFERENCES}"
    for entry in "${entries[@]}"; do
        name="${entry%%:*}"
        sha="${entry#*:}"
        if ! printf '%s  %s\n' "$sha" "${dir}/${name}" | sha256sum --check --status; then
            echo "error: ${dir}/${name} is not the ${name} that ${SE_TARGET} pins (sha256 ${sha})" >&2
            return 5
        fi
    done
}

# se_check_references_list -- scripts/references.txt (what build.sh compiles against) and the
# target's build.references name the same files, so the local and the release build cannot drift.
se_check_references_list() {
    local list pinned listed
    list="$(dirname -- "${BASH_SOURCE[0]}")/references.txt"
    pinned=$(tr ';' '\n' <<< "${SE_REFERENCES:?resolve the target first}" | cut -d: -f1 | LC_ALL=C sort)
    listed=$(grep -v '^[[:space:]]*$' "$list" | LC_ALL=C sort)
    if [ "$pinned" != "$listed" ]; then
        echo "error: scripts/references.txt and ${SE_TARGET} build.references name different files" >&2
        diff <(echo "$listed") <(echo "$pinned") >&2 || true
        return 5
    fi
}
