#!/usr/bin/env bash
# The catalog target the Voxel Turf release build uses. Source it, do not run it.
# shellcheck source=../../../scripts/lib/target.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/../../../scripts/lib/target.sh"
voxelturf_repo_root() { takaro_repo_root; }
voxelturf_resolve_target() { takaro_resolve_target voxelturf VOXELTURF "${1:-}"; }
voxelturf_parse_target_flag() { takaro_parse_target_flag "$@"; }
