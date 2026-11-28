# Acceptance display/graphics dependencies; never shipped in the installer.
FROM ubuntu:26.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    python3 xvfb xauth libx11-6 libxext6 libxi6 libxrandr2 libxcursor1 libxfixes3 \
    libxss1 libxkbcommon0 libegl1 libgl1 libgl1-mesa-dri libglib2.0-0t64 fonts-dejavu-core \
    && rm -rf /var/lib/apt/lists/*
