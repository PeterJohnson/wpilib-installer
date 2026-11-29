#!/usr/bin/env bash
set -euo pipefail
cd /work
jobs="${1:-4}"
if ! [[ "$jobs" =~ ^[1-8]$ ]]; then echo "Build jobs must be between 1 and 8" >&2; exit 1; fi
mkdir -p home deps build stage logs
export LC_ALL=C.UTF-8 TZ=UTC
export SOURCE_DATE_EPOCH="$(python3 -c 'import json; print(json.load(open("/recipe/source-lock.json"))["source_date_epoch"])')"
export CFLAGS='-O2 -g -ffile-prefix-map=/work=.'
export CXXFLAGS="$CFLAGS"
# The build environment deliberately has Python headers/libraries installed.
dpkg-query -W > logs/build-packages.txt
python3-config --includes > logs/python-available.log
mkdir -p build/invalid-python-option
if (cd build/invalid-python-option && /work/unpacked/gdb-17.2/gdb/configure --disable-python --enable-option-checking=fatal) > logs/invalid-python-option.log 2>&1; then
    echo 'The obsolete Python option was unexpectedly accepted' >&2
    exit 1
fi
grep 'unrecognized options: --disable-python' logs/invalid-python-option.log
# Each private prefix contains static archives only. Do not pass
# --with-libexpat-type=static: it also selects libm.a and breaks the PIE link.
for library in gmp mpfr expat; do
    mkdir -p build/$library
    (
        cd build/$library
        case "$library" in
            gmp) /work/unpacked/gmp-6.3.0/configure --host=x86_64-linux-gnu --prefix=/work/deps --enable-static --disable-shared --enable-fat ;;
            mpfr) /work/unpacked/mpfr-4.1.0/configure --host=x86_64-linux-gnu --prefix=/work/deps --with-gmp=/work/deps --enable-static --disable-shared ;;
            expat) /work/unpacked/expat-2.8.1/configure --host=x86_64-linux-gnu --prefix=/work/deps --enable-static --disable-shared ;;
        esac
        make -j"$jobs"
        make install
    ) > logs/$library.log 2>&1
    echo "Built static $library"
done
mkdir -p build/gdb
(
    cd build/gdb
    /work/unpacked/gdb-17.2/configure \
        --build=x86_64-linux-gnu --host=x86_64-linux-gnu --target=aarch64-linux-gnu \
        --prefix=/tmp/frc --program-prefix=aarch64-systemcore2027-linux-gnu- \
        --with-sysroot=/tmp/frc/aarch64-linux-gnu/sysroot \
        --libdir=/tmp/frc/aarch64-linux-gnu/sysroot/usr/lib \
        --disable-nls --disable-werror --disable-multilib --disable-sim \
        --with-expat --with-libexpat-prefix=/work/deps \
        --with-gmp=/work/deps --with-mpfr=/work/deps \
        --with-zstd=no --without-python --without-python-libdir --without-guile \
        --without-debuginfod --without-lzma --without-babeltrace --without-intel-pt \
        --without-xxhash --without-curses --without-amd-dbgapi \
        --disable-source-highlight --disable-tui --without-system-readline
    make -j"$jobs" all-gdb
    make DESTDIR=/work/stage install-gdb
) > logs/gdb.log 2>&1
strip --strip-debug stage/tmp/frc/bin/aarch64-systemcore2027-linux-gnu-gdb
stage/tmp/frc/bin/aarch64-systemcore2027-linux-gnu-gdb --nx --nh --configuration > logs/configuration.txt
readelf -d stage/tmp/frc/bin/aarch64-systemcore2027-linux-gnu-gdb > logs/dynamic.txt
if grep -E 'NEEDED.*(python|expat|gmp|mpfr)' logs/dynamic.txt; then
    echo 'Unexpected private dependency escaped static linkage' >&2
    exit 1
fi
grep -- '--without-python' logs/configuration.txt
echo 'Built debugger with no Python runtime dependency'
