#!/usr/bin/env bash
# Own a headless compositor for the external native accessibility probe.
set -euo pipefail
if [ "$#" -ne 3 ] && { [ "$#" -ne 4 ] || [ "$4" != --contrast ]; }; then
    echo "Usage: $0 APPLICATION WORK REPORT.json [--contrast]" >&2
    exit 2
fi
runtime=$(mktemp -d)
compositor_pid=
cleanup() {
    if [ -n "$compositor_pid" ]; then
        kill "$compositor_pid" 2>/dev/null || true
        wait "$compositor_pid" 2>/dev/null || true
    fi
    rm -rf "$runtime"
}
trap cleanup EXIT
export XDG_RUNTIME_DIR="$runtime" WAYLAND_DISPLAY=wayland-acceptance
unset DISPLAY
mkdir -p "$(dirname "$3")"
weston --backend=headless --renderer=pixman --socket="$WAYLAND_DISPLAY" \
    --idle-time=0 --width=1440 --height=1000 --no-config \
    --log="${3%.json}.weston.log" &
compositor_pid=$!
for attempt in {1..100}; do
    if [ -S "$runtime/$WAYLAND_DISPLAY" ]; then break; fi
    if ! kill -0 "$compositor_pid" 2>/dev/null; then
        echo 'Headless compositor exited before opening its socket.' >&2
        exit 1
    fi
    sleep 0.1
done
if [ ! -S "$runtime/$WAYLAND_DISPLAY" ]; then
    echo 'Timed out waiting for the headless compositor socket.' >&2
    exit 1
fi
/usr/bin/python3 tools/check_client_atspi.py --backend wayland \
    --app "$1" --work "$2" --report "$3"

# Artifact-only accessibility retests can omit this newer application contract.
if [ "${4:-}" = --contrast ]; then
    /usr/bin/python3 tools/check_client_contrast.py --backend wayland \
        --app "$1" --work "${2}-contrast" --report "${3%.json}-contrast.json"
fi
