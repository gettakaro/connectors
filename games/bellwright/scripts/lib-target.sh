#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
bellwright_repo_root() { takaro_repo_root; }
bellwright_resolve_target() { takaro_resolve_target bellwright BELLWRIGHT "${1:-}"; }
bellwright_parse_target_flag() { takaro_parse_target_flag "$@"; }
