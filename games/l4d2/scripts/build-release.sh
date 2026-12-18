#!/usr/bin/env bash
# Builds the Left 4 Dead 2 release zip for one catalog target: takaro-l4d2-<target>-<version>.zip.
#
#   games/l4d2/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# The plugin is shared with the other Source games; games/source-sm/scripts/build-release.sh does the work.
set -euo pipefail
exec bash "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/../../source-sm/scripts/build-release.sh" l4d2 "$@"
