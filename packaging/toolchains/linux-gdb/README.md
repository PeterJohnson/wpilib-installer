# Linux Systemcore debugger build

This source recipe rebuilds GDB 17.2 for the OpenSDK `v2027-1` Systemcore
compiler. That release's Linux binary accidentally links to Python 3.10: its
build uses `--disable-python`, an option GDB does not recognize. The supported
configure spelling is `--without-python`. Windows and both macOS release
binaries already exclude Python. This recipe gives Linux the same feature
baseline, including Expat target descriptions, CLI and GDB/MI remote debugging.
Python scripting and Python-based pretty printers are unavailable on all four
platforms. No GDB source patches are applied.

The source lock pins GDB 17.2, GMP 6.3.0, MPFR 4.1.0 and Expat 2.8.1 by length
and SHA-256. Versions follow OpenSDK commit
`fa37698adc65d104d0aa46924d2d9c0055986cba`; MPFR is the GCC 14.3.0 prerequisite.
Initial pin review verified GDB's GNU signature (key
`F40ADB902B24264AA42E50BF92EDB04BFF325CF3`), GMP's GNU signature (key
`343C2FF0FBEE5EC2EDBEF399F3599FF828C67298`), MPFR against GCC's prerequisite
SHA-512 manifest, and Expat against its GitHub release digest. Builds use the
reviewed hashes, not newly downloaded signing keys.

```sh
docker build -t wpilib-gdb-builder:22.04 packaging/toolchains/linux-gdb
python -m installer_tooling.gdb_rebuild \
  --work build/gdb-build --output build/gdb-release \
  --image wpilib-gdb-builder:22.04
```

The Linux x64 build requires Docker and a prebuilt image. Source downloads are
verified before extraction; the compiler container runs with `--network none`
and cannot pull an image. `--offline` additionally prohibits source downloads
and requires a populated hash-addressed cache. Output appears only after the
binary architecture, dependency allowlist and feature configuration pass.
Build failures leave diagnostic logs in the work directory and no release
output. Each work/output directory must be new.

`payload/` contains the replacement debugger, a deterministic archive of all
four source archives with this recipe and its license, and build information.
`debugger.tar` preserves that payload's executable mode through CI artifact
transfer. `build-report.json` records the actual local image identity and build
package versions separately from installed content. The image's base is pinned,
but apt packages can advance: this is a source-reproducible procedure, not a
claim of bit-for-bit reproducibility across different builder images. A release
must pin the selected artifact's complete inventory in a **new** compiler package
version before using it. Rebuilding does not authorize replacing an existing
package version. No compiler lock or active catalog entry is changed by this
workflow.

The source archive includes upstream license texts as part of the original
source archives. It supports the corresponding-source handoff for this debugger;
it does not discharge the separate redistribution review for the entire SDK.
To rebuild from it, extract into a new directory, build the included Dockerfile,
extract each archive into `work/unpacked/`, and run:

```sh
mkdir -p work/home
docker run --rm --network none --pull never \
  --user "$(id -u):$(id -g)" -e HOME=/work/home \
  -v "$PWD/work:/work" -v "$PWD/recipe:/recipe:ro" \
  wpilib-gdb-builder:22.04 bash /recipe/build.sh 4
```

Only the normal Linux runtime libraries (`libc`, `libm`, `libstdc++`, `libgcc_s`)
remain dynamic. GMP, MPFR and Expat are private static dependencies. The installed
GDB remains PIE; the recipe does not disable ASLR. `tools/check_linux_debugger.py`
checks a supplied SDK without modifying it, using a Python-free Ubuntu 26.04
container and QEMU's AArch64 remote target. It checks relocation (including a
path with spaces), compilation, breakpoints, stepping and expressions through
both CLI and GDB/MI. Emulated target acceptance does not establish physical
Systemcore hardware or installed-client lifecycle coverage.
