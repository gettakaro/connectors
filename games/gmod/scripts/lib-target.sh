#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
gmod_repo_root() { takaro_repo_root; }
gmod_resolve_target() { takaro_resolve_target gmod GMOD "${1:-}"; }
gmod_parse_target_flag() { takaro_parse_target_flag "$@"; }
