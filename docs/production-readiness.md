# Production-readiness plan

The selected implementation is the NativeAOT C#/Avalonia client in `client/` with a private Qt installation engine. Python is publishing/build/acceptance tooling. This repository has moved beyond choosing an implementation, but **there is no production release readiness claim**. Test artifacts embed disposable public trust and must not be distributed as the production installer.

## First release milestone

Scope and catalog design were approved on **2026-11-30**. The first release must
cover the components of the current **WPILibInstaller-Avalonia** installer: complete
Java/C++ workloads and tools, preserving its fixed installation-root rules. This
is the first production milestone, not a reduced preview. The catalog's component
boundaries, publisher ownership and profile defaults are accepted, subject to the
workload-selection behavior below; exact artifact locks and native acceptance
remain required.

The source inventory/root-convention reference is the tracked local
WPILibInstaller-Avalonia checkout at `a752f62048802c9e466e11d9d1fbe41f7c5b74d3`.
Its `2027_beta1` configuration is unreleased and is not the test artifact baseline.
**Use the released `v2027.0.0-alpha-8` artifacts as the basis for first-release
testing**, reusing the existing hash-pinned SDK/C++/editor inputs and extending
their locked inventory for remaining components. Keep alpha-7 as the older fixture
for the existing alpha-7 → alpha-8 upgrade tests through the new manager. This is
package upgrade coverage, not migration of an installation owned by the old
installer. Preserve the approved current component scope and fixed-root rules;
audit any differences from alpha-8 explicitly rather than silently importing
unreleased beta-1 payloads.

| Included component family | First-release coverage |
| --- | --- |
| Java/C++ development | Shared SDK, Java and C++ SDKs, JDK, Gradle, GradleRIO, Systemcore compiler/debugger/sysroot, complete offline build/deployment dependencies, simulation assets and bundled vendor descriptors, including Romi/XRP support. |
| Editor | Managed VS Code and WPILib, C++ and Java extension sets, with working SDK discovery, project creation and offline builds. Preserve direct acquisition/import of the separately downloaded editor archive. |
| Tools | Glass, OutlineViewer, SysId, Data Log Tool, WPIcal, Elastic and AdvantageScope, including their private runtime dependencies. |
| Documentation | WPILib user guide and Java, C++ **and Python API documentation**. Existing Python documentation is explicitly retained without a Python runtime dependency. |
| Integration | Environment/launch wrappers, tool discovery, icons/shortcuts and editor setup supporting those workloads at the existing fixed roots. Shared generated state needs explicit ownership and safe removal. |

RobotPy's standalone runtime, host SDK/wheels, controller deployment assets and
Python editor workload are deferred. Their catalog entries remain future design
work, not first-release blockers. The first-release subset has **24 components and
7 catalog profiles across 9 publishers**; the `robotpy` publisher supplies only the
Python API documentation in this milestone. Systemcore remains the only robot
controller target. Host acceptance remains Windows x64, Linux x64 and macOS
Intel/ARM64; this component-scope decision does not enable Windows/Linux ARM.

### Fixed installation roots

Use the current installer's `InstallerResources.GetDefaultInstallDirectory`
contract, with `<year-folder>` taken from the selected release's `wpilibYearFolder`:

| Host | Installation root |
| --- | --- |
| Windows | `%PUBLIC%\wpilib\<year-folder>`; use `C:\Users\Public` when `PUBLIC` is blank or unset. |
| Linux | `$XDG_DATA_HOME/wpilib/<year-folder>` when configured; otherwise `$HOME/.local/share/wpilib/<year-folder>`. |
| macOS | `$HOME/wpilib/<year-folder>`. |

