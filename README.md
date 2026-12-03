# WPILib Installer

The active implementation is a **single NativeAOT C#/Avalonia application with a private Qt installation engine**. It provides a GUI and JSON CLI, authenticated online package updates, offline installation, and maintenance from retained verified caches. Publishers release independently; an automated assembler produces the latest compatible package set for one platform and a browser download page.

**This is the production implementation under development, not a production-ready distribution.** The first-release catalog, guided installation, recovery and platform integration are implemented and have automated acceptance coverage. Production trust/signing/publication, manual acceptance and source/relinking review remain release gates. See the [production-readiness plan](docs/production-readiness.md).

End users do not install Python, Qt, .NET, or FUSE. Linux uses host graphics and keeps the Qt worker's dependencies private. NativeAOT, Avalonia native libraries and the private worker are bundled; no .NET runtime is installed. See the [runtime policy and acceptance scope](docs/self-contained-runtime.md).

## Repository layout

| Directory | Responsibility |
| --- | --- |
| `client/` | Installed C#/Avalonia application: GUI, CLI, TUF verification, caches, package planning, and private Qt worker orchestration. |
| `tooling/installer_tooling/` | Python publishing, registry renewal, offline assembly, package recipes, and publication acceptance tooling. Never shipped as the installed manager. |
| `tools/` | Build, bootstrap, fixture preparation, and acceptance entry points. |
| `packaging/` | Pinned real upstream SDK, tools, documentation, editor and dashboard recipes and upgrade pairs. The first-release catalog includes all 24 components, including Python API docs; RobotPy workloads are deferred. |
| `deployment/` | Signing roles, registry configuration, Artifactory staging/promotion, R2/S3, and offline download hosting. |
| `tests/` | Publishing/tooling regression tests. Native client acceptance lives under `tools/`. |
| `docs/` | Current architecture, client/runtime contracts, package catalog and release-readiness plan. |

## Develop and build

Build from the repository root on the target platform; the build script does not cross-compile. All hosts need Python 3.11+, Git and `7z` or `7zz` on `PATH`.

| Build host | Additional prerequisites |
| --- | --- |
| Linux x64 | A working Docker engine and host Qt tool libraries. Compilation uses an Ubuntu 22.04 container with its own .NET SDK/compiler. |
| Windows x64 | .NET SDK 11.0.100 and MSVC build tools. |
| macOS Intel/ARM | .NET SDK 11.0.100, Xcode command-line tools and `sevenzip`. |

See [prerequisite setup](CONTRIBUTING.md#prerequisites) for details. For the **complete first-release installer using real alpha-8 packages**, follow [Build the full first-release catalog](CONTRIBUTING.md#build-the-full-first-release-catalog). For quick development with small **synthetic test packages**, use this Linux example:

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install -e '.[ci]'
python tools/bootstrap_ifw.py
python tools/prepare_client_fixture.py --ifw .tools/ifw --work build/client-fixture
python tools/build_client.py --source build/client-fixture/demo/registry-source.json --ifw .tools/ifw --assets build/client/assets --output build/client/download
build/client/download/wpilib-manager --bundle build/client-fixture/baseline/*.zip --root build/demo-installation
```

Run IFW bootstrap once; it refuses to overwrite an existing `.tools/ifw`. Use a fresh fixture work directory, and keep the generated application and bundle together because their trust keys must match. The Linux executable is shown above; Windows produces `build/client/download/WPILibManager.exe`, and macOS produces `build/client/download/WPILib Manager.app`. The downloadable application ZIP is `build/client/manager-application.zip`.

Both development build paths use throwaway trust keys. The resulting application and CI test artifacts are **test distributions**, not production installers. No signing secrets are embedded in the application. For UI-only iteration, use the [managed UI development workflow](CONTRIBUTING.md#fast-local-ui-development) instead of rebuilding the native installer.

The manually dispatched [full-release CI workflow](.github/workflows/first-release.yml) builds and tests all four platforms. Successful platform jobs retain matching `full-catalog-RUNNER-manager` and `full-catalog-RUNNER-bundle` artifacts for 14 days. Download both from the same run and platform. When connected to the internet, the manager can download the matching VS Code archive directly from Microsoft while using your bundle. For installation without internet access, use the bundle artifact's `EDITOR-DOWNLOAD.md` URL and checksum to download that archive in advance. VS Code is not rehosted in GitHub artifacts; see [CI ownership](CONTRIBUTING.md#ci-ownership).

Real Elastic and AdvantageScope packaging uses [reviewed, hash-pinned releases](packaging/README.md). The [clean Desktop real-package gate](.github/workflows/desktop-real.yml) installs and upgrades both applications on fresh Ubuntu Desktop systems, then exercises cached maintenance after deleting the original installer and media. It also verifies AppArmor setup, a visible AdvantageScope window and sandboxed child processes; interactive administrator authorization remains a manual acceptance check.

## Publishing and trust

Use the `wpilib-installer-tools` development CLI or `python -m installer_tooling`; the installed application's CLI is `wpilib-manager`. The Python acceptance client supports publication gates and regression tests.

- [Client operations and acceptance](docs/client.md)
- [Architecture and repository contracts](docs/architecture.md)
- [TUF repositories, signing, renewal, and archival trust](deployment/tuf.md)
- [Publisher CI and signing secrets](deployment/ci-signing.md)
- [Artifactory staging and promotion](deployment/artifactory.md)
- [Offline bundle and browser-page publication](deployment/offline-bundles.md)
- [Deployment registry configuration](deployment/registries/README.md)

Online trust and indefinite offline archival trust remain separate. A bundle preserves its authenticated registry revision; adding publishers does not require rebuilding the installed client. Failed assembly or publication preserves the last successful offline download.

Production registry roots, archival keys, endpoints, and release approval are deployment inputs. The repository does not enable a production client release merely because a test build succeeds. See the [release gates](docs/production-readiness.md#release-gates).

Project code uses [BSD-3-Clause](LICENSE.md). Qt and packaged upstream dependencies retain their licenses and redistribution obligations.
