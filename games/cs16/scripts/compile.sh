#!/usr/bin/env bash
# Runs inside the builder image: tests, then both plugins into <out>.
#   compile.sh test|linux|windows ... [out]
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../core"
out=/out
flags=(-std=c++14 -O2 -Wall -Wextra -fno-rtti -fno-exceptions -fvisibility=hidden -ffunction-sections
  "-DTAKARO_VERSION=\"$TAKARO_VERSION\"" "-ffile-prefix-map=$(cd .. && pwd)=takaro")
sources=(../module/plugin.cpp ../module/rehlds.cpp)

run_test() { cargo test --locked; }

run_linux() {
  local t=i686-unknown-linux-gnu
  cargo build --locked --release --target $t
  # The engine does not keep the stack aligned, so every function must expect only 4 bytes.
  g++ -m32 -fPIC -mincoming-stack-boundary=2 -msse2 "${flags[@]}" -shared -o "$out/takaro_mm_i386.so" "${sources[@]}" \
    "$CARGO_TARGET_DIR/$t/release/libtakaro.a" -static-libgcc -static-libstdc++ -lpthread -ldl -lm \
    -Wl,--version-script=../module/exports.map,--gc-sections,-z,nodelete,-z,defs,--build-id=none
  strip "$out/takaro_mm_i386.so"
}

run_windows() {
  local t=i686-pc-windows-gnu
  cargo build --locked --release --target $t
  i686-w64-mingw32-g++ -D_WIN32_WINNT=0x0601 -mstackrealign -msse2 "${flags[@]}" -shared -o "$out/takaro_mm.dll" "${sources[@]}" ../module/exports.def \
    "$CARGO_TARGET_DIR/$t/release/libtakaro.a" -static -lws2_32 -luserenv -lntdll -lbcrypt -ladvapi32 \
    -Wl,--gc-sections,--no-insert-timestamp,--exclude-all-symbols
  i686-w64-mingw32-strip "$out/takaro_mm.dll"
}

for step in "$@"; do "run_$step"; done