Use the selected release's actual folder configuration for tests, not the
unreleased current checkout's `2027_beta1` value or a name inferred from its tag.
The `v2027.0.0-alpha-8:scripts/versions.gradle` configuration explicitly sets
`wpilibYearFolder = '2027_alpha7'`, despite its displayed `2027_alpha8` year.
The client now accepts this exact value through the bootstrap's
`wpilib_year_folder` field and derives the platform default above. Focused
contracts cover the root rules and the same-root removal guard. Fourteen local
Linux native checks pass with networking disabled, covering default/XDG roots,
legacy removal, conflicting paths, retained maintenance and interruption after
compatibility-link publication. The journal publishes `$HOME/wpilib/<year-folder>`
only after successful package installation, without replacing existing files or
links. An existing link to that exact root is reused. The link remains after
package uninstall because the manager and its verified maintenance cache remain.
The same journal contract publishes `$HOME/.wpilib/<year-folder>` on macOS as an
alias to the approved `$HOME/wpilib/<year-folder>` root. Alpha-8 GradleRIO still
uses that historical path; there is only one installed SDK. Foreign aliases are
rejected before mutation, and interrupted publication is recoverable. Portable
contracts and the extended native macOS alias gates on Intel and Apple Silicon
pass; the final release matrix remains pending. Developer `--root` overrides and disposable fixture roots remain
test facilities.

### Existing same-root installations

**The first release may require removal of an existing legacy installation at the
same root before proceeding. In-place legacy migration is outside this milestone.**
Detect the conflicting installation and explain the required removal before any
package mutation. Do not adopt its inventory, automatically remove it, or overwrite
its files. Recheck the destination after removal and preserve unrelated user data
and installations in other seasonal roots. Root/link aliases must not evade the
conflict check. Normal upgrades and retained maintenance of installations created
by the new manager remain supported; those are not legacy migration.

Acceptance must cover a blocked same-root legacy installation with unchanged files,
clear removal guidance, a fresh install after removal, other roots left untouched,
and successful maintenance of an existing new-manager installation.
Fresh installation preserves unrelated personal files left after removal or
rollback. Existing installer state, legacy workload directories and any selected
payload-path collision are rejected before Qt starts; the client does not adopt
legacy installations. Local Linux NativeAOT acceptance now covers the
guard, alias rejection, unchanged legacy files, fresh installation after manual
removal, and normal upgrade/retained-maintenance behavior. That 55-check run used
local development mode without network isolation and is not four-platform release
acceptance.

### Guided workload selection

