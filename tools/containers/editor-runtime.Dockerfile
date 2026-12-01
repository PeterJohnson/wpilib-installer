# Acceptance-only Linux desktop libraries. No compiler, Node or .NET SDK.
FROM ubuntu:26.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    python3 python3-venv xvfb xauth fontconfig fonts-dejavu-core gsettings-desktop-schemas \
    libgtk-3-0t64 libnss3 libasound2t64 libgbm1 libegl1 libgles2 libgl1 libgl1-mesa-dri \
    libxss1 libxkbcommon0 libx11-xcb1 libxcb-shape0 libxcb-xfixes0 \
    && rm -rf /var/lib/apt/lists/*

# Match the repository-pinned verification tooling; it is only the test driver.
COPY pyproject.toml /tmp/driver/pyproject.toml
COPY tooling /tmp/driver/tooling
RUN python3 -m venv /opt/acceptance && /opt/acceptance/bin/pip install /tmp/driver \
    && rm -rf /tmp/driver
ENV PATH="/opt/acceptance/bin:${PATH}"
