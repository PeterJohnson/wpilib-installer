#!/usr/bin/env bash
set -euo pipefail
# Keep unrelated hosted-runner repositories out of this operation. Both mirrors
# serve Ubuntu's archive; every pocket still requires the Ubuntu archive key.
# Prefer the Azure mirror used by hosted runners when Canonical's public hosts
# are unreachable. Never continue using a partially refreshed security index.
source_list=$(mktemp)
trap 'rm -f "$source_list"' EXIT
chmod 644 "$source_list"
options=(-o "Dir::Etc::sourcelist=$source_list" -o 'Dir::Etc::sourceparts=-'
    -o 'APT::Get::List-Cleanup=0' -o 'APT::Update::Error-Mode=any'
    -o 'Acquire::ForceIPv4=true' -o 'Acquire::Retries=2'
    -o 'Acquire::https::Timeout=15')
for mirror in https://azure.archive.ubuntu.com/ubuntu https://archive.ubuntu.com/ubuntu; do
    : > "$source_list"
    for pocket in noble noble-updates noble-security; do
        printf 'deb [signed-by=/usr/share/keyrings/ubuntu-archive-keyring.gpg] %s %s main universe restricted multiverse\n' "$mirror" "$pocket" >> "$source_list"
    done
    if sudo apt-get "${options[@]}" update && sudo apt-get "${options[@]}" install -y \
        7zip libxkbcommon-x11-0 libxcb-icccm4 libxcb-image0 libxcb-keysyms1 \
        libxcb-render-util0 libxcb-cursor0 libxcb-shape0 libxcb-xfixes0 \
        libxcb-sync1 libx11-xcb1 "$@"; then
        exit 0
    fi
    echo "Ubuntu dependency setup failed using $mirror; trying the next signed mirror." >&2
done
echo 'No Ubuntu mirror completed dependency setup.' >&2
exit 1
