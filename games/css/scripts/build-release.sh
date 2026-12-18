#!/usr/bin/env bash
# Builds the Counter-Strike: Source release zip for one catalog target: takaro-css-<target>-<version>.zip.
#
#   games/css/scripts/build-release.sh <version> <out-dir> [--target <id>]
#
# The plugin is shared with the other Source games; games/source-sm/scripts/build-release.sh does the work.
set -euo pipefail
exec bash "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/../../source-sm/scripts/build-release.sh" css "$@"
