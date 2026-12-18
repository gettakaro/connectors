#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
l4d2_repo_root() { takaro_repo_root; }
l4d2_resolve_target() { takaro_resolve_target l4d2 SRC "${1:-}"; }
l4d2_parse_target_flag() { takaro_parse_target_flag "$@"; }
