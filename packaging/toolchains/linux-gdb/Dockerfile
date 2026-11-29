# Ubuntu 22.04 keeps the debugger usable on the supported older glibc baseline.
FROM ubuntu:22.04@sha256:b000e69a50ff940390233025e7a337fb8469b509e2334fa4d018ac30f3e18cdb
# Python development files are deliberate: the recipe must exclude Python even
# on a producer machine where configure could otherwise auto-detect it.
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    build-essential bison flex texinfo pkg-config python3-dev ca-certificates \
    && rm -rf /var/lib/apt/lists/*
