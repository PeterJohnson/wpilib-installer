#!/usr/bin/env bash
# Own the compositor for the external native accessibility probe.
set -euo pipefail
if [ "$#" -lt 3 ]; then
    echo "Usage: $0 APPLICATION WORK REPORT.json [--contrast] [--orca]" >&2
    exit 2
fi
original_arguments=("$@")
application=$1
work=$2
report=$3
shift 3
contrast=false
orca=()
for option in "$@"; do
    case "$option" in
        --contrast) contrast=true ;;
        --orca) orca=(--orca --allow-test-desktop) ;;
        *) echo "Unknown option: $option" >&2; exit 2 ;;
    esac
done
# Speech readers require an active window and a keyboard seat. The headless
# backend has no input seat; use a nested X11 compositor only for this test.
# The application below still receives no DISPLAY and must use Wayland.
if [ "${#orca[@]}" -gt 0 ] && [ "${WPILIB_ORCA_XVFB:-}" != 1 ]; then
    exec env WPILIB_ORCA_XVFB=1 xvfb-run -a bash "$0" "${original_arguments[@]}"
fi
backend=headless
if [ "${#orca[@]}" -gt 0 ]; then backend=x11; fi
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
mkdir -p "$(dirname "$report")"
weston --backend="$backend" --renderer=pixman --socket="$WAYLAND_DISPLAY" \
    --idle-time=0 --width=1440 --height=1000 --no-config \
    --log="${report%.json}.weston.log" &
compositor_pid=$!
for attempt in {1..100}; do
    if [ -S "$runtime/$WAYLAND_DISPLAY" ]; then break; fi
    if ! kill -0 "$compositor_pid" 2>/dev/null; then
        echo 'Compositor exited before opening its socket.' >&2
        exit 1
    fi
    sleep 0.1
done
if [ ! -S "$runtime/$WAYLAND_DISPLAY" ]; then
    echo 'Timed out waiting for the compositor socket.' >&2
    exit 1
fi
if [ "$backend" = x11 ]; then
    /usr/bin/python3 tools/orca_speech_probe.py --allow-test-desktop 'Weston Compositor - screen0'
fi
# The probe preserves DISPLAY only for Orca 46's XKB setup. It removes it
# from the application environment, and the contrast probe does the same.
/usr/bin/python3 tools/check_client_atspi.py --backend wayland \
    --app "$application" --work "$work" --report "$report" "${orca[@]}"

# Artifact-only accessibility retests can omit this newer application contract.
if [ "$contrast" = true ]; then
    /usr/bin/python3 tools/check_client_contrast.py --backend wayland \
        --app "$application" --work "${work}-contrast" --report "${report%.json}-contrast.json"
fi
