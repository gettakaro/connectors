#!/usr/bin/env bash
# check-init-order.sh <unstripped .so>: the constructor that starts the init thread must run after
# every static initializer of the plugin's own sources (see the link step in build.sh).
set -euo pipefail
so=$1
syms=$(nm "$so")
ctor=$(awk '$3 ~ /TakaroPluginInit/ { print $1; exit }' <<<"$syms")
[ -n "$ctor" ] || { echo "  !! TakaroPluginInit not found in $so" >&2; exit 1; }
# .init_array entries, in the order the loader runs them.
read -r off size < <(readelf -SW "$so" | awk '$2 == ".init_array" { print $5, $6 }')
entries=$(od -A n -t x8 -v -j $((16#$off)) -N $((16#$size)) "$so" | tr -s ' ' '\n' | sed '/^$/d' | sed 's/^0*//')
idx() { local want=${1#"${1%%[!0]*}"} i=0 e; for e in $entries; do [ "$e" = "$want" ] && { echo $i; return; }; i=$((i+1)); done; echo -1; }
ci=$(idx "$ctor")
[ "$ci" -ge 0 ] || { echo "  !! TakaroPluginInit is not in .init_array" >&2; exit 1; }
bad=0
for src in src/*.cpp; do
  name=$(basename "$src")
  addr=$(awk -v n="_GLOBAL__sub_I_$name" '$3 == n { print $1; exit }' <<<"$syms")
  [ -n "$addr" ] || continue
  i=$(idx "$addr")
  if [ "$i" -gt "$ci" ]; then echo "  !! static init of $name runs after the init thread starts" >&2; bad=1; fi
done
[ "$bad" = 0 ] || exit 1
echo "  OK  init thread starts after every static initializer"
