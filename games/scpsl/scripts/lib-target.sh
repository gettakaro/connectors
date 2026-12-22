#!/usr/bin/env bash
# The catalog target every SCP:SL script builds against.
#
# Source it, do not run it. `scpsl_resolve_target [target-id]` exports the SCPSL_* keys
# `takaro-maint targets resolve` produces (toolchain image, reference hashes, artifact name), so
# no script here hard-codes a game build, an image digest or a reference assembly.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
scpsl_repo_root() { takaro_repo_root; }
scpsl_resolve_target() { takaro_resolve_target scpsl SCPSL "${1:-}"; }
scpsl_parse_target_flag() { takaro_parse_target_flag "$@"; }

# scpsl_references <dest> -- the server assemblies the plugin compiles against, fetched from the
# pinned depot manifest by `takaro-maint steam references` (the Managed subset only, never the whole
# depot), then checked against the catalog hashes. Needs scpsl_resolve_target first.
scpsl_references() {
    local dest="${1:?scpsl_references <dest>}"
    "${TAKARO_MAINT}" steam references --game scpsl --target "${SCPSL_TARGET}" --dest "$dest" >/dev/null
    scpsl_check_references "$dest"
}

# scpsl_check_references <dir> -- every pinned reference in <dir> hashes to the catalog value.
# SCPSL_REFERENCES is "<file>:<sha256>;..." for each file build.references selects.
scpsl_check_references() {
    local dir="${1:?scpsl_check_references <dir>}" entry name sha
    local -a entries
    [ -n "${SCPSL_REFERENCES:-}" ] || { echo "SCPSL_REFERENCES is not set; resolve the target first" >&2; return 2; }
    IFS=';' read -r -a entries <<< "${SCPSL_REFERENCES}"
    for entry in "${entries[@]}"; do
        name="${entry%%:*}"
        sha="${entry#*:}"
        if ! printf '%s  %s\n' "$sha" "${dir}/${name}" | sha256sum --check --status; then
            echo "error: ${dir}/${name} is not the ${name} that ${SCPSL_TARGET} pins (sha256 ${sha})" >&2
            return 5
        fi
    done
}

# scpsl_newtonsoft <dest> -- the pinned Newtonsoft.Json package's net45 assembly into <dest>.
scpsl_newtonsoft() {
    local dest="${1:?scpsl_newtonsoft <dest>}" pkg
    mkdir -p "$dest"
    pkg="$dest/newtonsoft.json.nupkg"
    printf '%s  %s\n' "$SCPSL_DEP_NEWTONSOFT_JSON_SHA256" "$pkg" | sha256sum --check --status 2>/dev/null \
        || curl -fsSL --retry 3 -o "$pkg" "$SCPSL_DEP_NEWTONSOFT_JSON_URL"
    printf '%s  %s\n' "$SCPSL_DEP_NEWTONSOFT_JSON_SHA256" "$pkg" | sha256sum --check --quiet -
    python3 -I -c 'import sys,zipfile; open(sys.argv[2],"wb").write(zipfile.ZipFile(sys.argv[1]).read("lib/net45/Newtonsoft.Json.dll"))' \
        "$pkg" "$dest/Newtonsoft.Json.dll"
}
