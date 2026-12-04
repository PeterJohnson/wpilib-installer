# First real WPILib SDK slice

The implemented slice is **Java development for Systemcore on Linux x64, Windows x64,
macOS Intel and macOS Apple Silicon**, using
WPILib **2027.0.0-alpha-7 → 2027.0.0-alpha-8**. These are development feeds,
not a complete production catalog. The checked-in lock deliberately rejects
targets outside that matrix. The [C++ recipe](../cpp/README.md) and
[Systemcore compiler recipe](../toolchains/README.md) extend the shared SDK through
the same native acceptance workflow. Editor integration, additional vendor
dependencies, and physical Systemcore deployment remain work to do.
The pinned alpha SDK requires Ubuntu 26.04, Windows 11 or macOS 15; its baseline
is separate from the manager's broader runtime support.

## Sources and package boundaries

[`../wpilib-sdk-lock.json`](../wpilib-sdk-lock.json) pins the official
[alpha 7](https://github.com/wpilibsuite/allwpilib/releases/tag/v2027.0.0-alpha-7) and
[alpha 8](https://github.com/wpilibsuite/allwpilib/releases/tag/v2027.0.0-alpha-8)
platform installer downloads by URL, length, and published SHA-256. The lock records
allwpilib and GradleRIO source commits and license URLs. The importer verifies the
entire archive before reading its exact nested artifacts member. It never runs
either legacy installer executable. Linux uses a nested TAR, macOS uses a TAR
inside a DMG, and Windows uses a ZIP inside an ISO. Disk-image imports require
7-Zip on the **packaging host** (Homebrew `sevenzip` on macOS); they do not mount
images or add 7-Zip to the end-user prerequisites. The exact inner member is also
length/hash pinned, and extractor output is bounded by that length.

The installed-layout inventory records every selected file's length, SHA-256 and
executable bit, plus contained symlinks. Unselected legacy payload is ignored;
the Systemcore C++ sysroot has case-sensitive filename pairs that must not be
flattened into a portable Java package. Selected duplicate names, missing files,
escaping links and modified inputs fail closed and leave no publishable output.

| Component | Publisher | Owned content | Dependencies |
| --- | --- | --- | --- |
| `org.wpilib.jdk` | distribution | Platform-specific Temurin 25.0.4.1+1 runtime/compiler, legal notices and links in `jdk/`; private runtime DLLs on Windows | None |
| `org.wpilib.gradle` | distribution | Gradle 9.4.1 ZIP and expanded distribution in `gradle/distributions/` | JDK |
| `org.wpilib.build` | gradlerio | GradleRIO, plugin marker, plugin dependency closure, required parent POMs and license | Gradle, JDK |
| `org.wpilib.sdk.common` | core | Shared Maven native archives, JNI libraries and simulation dependencies for the selected host and Systemcore; upstream notices | None |
| `org.wpilib.java` | core | WPILib Java libraries, annotation processors, commands, sources, Java/test dependency closure and Maven metadata | Shared SDK, build support, Gradle, JDK |

Maven modules shared with GradleRIO belong to build support; there is no duplicate
file ownership. Both native debug and release configurations are included.
Native archives retain their original headers, licenses and notices; trimming
those upstream archives is outside this first recipe. Desktop tools, full C++
SDK/toolchain, Romi/XRP binaries, VS Code, and user Gradle caches are excluded.
Third-party JARs/ZIPs retain their embedded notices and associated POMs.
The lock also explicitly selects license files and archive members for signed
inline review. Their original bytes stay in the payload; the review copy uses
UTF-8, with explicit Latin-1 decoding for the Ant notices. Identical texts are
displayed once per component. These packaging revisions add that metadata.

The [acceptance project](java/build.gradle) uses the pinned GradleRIO plugin and
its dependency APIs. Each target lock records the expected buildscript, compile, runtime,
annotation processor, JUnit, Systemcore JNI, desktop JNI and simulation inputs.
It includes the selected artifact POMs, available Gradle module metadata, required
parent/BOM metadata, and Java sources. Versioned Maven paths need no generated
`maven-metadata.xml`, installation-time resolver, or modification of user caches.
Acceptance compares the actual resolved coordinates against that target lock
with an empty Gradle cache and blocked external networking, using the installed
JDK and Gradle. macOS uses universal host-native artifacts plus an architecture-
specific JDK; Windows uses its own native classifier. Windows records have no
POSIX execute bits, including when normalized on a Linux packaging host.

SDK component versions are explicitly allocated in the lock. Shared SDK data is
`2027.0.7.2` / `2027.0.8.2`; Java and GradleRIO are `2027.0.7.3` /
`2027.0.8.3`. JDK and Gradle stay at `25.0.4.1002` and `9.4.1.3` because their
complete definitions are identical across both releases. The last field is a
packaging revision. These revisions include signed license review metadata and
exact dependency constraints for the tested closure. Upstream versions remain
in provenance; publisher repository revisions are separate.

The recipe rejects same-version definition changes, including provenance or
release-date changes. Run-specific provenance is recorded in `provenance.json`
in the handoff. Allocate new numeric component versions for payload or signed
metadata changes. A general beta/RC/stable mapping remains to be finalized.
The [dependency contract](../../docs/package-dependencies.md) supports exact and
bounded constraints; this SDK uses exact versions until broader compatibility is
tested. Updating shared SDK data alone is rejected while the installed Java
package still requires the older release. Updating the Java package with its
dependency closure produces the matched release set.

## Import once; use the same recipe everywhere

Install this repository's Python **publisher tooling** on the packaging host.
Python is not installed on end-user systems by this recipe or required by the
native manager.

```sh
python -m installer_tooling.sdk_packages import-legacy \
  --release v2027.0.0-alpha-8 --output build/sdk-inputs

python -m installer_tooling.sdk_packages package \
  --release v2027.0.0-alpha-8 --inputs build/sdk-inputs \
  --publisher core --revision 2 --output build/sdk-core \
  --release-tar build/sdk-handoff/release.tar
```

`--target windows-x64`, `macos-x64`, or `macos-arm64` selects another locked
platform (the packaging command defaults to `linux-x64`).
`--archive /path/to/download.iso` verifies a browser-downloaded archive instead
of downloading. `--offline` prohibits downloads and requires that local archive
or an already cached, matching content-addressed object. Bad cache contents fail
rather than silently falling back to the network. Re-run `package` for `gradlerio`
and `distribution` to obtain their independent publisher handoffs.

For producer CI, supply a local tree in the same installed layout and use
**the same `package` command**. The producer needs only the files owned by its
publisher; it does not need the monolithic installer, another publisher's payload,
or publication credentials. Additional build outputs are ignored. Every selected
file must match the reviewed lock. Pass `--source-revision` with the full producer
commit to record its origin in the handoff report separately from the locked component provenance.
Updating the lock for a new producer release is an explicit reviewed step; this
implementation does not yet discover or normalize arbitrary allwpilib build
output directories or resolve new Maven versions automatically.

The common recipe emits `spec.json` and component payload directories. Its
optional `release.tar` preserves modes and links and is consumed directly by the
existing independent [publisher workflow](../../.github/workflows/publisher-release.yml).
No SDK package is published externally by these commands.

The producer-facing [composite action](../../.github/actions/package-sdk/action.yml)
wraps this same command. After the producer's normal build, normalization and
acceptance steps, a workflow can use:

```yaml
- id: sdk
  uses: PeterJohnson/wpilib-installer/.github/actions/package-sdk@<reviewed-full-commit>
  with:
    lock: ci/wpilib-sdk-lock.json
    inputs: build/normalized-sdk
    release: v2027.0.0-alpha-8
    target: linux-x64
    publisher: core
    revision: '2'
    source-revision: ${{ github.sha }}
- uses: actions/upload-artifact@v4
  with:
    name: core-release
    path: ${{ steps.sdk.outputs.release-tar }}
```

A subsequent job calls `publisher-release.yml` with that artifact name, pinned
tooling revision, deployment configuration and existing GitHub Actions signing/
storage secrets. See [CI signing](../../deployment/ci-signing.md). Signing, TUF,
Artifactory staging/promotion, R2, and serialization stay in that workflow.

**Do not point this partial core snapshot at a production core repository.**
Publication replaces a publisher's complete component snapshot. Compose its
remaining catalog in the owning workflow before activation. The development
acceptance harness uses fresh keys and three disposable repositories.

## Acceptance

The [SDK workflow](../../.github/workflows/package-validation.yml) prepares both real
releases, tests the producer tar handoff, builds the C#/Avalonia native application
with disposable trust, and exercises its CLI/private Qt worker on four runners:
Ubuntu 26.04 in a network-disabled container, Windows Server 2025 with test-application outbound
traffic denied by the firewall during each client/build operation, and native macOS 15 Intel/Apple Silicon under
`sandbox-exec`. The macOS sandbox permits loopback binding and communication for Gradle's local
daemon IPC and Unix-domain sockets for Chromium's profile lock while blocking external networking.
macOS CI uses Chrome Headless Shell pinned by version, length and SHA-256 in
`tools/browser-lock.json`; the full Chrome application on the Intel runner hangs
even outside the offline sandbox. This browser is test infrastructure, not an
installer dependency or shipped component. Local checks can select a browser
with `WPILIB_DOCUMENTATION_BROWSER`; a missing configured browser fails instead
of falling back. Native browser paths are recorded in the acceptance report. Test JVMs use IPv4 sockets to
avoid Seatbelt's IPv4-mapped IPv6 matching limitation. The worker checks that
local IPC works and outbound TCP fails. On macOS, the outbound probe must
return a sandbox permission error rather than merely time out. Windows CI uses a default-deny policy after temporarily disabling pre-existing
outbound allow rules. Only the running GitHub agent executables and the OS DNS
service can communicate; test applications and newly spawned child executables
remain denied. This preserves CI heartbeats during long audits. The original
rules and profile defaults are restored after every operation, including errors.
A native preflight verifies child-process denial, exact policy restoration and
offline browser rendering before downloading packages. Outside GitHub CI, the
Windows check retains the whole-host outbound block. No manager or Java build
command runs outside the firewall restriction. Manager/Java build commands have a five-minute bound; C++ builds have a
ten-minute bound; the documentation
link and browser audit has a fifteen-minute bound. A timeout terminates
its process tree, retains file-backed diagnostic output and fails acceptance;
Docker containers are also removed explicitly after a timed-out Docker client.
Manual dispatch accepts `runner=all` (the default) or one native runner. A
`preflight_only=true` dispatch checks prerequisites without assembling SDKs and
cannot satisfy the SDK acceptance gate. A failed macOS browser preflight also
runs an explicitly unconfined diagnostic; that diagnostic never counts as an
offline pass.

The workflow deletes each verified input archive after import and its publisher
assembly cache after bundling to limit runner disk usage. Fixture repositories
are removed before the first offline install, preventing file-URL origins from
masking an incomplete bundle. `--discard-downloads` is only for a disposable CI download cache. Locally, with Docker and Qt IFW available:

```sh
python tools/check_sdk_packages.py prepare --work build/sdk-check
python tools/build_client.py --source build/sdk-check/registry-source.json \
  --ifw .tools/ifw --output build/sdk-client/download --assets build/sdk-client/assets
python tools/check_sdk_packages.py check --work build/sdk-check \
  --app build/sdk-client/download/wpilib-manager
```

The checks cover fresh profile installation, offline robot-project compilation, Java unit tests and host HAL JNI loading, rejection of incompatible partial upgrades, real alpha 7→8 upgrades, obsolete-file cleanup, dependency removal
protection, retained maintenance after deleting the original app/media/repositories,
Java removal/reinstallation from cache, and uninstall preserving user files.
The acceptance runner chooses its native target by default; `prepare --target`
is also useful for cross-packaging. On macOS pass the executable inside the built
`.app` as `--app`; on Windows pass `WPILibManager.exe`. It copies the full macOS
application before removing the original test download.

Each functional build starts with a fresh Gradle cache and uses an installation
path containing spaces. The runner launches Gradle's CLI JAR with the installed
Java executable; it does not exercise the platform's shell wrapper. No Systemcore hardware is
contacted. HAL JNI initialization exercises the installed host-native library
closure; it does not launch a simulation GUI or establish physical deployment
coverage. Both native configurations are resolved, while this test executes
the release JNI configuration. These SDK checks exercise the native CLI/private worker, not a new GUI or
pristine-desktop acceptance matrix. Reports/logs are generated under `build/` and uploaded as
CI artifacts, not checked into the source tree.

Large legacy downloads are a development bootstrap cost. The final alpha 8 bundle
contains only this selected platform/Java closure, not the whole old installer.
The native JNI archives dominate the Java closure size. Keep this import path for reproducible
baseline coverage while future producers hand off normalized outputs directly.

The four-target workflow also composes the [five native WPILib tool packages](../native-tools/README.md)
and [Java/C++ API documentation](../documentation/README.md) into the core
publisher. It tests their independent installation, upgrades and retained-cache
lifecycle, including native tool windows and offline documentation rendering.
The SDK-only command above remains available; add `--tools-lock
packaging/wpilib-tools-lock.json --docs-lock packaging/wpilib-docs-lock.json` to
`prepare` for their independent-installation, upgrade and maintenance checks. On Linux, also build the
`tools/containers/native-tools.Dockerfile` and
`tools/containers/documentation.Dockerfile` images as
`wpilib-native-tools-runtime:26.04` and `wpilib-documentation-acceptance:12`
before running `check`.


## C++ and compiler acceptance

The default native workflow also passes `--cpp-lock packaging/wpilib-cpp-lock.json`.
It assembles the independent `toolchains` publisher alongside the distribution,
GradleRIO and complete core publishers. Profiles include C++ without the Java
SDK API and combined Java/C++ development; C++ still uses the shared JDK/Gradle
build infrastructure. Every resolved C++ Maven artifact must match an owned,
locked file.

On Linux, the workflow first calls the debugger source/runtime gate, receives
its TAR handoff, and verifies it against the exact compiler `14.3.0.2` lock.
Local preparation additionally needs `--debugger-inputs build/gdb-release/payload`
from the [source recipe](../toolchains/linux-gdb/README.md). Build
`tools/containers/cpp-build.Dockerfile` as `wpilib-cpp-build:26.04` and
`tools/containers/gdb-runtime.Dockerfile` as `wpilib-gdb-runtime:26.04` before
running `check`.

C++ acceptance builds desktop and Systemcore debug/release executables in fresh
projects and Gradle caches. Both desktop variants execute real native HAL and
command-scheduler tests; Linux runtime execution uses a base container without
the development compiler. Compiler startup/relocation is checked natively, and
Linux also exercises remote CLI and GDB/MI debugging against an emulated
AArch64 target. A separate Linux compiler-only installation upgrades the original
`14.3.0.1` payload to `14.3.0.2` while moving from an older authenticated registry
to the full SDK registry. Windows/macOS retain the same compiler across the two
library releases and do not claim a compiler upgrade.

The flow repeats native builds after library upgrades and after removing/reinstalling
C++ and its compiler from the retained cache, with original installer, media and
publisher origins unavailable. It checks dependency-removal rejection and final
uninstall while preserving user files. Successful C++ phases retain logs, resolved
coordinates, binary hashes and architecture results, then remove disposable build
outputs/caches to keep the native matrix within runner disk capacity. Reports are
acceptance evidence, not production activation or physical-controller coverage.
