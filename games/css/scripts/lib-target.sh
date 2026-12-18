#!/usr/bin/env bash
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
css_repo_root() { takaro_repo_root; }
css_resolve_target() { takaro_resolve_target css SRC "${1:-}"; }
css_parse_target_flag() { takaro_parse_target_flag "$@"; }
