#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
soulmask_repo_root() { takaro_repo_root; }
soulmask_resolve_target() { takaro_resolve_target soulmask SOULMASK "${1:-}"; }
soulmask_parse_target_flag() { takaro_parse_target_flag "$@"; }
