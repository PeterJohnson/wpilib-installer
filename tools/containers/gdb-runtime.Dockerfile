# QEMU is test infrastructure, never part of the installed SDK. Copy its static
# executable instead of its package dependencies, which include host Python.
FROM ubuntu:26.04 AS emulator
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends qemu-user \
    && rm -rf /var/lib/apt/lists/*
FROM ubuntu:26.04
COPY --from=emulator /usr/bin/qemu-aarch64 /usr/bin/qemu-aarch64
