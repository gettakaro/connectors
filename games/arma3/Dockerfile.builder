# Builds the extension for both server platforms. Debian 11 keeps the Linux library loadable on every
# distribution with glibc 2.31 or newer; mingw-w64 links the Windows DLL.
FROM rust:1.90-bullseye@sha256:cfb3f582db21e4b4168bffa96397db118d288f1c55026cf016911e147476184e
RUN apt-get update \
 && apt-get install -y --no-install-recommends gcc-mingw-w64-x86-64 python3 zip \
 && rm -rf /var/lib/apt/lists/* \
 && rustup target add x86_64-pc-windows-gnu
