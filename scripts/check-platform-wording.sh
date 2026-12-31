#!/usr/bin/env bash
# Fails when a published connector text says a connector works on one server OS "only" (or a
# similar phrase) without giving the reason. Server owners read "Linux only" as "impossible on
# Windows", when usually nobody has tested it yet. Write one of these instead (which one:
# games/README-template.md, Rules):
#   "Works on Windows and Linux."                        (tested on both)
#   "Not tested on Windows yet. Tell us if you try it."  (one line in Known issues)
#   "Needs a Linux server. No Windows version yet."      (no Windows build of the connector)
# Keep "only" for an OS that is really impossible (for example the game ships no server build for
# it), say why, and put an allow marker on the same line or the line above:
#   <!-- platform-only: the game has no Linux server build -->
# Usage: scripts/check-platform-wording.sh [file...]   (no arguments: every published text)
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"

if [ "$#" -gt 0 ]; then
  files=("$@")
else
  mapfile -t files < <(git ls-files 'README.md' 'games/README-template.md' 'games/README-contract.md' \
    'games/*/README.md' 'games/*/UPGRADING.md' 'games/*/connector.json')
fi

# awk has no \b, so word edges are spelled out: B before a phrase, E after it.
os='(linux|windows)'
B='(^|[^a-z])'
E='([^a-z]|$)'
patterns=(
  "${B}${os}[- ]only${E}"
  "${B}only (runs |works |loads )?(on|for|in|under) (a |an |the )?${os}${E}"
  "${B}only supports? (a |an |the )?${os}${E}"
  "${B}${os} (dedicated )?(servers? |hosts? |builds? )?only${E}"
  "${B}(does not|doesn't|won't|will not|cannot|can't) (work|run|load) (on|under) (a |an |the )?${os}${E}"
  "${B}no ${os} support${E}"
  "${B}${os} (is |are )?(not supported|unsupported)${E}"
)
regex="$(IFS='|'; echo "${patterns[*]}")"

status=0
for file in "${files[@]}"; do
  [ -f "$file" ] || continue
  hits="$(awk -v re="$regex" '
    { line = tolower($0) }
    line ~ re && line !~ /platform-only:/ && prev !~ /platform-only:/ { printf "%s:%d: %s\n", FILENAME, NR, $0 }
    { prev = line }
  ' "$file")"
  if [ -n "$hits" ]; then
    printf '%s\n' "$hits"
    status=1
  fi
done

if [ "$status" -ne 0 ]; then
  cat >&2 <<'MSG'

Platform wording: do not say that the connector works on one OS only. Use the wording in
games/README-template.md (Rules), such as "Not tested on Windows yet. Tell us if you try it.". If the other OS is truly impossible,
give the reason and add <!-- platform-only: <reason> --> on that line or the line above.
MSG
fi
exit "$status"
