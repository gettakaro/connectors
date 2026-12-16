# Builds the relay for Windows and Linux servers and runs the Lua tests. Debian 11 keeps the Linux program
# runnable on every distribution with glibc 2.31 or newer; mingw-w64 links the Windows program. LuaJIT is
# pinned to the bullseye release, so a moved security archive cannot break the image.
FROM rust:1.90-bullseye@sha256:cfb3f582db21e4b4168bffa96397db118d288f1c55026cf016911e147476184e
RUN apt-get update \
 && apt-get install -y --no-install-recommends gcc-mingw-w64-x86-64 python3 zip \
    luajit=2.1.0~beta3+dfsg-5.3 libluajit-5.1-2=2.1.0~beta3+dfsg-5.3 libluajit-5.1-common=2.1.0~beta3+dfsg-5.3 \
 && rm -rf /var/lib/apt/lists/* \
 && rustup target add x86_64-pc-windows-gnu
