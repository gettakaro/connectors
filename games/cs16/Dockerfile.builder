# Builds the Counter-Strike 1.6 connector for Linux and Windows servers, both 32-bit. Debian 11 keeps the Linux library
# loadable on old systems (glibc 2.31). The packages come from a snapshot, so the same file gives the same tools.
FROM rust:1.90-bullseye@sha256:cfb3f582db21e4b4168bffa96397db118d288f1c55026cf016911e147476184e
RUN S=http://snapshot.debian.org/archive D=20251001T000000Z \
 && printf 'deb [check-valid-until=no] %s/debian/%s bullseye main\ndeb [check-valid-until=no] %s/debian-security/%s bullseye-security main\n' $S $D $S $D > /etc/apt/sources.list \
 && apt-get update && apt-get install -y --no-install-recommends g++-multilib g++-mingw-w64-i686 python3 zip \
 && rm -rf /var/lib/apt/lists/* && rustup target add i686-unknown-linux-gnu i686-pc-windows-gnu
