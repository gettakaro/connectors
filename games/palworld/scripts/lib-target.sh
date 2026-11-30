#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
palworld_repo_root() { takaro_repo_root; }
palworld_resolve_target() { takaro_resolve_target palworld PALWORLD "${1:-}"; }
palworld_parse_target_flag() { takaro_parse_target_flag "$@"; }
