#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
astroneer_repo_root() { takaro_repo_root; }
astroneer_resolve_target() { takaro_resolve_target astroneer ASTRONEER "${1:-}"; }
astroneer_parse_target_flag() { takaro_parse_target_flag "$@"; }