The first release requires a guided wizard. Its initial selection step shows
**Java**, **C++** and **Tools** as independent, multi-select workloads, with **all
three selected by default**. Package details are hidden behind **Advanced
selection**. Combining workloads forms one dependency-resolved selection; shared
packages appear once. Java/C++ select their SDK, editor support and documentation;
Tools selects the seven applications independently. Language selections do not
silently reselect tools when Tools is unchecked. These refinements are reflected
in the approved catalog profile defaults.
Advanced customization must remain visible as a customized selection when returning
to the workload step, without silently resetting choices. The remaining flow
covers source/media prerequisites, the fixed destination, change/license review,
installation progress and completion. See the [wizard acceptance
requirements](client-ux-acceptance.md#first-release-guided-wizard).
Release-configured bootstraps now enable this initial workflow; the development
bootstrap and retained maintenance keep their package-oriented controls. Managed
UI checks exercise all eight selection combinations and preserved customization,
with populated, minimum-size and expanded-text screenshots. Completion and
maintenance now expose an installed-editor launch action and an installed-tools
menu. All seven tools use the retained manager’s verified launch commands, including
the tool picker in the WPILib editor extension. The adapter keeps
writable user settings, extension registration and Gradle wrapper cache in a
separate user profile, preserves existing JSONC settings and user extensions,
and verifies the package-owned launch inputs. Final platform/accessibility
acceptance remains open. Per-user Linux/Windows application entries and a macOS
manager alias are implemented with ownership receipts and independent retry;
focused ownership/interruption and real Linux desktop-launch contracts pass.
Running-application preflight lists affected processes in the change review.
The user can approve closing those exact processes; approval is never preselected
or retained by Retry. Windows requests normal window closure, and Unix sends
SIGTERM. Applications that remain open block mutation; there is no force kill.
Unchanged dependencies do not block unrelated operations. Local native shortcut
and shutdown-consent acceptance passes, including refusal without consent followed
by approved closure and removal of a real tool. Final platform checks remain pending.

On Linux, completion and installed maintenance now offer **Enable application
sandbox…** for installed VS Code and AdvantageScope. The review shows the exact
application paths and AppArmor policy before **Authorize setup…** invokes polkit.
The privileged helper rechecks the approved plan, compiles and loads only the
root-owned WPILib policy, and verifies the resulting kernel profiles. It preserves
global user-namespace restrictions and does not store credentials. Local managed
and NativeAOT checks cover normal/minimum review layouts, cancellation, unsafe or
changed policy refusal, load failure and retry. The clean Desktop activation and
renderer checks are still under investigation; interactive polkit authentication
is a separate manual acceptance item.

### Combined catalog acceptance

`packaging/first-release.json` records all 24 exact component versions on the
four supported targets, their nine publishers and seven profiles. The composition
gate rejects missing components, changed versions, conflicting file ownership,
unresolved dependencies and cycles before publication. All first-release recipe
families now have concrete inputs, including the five pinned language extensions.
The expanded WPILib extension carries an explicit adapter version for the approved
macOS root and installed-tool discovery. The adapter invokes only the retained
manager’s fixed launch commands without a shell; original VSIX archives remain
unchanged.

`tools/prepare_first_release.py` composes and signs a complete development catalog
with disposable trust. Its original Microsoft editor archive stays a separate
verified sidecar. `first-release.yml` runs the combined NativeAOT installation,
fixed-root discovery, native editor launch, extension activation, generated offline
Java/C++ wrapper builds, both language servers’ definition lookup, seven native
tool launches and retained maintenance on
four hosts. This explicit milestone gate supplements the individual recipe suites;
adding the workflow is not evidence that its matrix passed. All 22 local Linux combined checks pass with external networking disabled,
including all 24 installed components, seven native tool windows, managed
extension activation and tool discovery, Java/C++ wrapper builds, Java classpath
lookup and both languages’ WPILib definition lookup, retained extension
reinstallation and full uninstall preserving user profiles/projects. This run uses
the exact rebuilt acceptance image with its declared desktop dependencies. The
22-check local run binds application revision `5fc1ff1`. Both macOS architectures passed all 22 combined checks at `a3880f7`, including
consented shutdown of a running tool. Repeated Windows full-catalog runs lost
host communication before returning acceptance evidence; preserving DHCP traffic
passed a short preflight but did not resolve the long-run loss. A separate
network-enabled Windows diagnostic cannot qualify as offline release acceptance. The
diagnostic did expose a separate concrete launch failure: the manager returned a
tool PID, but its public launcher waited indefinitely for pipe handles inherited
by the detached tool. Windows process starts now explicitly restrict inherited
handles to standard handles; the NativeAOT launcher regression passes on Windows
and Linux, including a child that stays running after the launcher returns. The
offline Windows combined catalog is being rerun against that fix. The final
platform matrix remains pending. Production trust, protected endpoint
acceptance and manual hardware acceptance remain separate.

The combined gate now also opens the real editor after removing and reinstalling
the language extension packages. Its extension host must observe each changed
extension set while preserving and activating an unrelated user extension and
reading unchanged user JSONC settings. This verifies profile refresh through the
retained manager after original media is removed; it does not substitute for an
upgrade between different editor versions. All 26 expanded checks pass locally
with network isolation using both the existing `5fc1ff1` application and the
rebuilt `17ad4b0` application, in Linux CI at `c039475`, and on macOS ARM at
`f30fd55` ([26-check run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46789804307)).
Windows passes its corresponding 25 checks at `7e9d332`
([run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46793180140));
the extra Linux/macOS check covers their compatibility alias. Intel macOS remains
pending. The long Windows SDK/catalog gates now use a disposable
non-administrator account with an account-scoped outbound block. Native probes
verify parent/child network denial, GUI access, local IPC, user-profile separation
and complete job-tree cleanup after success and timeout while the runner remains
connected. This replaces machine-wide isolation for those long suites; the
original runner-loss cause is not yet established. The full Windows catalog now
passes, while the separate offline SDK lifecycle gate remains pending.

At the `7e9d332` checkpoint, the four-platform editor, launcher, recovery and
publishing/tooling matrices pass, as do the UI checks and both Ubuntu Desktop
versions. The complete native client matrix also passes on all four platforms
([run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46793103545));
that older SDK matrix was superseded and is not a completed pass. The earlier Windows SDK diagnostic completed
all 44 checks with networking enabled; its report remains explicitly diagnostic
and does not establish offline acceptance. These results validate their recorded
source revisions and artifact hashes, not a production-signed release.

The editor lifecycle gate now installs Microsoft's actual 1.133.0 release and
upgrades it to alpha-8's 1.134.0. Both CLI identities and native windows are checked,
along with removal of obsolete owned files, unchanged user JSONC settings,
original-media removal, cache-only reinstall and final uninstall. All 20 local
Linux native checks pass with networking disabled using the `1e7a1d8` application
and the corrected upgrade harness. The four-platform upgrade matrix now passes
all 20 lifecycle checks per target at `458d4f0`
([run 46801193135](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46801193135)). The earlier Microsoft release is an acceptance-only fixture, not a change
to the approved alpha-8 catalog.

At `458d4f0`, the client matrix and both Ubuntu Desktop versions pass
([run 46801193347](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46801193347)),
and the Windows full catalog passes 25 checks
([run 46801198960](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46801198960)).
The SDK matrix passes Linux and both macOS architectures. Windows
found a standard-user backup ACL issue. The corrected owner/group handling passes
native standard-user recovery contracts; its real offline SDK retry is pending.

Verified rollback is now part of the first milestone. It preserves interrupted
versions and restores actual pre-operation bytes, metadata and owned registration,
including user-modified package files. Recovery binds consent to the inspected
state and asks before shutting down affected applications. Four-platform native
core contracts and local packaged Linux Qt interruption tests pass; see the
[recovery evidence and limits](operation-recovery.md). Final packaged platform
acceptance remains pending. Production secrets and manual hardware acceptance
are still outside the work authorized for this implementation phase.

### Production HTTPS endpoints

The production public bases are approved:

| Role | Endpoint | Backend |
| --- | --- | --- |
| Primary | [https://packages.wpilib.org/installer/](https://packages.wpilib.org/installer/) | Cloudflare R2 |
| Backup | [https://frcmaven.wpi.edu/installer/](https://frcmaven.wpi.edu/installer/) | Artifactory |

Provision matching registry, publisher and download paths beneath these bases.
**Publish identical signed artifacts to both endpoints, and automatically fall
back from R2 to Artifactory when the primary is unavailable.** Build/sign once and
replicate the same release generation, preserving logical feed identity and trust
history across hosts. Verification failures must not become availability fallback.
Endpoint roles, identical publication and automatic client fallback are settled
requirements. Storage/API mappings, trust/signing ownership, protected publication
configuration and final acceptance remain release work. Client transport fallback
is implemented and has passed 24 Linux NativeAOT HTTPS fixture checks, including
payload resume and shared rollback history; the native CI matrix now includes
these checks. Publication workflows now support an opt-in frozen generation sent
to both stores, verified public bytes before head changes, retained retry artifacts
and recovery from partial publication without signing again. Local TUF/storage
contracts pass. Production configuration, final-code cross-platform and real
endpoint acceptance remain open. See the [deployment contract](../deployment/ci-signing.md#identical-publication-and-automatic-fallback).

### Platform signing and existing release infrastructure

**Windows Authenticode signing is deferred beyond this first milestone** because
no Windows signing setup has been established. It is not a first-release closure
gate. Windows still requires authenticated metadata, package/client hashes and
normal download/launch acceptance; existing upstream signatures remain intact.

**macOS signing/notarization remains required**, using the same GitHub Actions
`APPLE_*` secrets and Developer ID/notarytool credential flow as
WPILibInstaller-Avalonia. Identity/certificate and notarization inputs will be
provided through those secrets. The existing installer's release job already
uploads the same build outputs to Artifactory and Cloudflare R2; adapt that
established publication and credential setup for this repository's signed metadata,
replication and automatic fallback requirements. The [deployment guide](../deployment/ci-signing.md#platform-signing-policy)
records the exact secret names and [existing upload workflow](../deployment/ci-signing.md#existing-release-infrastructure-reference).
The protected macOS manager workflow and inside-out signing/stapling build path
are implemented, including recovery-safe retention of bundle seals and tickets.
Ordinary macOS CI exercises that layout with ad-hoc signing. Final native CI and
real Developer ID/notarization/quarantine acceptance remain open; local contract
tests do not establish those outcomes.

Authenticated manager publication now uses a separate TUF authority and the same
frozen-generation replication contract. A local test at `5fc1ff1` published the
exact manager that passed all 22 combined Linux native checks, verified identical
bytes in two disposable stores, and renewed metadata without changing that
release. This establishes the build/acceptance/publication binding with fixture
keys, not production endpoint or client self-update acceptance. See the
[manager delivery contract](../deployment/manager-delivery.md).
The client-side update review, authenticated staging, restart handoff and journaled
replacement are now implemented. Managed interruption/recovery and process-wait
checks pass, along with 14 network-isolated Linux NativeAOT replacement/restart
checks at `64742d6`, `df4aa53` and `5f09915`. The latter builds embed 24 original NuGet notice
files for 20 resolved inputs. Source-pinned license supplements now cover eight
of those inputs. The inventory still explicitly excludes complete native
transitive attribution, SDK packs and source/relinking obligations. The native CI
matrix includes manager replacement checks on all four targets. An initial Linux
CI run exposed a detached-GUI report timing race in the harness, now corrected
and passed locally. Windows passed all 14 checks at `114ed03`, and macOS ARM passed
all 14 at `b70a8b0`. The corrected harness and native manager replacement suite now
pass on all four targets at `7e9d332`. Production-signed replacement and live
deployment acceptance remain separate.

## Established capabilities

Recent automated evidence supplements the historical checkpoints above:

| Area | Completed evidence | Remaining boundary |
| --- | --- | --- |
| Full 24-component catalog | Linux and both macOS architectures at `885a69f` ([run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46811891866)); Windows at `380930b` ([run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46816222455)). Every passing report records verified offline operation and application/bundle hashes. | These are disposable-trust artifacts; subsequent changes still need relevant final-code validation. |
| Packaged Qt interruption recovery | Linux/macOS at `380930b` and Windows at `b0967c1`; see [recovery evidence](operation-recovery.md). The corrected Windows native lifecycle run also passes. | Reboot, storage faults and power loss are not established by process termination. |
| Editor version upgrade and retained maintenance | Windows, Linux and macOS ARM at `380930b`; Intel macOS retry at `080566d` ([run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46822309137)). New profiles use VS Code's current `extensions.autoUpdate: "off"` value, avoiding its asynchronous migration of the old boolean setting. Existing JSONC is preserved. | Exact production-signed artifacts and manual desktop acceptance remain separate. |
| Source input collection | Exact sources and packaging patches for 31 shipped Ubuntu source packages; a real Linux source-input archive binds 116 files to build `f7cfe2d`. Source-assembly contracts pass all four hosts at `1c8a2f1` ([run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46825188672)). | The [source archive](self-contained-runtime.md) explicitly remains incomplete for native transitive attribution, supplier modifications, source/relinking coverage and authenticated publication. |

The full-catalog reports contain 27 Linux, 26 macOS and 25 Windows checks. The
counts differ because of platform-specific alias and process checks. The failed
Windows job in the earlier combined run is not counted as a pass; the later
Windows report supplies that platform's evidence. The expanded SDK matrix and
new AppArmor clean-Desktop acceptance remain pending.

- One GUI/CLI application, with retained private worker and verified caches for maintenance after original downloads are removed.
- Fresh online/offline installation, package-level updates, dynamic authenticated publisher registries, and independent publisher repositories.
- Exact and bounded dependency constraints shared by publisher selection and native planning, including rejection of incompatible partial upgrades.
- Native TUF verification with authenticated cache fallback, rollback checks, and root catch-up beyond 1,024 rotations. Offline archival authority is independent and permits matching bundles indefinitely.
- Latest-compatible per-platform offline bundles and browser pages, with last-success preservation on assembly/publication failure.
- R2/S3 conditional publication and Artifactory staging/promotion with serialized publisher index updates.
- Cross-platform native fixture and real dashboard installation checks; clean Ubuntu Desktop graphics/worker isolation and headless Linux acceptance. The [runtime policy](self-contained-runtime.md) and [client acceptance guide](client.md) distinguish exact coverage and limitations.

## Release gates

All unchecked gates below remain required before calling an installer production-ready. A successful fixture build is necessary evidence, not release approval.

- [ ] **Package catalog:** complete the approved current-installer component scope: WPILib C++/Java toolchains, libraries, VS Code integration, tools, Romi/XRP support and existing documentation, including Python API docs. RobotPy workloads are deferred. Define supported versions, dependencies, owned paths, licenses, and compatibility across releases. Develop pinned legacy-release/Maven importers alongside producer-output adapters and packaging actions, sharing recipes and equivalence/offline-build tests; see the [catalog migration plan](package-catalog.md). The first real Java/Systemcore SDK slice has locked Linux/Windows/macOS recipes and a four-target native offline build/lifecycle workflow. The five native WPILib tools have locked recipes with private Windows runtimes and complete-core publisher composition; native-window startup gates cover their installation, upgrade and retained-cache lifecycle, while application feature/device acceptance remains incomplete. Java/C++ API documentation has a locked shared recipe integrated into the four-target SDK workflow, including independent installation, offline browser/equation rendering, upgrades and retained-cache reinstallation. The user guide and Python API documentation now have locked alpha-8 recipes and independent publisher actions, with offline link/search/equation checks and 11 passing network-isolated Linux native install/retained-maintenance checks; their extended four-platform SDK lifecycle matrix is not yet accepted. Romi/XRP support now has alpha-7/alpha-8 locks for all four hosts, a shared core-fragment recipe/action, offline Java/C++ simulated-HAL checks and eight passing Linux native lifecycle checks; its expanded SDK matrix is still pending. The managed VS Code recipe now emits metadata-only external-archive packages from locked legacy/producer inputs; the native-client acceptance workflow now covers real editor startup and retained-cache removal/reinstallation/uninstall. The five language extensions now have locked recipes, a producer action and a versioned fixed-root adapter. Local combined native acceptance covers activation, SDK/tool discovery, all seven native tool windows, generated offline Java/C++ builds and both language servers’ WPILib definition lookup. All 24 components compose into one accepted Linux catalog; final cross-platform combined acceptance, editor version upgrades and pristine-host Linux sandbox authorization remain incomplete. The general demo fixtures are still markers.
- [ ] **Installation behavior:** implement and validate the approved fixed roots and same-root legacy detection/removal prerequisite; in-place legacy migration is not required for this milestone. Finish launchers/shortcuts, file associations, permissions/elevation, and applications running during updates. Test interrupted extraction, failed operations, rollback/recovery, disk-full behavior, and Windows reboot/replacement scenarios.
- [ ] **Client UX:** use the [requirement and acceptance checklist](client-ux-acceptance.md); implement the guided workload wizard specified above and finish its selection, review, progress/error, cancellation, accessibility/localization, disk-space, network, retry/resume and cache-cleanup acceptance. Editable registry-driven profiles with visible required dependencies, refreshed installed-package status after operations, verified operation previews, a bound GUI review, signed inline license text, per-filesystem disk-space previews and preflight checks, authenticated payload resume, retries with new verification and consent, actionable error summaries, structured operation phases with bounded copy progress and concurrent download counters, reviewed download-cache cleanup that preserves installed files and TUF history, a local installed-package view and dependency-safe removal without repositories, routed keyboard reviews and focus restoration with dynamic accessible status text, native Linux X11 AT-SPI, Windows UI Automation and macOS AX registration/dialog-action/protected-password-role and value-privacy checks, embedded English UI resources with validated format arguments and expanded-text layout checks, shared proxy/TLS configuration with session-only credentials and explicit additional public roots, and cancellation during preparation/downloads before the atomic apply boundary are implemented. The GUI disables cancellation during Qt package mutation and explains why it must finish. GUI/CLI package mutations now use a private coordinator with an explicit apply acknowledgment: frontend loss cancels preparation but does not stop an acknowledged operation. Public Windows maintenance entries now open local inventory or a removal review, with native checks after deleting original media. A staged operation journal and explicit recovery review now bind filesystem and Windows registration state for untouched preparation, verified intact preimages after start, proven completed Qt commits and resumable entry publication; reviewed partial-mutation rollback is implemented with four-platform native core contracts; final packaged interruption and power-loss acceptance remain incomplete. Native Wayland bridge integration and external probes pass native and clean Ubuntu Desktop acceptance. High-contrast palette rendering passes the four-platform native matrix, with live Windows system-scheme and Linux portal transitions also verified. Focused Linux Orca probes verify generated field/password announcements and reject layout class names; these are not complete keyboard/reader journeys. Representative school TLS inspection with an explicitly configured public CA passes all four native targets, including rejection of modified metadata and package bytes. Full screen-reader acceptance, actual macOS contrast preference changes, the transient private Windows OS entry before fresh-install commit, interrupted-transaction recovery and the other listed UX items remain incomplete; the current GUI and download behavior are development interfaces.
- [ ] **Trust and deployment:** provision the approved primary R2 and backup Artifactory HTTPS endpoints above, with reviewed registry/publisher paths and allowlists; conduct root/archival key ceremonies, define custody/thresholds and recovery drills, configure protected CI environments and least-privilege secrets, and validate real publication, replication and backup selection end to end. Keep fixture trust and loopback exceptions out of release bootstraps.
- [ ] **Client delivery:** implement reviewed release builds, macOS signing/notarization/quarantine validation using the established GitHub Actions secret convention, authenticated manager self-update and recovery, provenance/SBOM, dependency update policy, and complete Qt/upstream source/relinking/license obligations. Windows Authenticode signing is deferred and is not a first-release gate. Adapt the existing installer's macOS signing and dual-upload workflow; the protected macOS signing build and [authenticated, replicated manager publication](../deployment/manager-delivery.md) are implemented. Publication contracts bind exact native acceptance and final artifact hashes; client-side review/replacement/recovery is implemented with local Linux native acceptance; final platform validation and live deployment remain open.
- [ ] **Acceptance matrix:** run pristine supported Windows/macOS installations, macOS 14, representative Intel/AMD/NVIDIA Linux GPUs, international keyboards/compose input, supported filesystem/USB behavior, and installation interruption scenarios. Linux/Windows ARM remain blocked until native tooling and acceptance runners exist. Virtual graphics do not establish physical-GPU coverage.
- [ ] **Integrations and operations:** implement VS Code update discovery/launch behavior, supported diagnostics/log collection and support procedures, release retention/revocation communication, and monitoring of metadata renewal and last-successful offline bundle age.
- [ ] **Release governance:** configure required CI status checks for the current workflow names, define release owners and rollback decisions, and bind approval to the exact delivered client hashes, platform-signing status, package set, trust roots, and acceptance reports. Record the Windows Authenticode deferral explicitly. Publisher publication gates must continue to verify the exact candidate and upgrade baseline.

## Next implementation sequence

1. Finish final-code native acceptance for the implemented 24-component alpha-8 catalog, fixed roots, guided workload wizard, editor/tool discovery, shortcuts and explicit application-shutdown consent. Diagnose the Windows runner loss without counting it as a test pass; complete editor version-upgrade and profile-refresh acceptance.
2. Complete final-code platform acceptance of the implemented authenticated manager update discovery, reviewed restart/replacement and recovery. Complete the upstream source, attribution, license and relinking inventory; the current SBOM explicitly marks its inventory incomplete.
3. Finish remaining lifecycle recovery and integration acceptance that can run without production credentials or manual hardware, retaining exact artifact hashes and platform results.
4. Provision production trust, reviewed R2/Artifactory storage mappings, protected environments and signing secrets; validate identical live publication, renewal, fallback and macOS Developer ID/notarization/quarantine behavior. Complete the clean-machine/hardware matrix and exact-artifact release approval.

Development instructions are in [CONTRIBUTING.md](../CONTRIBUTING.md).
