# First real WPILib SDK slice

The implemented slice is **Java development for Systemcore on Linux x64**, using
WPILib **2027.0.0-alpha-7 → 2027.0.0-alpha-8**. These are development feeds,
not a complete production catalog. The checked-in lock deliberately rejects
unvalidated targets. Windows and macOS asset normalization, native acceptance,
C++ development, editor integration, additional vendor dependencies, and physical
Systemcore deployment remain work to do.

## Sources and package boundaries

[`../wpilib-sdk-lock.json`](../wpilib-sdk-lock.json) pins the official
[alpha 7](https://github.com/wpilibsuite/allwpilib/releases/tag/v2027.0.0-alpha-7) and
[alpha 8](https://github.com/wpilibsuite/allwpilib/releases/tag/v2027.0.0-alpha-8)
Linux installer downloads by URL, length, and published SHA-256. The lock records
allwpilib and GradleRIO source commits and license URLs. The importer verifies the
entire archive before reading its exact nested artifacts member. It never runs
either legacy installer executable.

The installed-layout inventory records every selected file's length, SHA-256 and
executable bit, plus contained symlinks. Unselected legacy payload is ignored;
the Systemcore C++ sysroot has case-sensitive filename pairs that must not be
flattened into a portable Java package. Selected duplicate names, missing files,
escaping links and modified inputs fail closed and leave no publishable output.

| Component | Publisher | Owned content | Dependencies |
| --- | --- | --- | --- |
| `org.wpilib.jdk` | distribution | Full Temurin 25.0.4.1+1 runtime/compiler, legal notices and links in `jdk/` | None |
| `org.wpilib.gradle` | distribution | Gradle 9.4.1 ZIP and expanded distribution in `gradle/distributions/` | JDK |
| `org.wpilib.build` | gradlerio | GradleRIO, plugin marker, plugin dependency closure, required parent POMs and license | Gradle, JDK |
| `org.wpilib.sdk.common` | core | Shared Maven native archives, JNI libraries and simulation dependencies for Linux and Systemcore; upstream notices | None |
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
its dependency APIs. The lock records its resolved buildscript, compile, runtime,
annotation processor, JUnit, Systemcore JNI, desktop JNI and simulation inputs.
It includes the selected artifact POMs, available Gradle module metadata, required
parent/BOM metadata, and Java sources. Versioned Maven paths need no generated
`maven-metadata.xml`, installation-time resolver, or modification of user caches.
The complete dependency closure is checked with an empty Gradle cache and no
network, using the installed JDK and Gradle.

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

`--archive /path/to/download.tar.gz` verifies a browser-downloaded archive instead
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

The [SDK workflow](../../.github/workflows/sdk-packages.yml) prepares both real
releases, tests the producer tar handoff, builds the C#/Avalonia native application
with disposable trust, and exercises its CLI/private Qt worker in a network-disabled
Ubuntu 26.04 container. Locally, with Docker and Qt IFW available:

```sh
python tools/check_sdk_packages.py prepare --work build/sdk-check
python tools/build_client.py --source build/sdk-check/registry-source.json \
  --ifw .tools/ifw --output build/sdk-client/download --assets build/sdk-client/assets
python tools/check_sdk_packages.py check --work build/sdk-check \
  --app build/sdk-client/download/wpilib-manager
```

The checks cover fresh profile installation, offline robot-project compilation
and unit tests, rejection of incompatible partial upgrades, real alpha 7→8 upgrades, obsolete-file cleanup, dependency removal
protection, retained maintenance after deleting the original app/media/repositories,
Java removal/reinstallation from cache, and uninstall preserving user files.
Each functional build starts with a fresh Gradle cache. No Systemcore hardware is
contacted, and resolving native simulation artifacts is not a simulation GUI or
physical deployment test. This slice does not claim new Windows/macOS SDK or
native GUI acceptance. Reports/logs are generated under `build/` and uploaded as
CI artifacts, not checked into the source tree.

Large legacy downloads are a development bootstrap cost. The final alpha 8 bundle
contains only this selected platform/Java closure, not the whole old installer.
The native JNI archives dominate its size. Keep this import path for reproducible
baseline coverage while future producers hand off normalized outputs directly.
