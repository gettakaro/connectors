#!/usr/bin/env bash
# The catalog target the Arma 3 release build uses. Source it, do not run it.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
arma3_repo_root() { takaro_repo_root; }
arma3_resolve_target() { takaro_resolve_target arma3 ARMA3 "${1:-}"; }
arma3_parse_target_flag() { takaro_parse_target_flag "$@"; }
