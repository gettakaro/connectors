#!/usr/bin/env bash
# The catalog target the Counter-Strike 1.6 release build uses. Source it, do not run it.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
cs16_repo_root() { takaro_repo_root; }
cs16_resolve_target() { takaro_resolve_target cs16 CS16 "${1:-}"; }
cs16_parse_target_flag() { takaro_parse_target_flag "$@"; }
