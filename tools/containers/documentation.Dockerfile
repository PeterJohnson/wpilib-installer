# Acceptance infrastructure only: none of these tools ships in the installer.
FROM debian:12-slim
RUN apt-get update && apt-get install -y --no-install-recommends \
    chromium python3 ca-certificates fonts-liberation \
    && rm -rf /var/lib/apt/lists/*
ENV HOME=/tmp/browser-home
