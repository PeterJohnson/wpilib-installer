# Development prerequisite for the SDK acceptance project, not a client runtime.
FROM ubuntu:26.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends g++-14 \
    && rm -rf /var/lib/apt/lists/*
