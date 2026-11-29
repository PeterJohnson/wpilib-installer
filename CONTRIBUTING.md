# Development guide

## Prerequisites

Python 3.11+ is for build, publishing, and test tooling. .NET SDK 11.0.100 is pinned in `client/global.json`; NativeAOT targets .NET 11.0.0 and Avalonia 12.1.1. Qt Installer Framework 4.11.0 is pinned in `tools/ifw-lock.json`; the bootstrap verifies its archive hash. Download extraction requires `7z` or `7zz`.

On Ubuntu build hosts, `.github/scripts/install-linux-dependencies.sh` installs Qt tool dependencies and the extractor. Linux client compilation runs in Docker on an Ubuntu 22.04 baseline and includes its .NET SDK and native compiler. Native GUI tests additionally need a display or Xvfb. Clean Desktop acceptance uses host-only QEMU/KVM and xorriso; no packages are installed in the Desktop guest. These are development requirements, not end-user prerequisites.

Windows native builds require MSVC build tools and the pinned .NET SDK. macOS builds use the pinned .NET SDK, Xcode command-line tools and `sevenzip`; deployment target is macOS 14, with macOS 15 CI on Intel and ARM. Linux/Windows ARM client releases are not enabled.

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install -e '.[ci]'
python tools/bootstrap_ifw.py
```

On Windows use `python` and activate `.venv\Scripts\Activate.ps1`. Never commit generated private keys. Use a new build directory for each fixture preparation run.

## Client build and local checks

```sh
python tools/prepare_client_fixture.py --ifw .tools/ifw --work build/client-fixture
python tools/build_client.py --source build/client-fixture/demo/registry-source.json --ifw .tools/ifw --assets build/client/assets --output build/client/download
```

The selected client lives in `client/`. `tools/build_client.py` publishes both the private native application and the public native launcher, then embeds the application, libraries, public bootstrap and Qt assets into that launcher. On Linux both publishes run in Ubuntu 22.04 Docker; on Windows/macOS they run on the native host. Build warnings are errors, including NativeAOT/trimming diagnostics.

The executable is `build/client/download/wpilib-manager` on Linux, `WPILibManager.exe` on Windows, or `WPILib Manager.app/Contents/MacOS/wpilib-manager` on macOS. Build output includes a ZIP preserving Unix modes and a dependency audit. The bootstrap supplied to the build fixes public trust, target, season, and channel. Fixture bootstraps authorize disposable test repositories only.

For the offline client lifecycle on Linux:

```sh
xvfb-run -a python tools/check_client_offline.py --app build/client/download/wpilib-manager --baseline build/client-fixture/baseline/*.zip --candidate build/client-fixture/candidate/*.zip --work build/client-fixture/native --report build/client-fixture/report.json
```

For authenticated online tests, prepare with `tools/prepare_client_online.py`, build against its `online-source.json`, and invoke `tools/check_client_online.py`. That fixture deliberately uses a loopback HTTP exception and an expired/rotated root history; never use its bootstrap for deployment.

For a repeatable preview comparison, use the same signed bundle, selection and matching trust bootstrap with both applications:

```sh
python tools/benchmark_client.py --app before=/path/to/old/wpilib-manager --app after=/path/to/new/wpilib-manager --bundle /path/to/bundle.zip --package org.wpilib.cpp --report build/preview-benchmark.json
```

The benchmark performs one warmup, alternates application order, rejects different plan fingerprints, and reports three measured runs with native phase timings. It creates no installation. Its local warm-cache timings include the public launcher but do not predict cold USB or network performance. Add repeated `--asset PATH` arguments to measure sidecar prerequisite checks too.

## C# formatting

Use the pinned [CSharpier](https://csharpier.com/docs/Installation) local tool for C# and project-file formatting:

```sh
cd client
dotnet tool restore
dotnet csharpier format .
dotnet csharpier check .
```

The formatter uses four spaces and a 100-column wrapping target. Keep braces around conditional and loop bodies; `.editorconfig` also enables the corresponding IDE diagnostic. Comments should explain trust boundaries, ordering constraints and platform behavior rather than repeat the statements. The client workflow checks formatting before native builds.

## Publishing and tooling tests

```sh
python -m unittest discover -v
IFW_PATH=.tools/ifw python -m unittest discover -v
python -m installer_tooling --help
wpilib-installer-tools --help
```

PowerShell uses `$env:IFW_PATH='.tools/ifw'`. Tests requiring Qt skip when IFW is absent; a passing run with skips is not native acceptance. Publication CI installs the tooling as a wheel before testing, so package resources and the renamed namespace are exercised.

`installer_tooling.qt_engine` builds the private worker and reads Qt inventory. `installer_tooling.reference_client` is the Python acceptance adapter used by publication gates and regression tests. It is not the installed client. The on-disk installation/cache schemas, package IDs, repository formats, and archival policies are shared contracts; reorganizing code is not permission to change them.

## CI ownership

| Workflow | Role |
| --- | --- |
| `client.yml` | Four NativeAOT client builds, offline lifecycle/uninstall and authenticated update/cache checks, minimal Linux headless checks, and dependent clean Desktop fixture checks. |
| `tooling.yml` | Four-platform publishing/tooling regressions and native offline publication gates. Emits evidence, not an end-user Qt-only installer. |
| `desktop-real.yml` | Pinned real dashboard bundles plus fresh Ubuntu 24.04/26.04 Desktop offline installation, upgrades, and cache maintenance. |
| `desktop-acceptance.yml` | Reusable/manual Desktop VM harness; can retest an existing `ubuntu-desktop-test-input` artifact. |
| `dashboard-releases.yml` | Native exact-package publication checks for real dashboard recipes on all four targets. |
| `client-offline.yml`, `client-online.yml` | Explicit extended native suites retained for fixture and real-package regression work. |
| Publisher/registry renewal and offline-bundle workflows | Deployment automation, requiring reviewed configuration and appropriate signing/storage secrets. |

Example dispatches:

```sh
gh workflow run client.yml -f platform=all
gh workflow run desktop-real.yml
gh workflow run desktop-acceptance.yml -f application_run=RUN_ID -f release=all -f require_real=true
```

The client, editor, SDK and tooling workflows cache hash-pinned public IFW archives and Python dependencies. Linux native client jobs also cache and share NuGet packages between the host and compiler container through `NUGET_PACKAGES`. Windows/macOS use native NuGet restore: hosted-runner measurements showed that restoring their large expanded package caches cost more than downloading packages. IFW cache hits are rehashed against `tools/ifw-lock.json` before extraction. BuildKit caches Linux compiler/runtime layers; `WPILIB_CLIENT_IMAGES_READY=1` is set only after the workflow builds and loads both exact Dockerfiles. Local builds keep building their images normally. Package payloads, editor sidecars, temporary signing keys, installations and acceptance caches are excluded from these caches.

Changes to workflow names require updating any externally configured branch-protection checks. CI names alone do not configure branch protection or authorize a release. Follow every dispatched required run to completion. CI uploads reports, hashes and logs as build artifacts for release acceptance.

## Installation compatibility

Package IDs, `.wpilib-manager.json`, verified cache locations, Qt inventory and trust formats are compatibility contracts. Changing source layout does not change them. Development installs default to `~/wpilib-packages`; the installed manager discovers its existing root, and `--root` selects an installation explicitly. No existing installation is moved automatically. Final season-based paths and OS integration remain release work.
