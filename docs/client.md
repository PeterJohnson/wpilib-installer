# Installer client

`client/` contains a single NativeAOT C#/Avalonia application with an embedded private Qt Installer Framework engine. `tools/build_client.py` builds Windows x64, macOS Intel/ARM64 and Linux x64 distributions. End users do not install .NET or Python. GUI and JSON CLI operations use the same verification, planning and execution code.

## Installation and maintenance

The client verifies archival authorization, publisher manifests, payload hashes, dependency closure, profiles, package ownership and versions before staging a local repository for Qt. Qt owns component operations and installed inventory. Installation locks and retained state bind maintenance to the installation's trust and scope.

The manager gives Qt flat component-tree locations so dotted package IDs do not
implicitly select or remove other packages. Package IDs and explicit dependencies
remain unchanged. Only private working indexes and journal-protected installed Qt
inventory are normalized; signed bundles and cached publisher metadata stay intact.

Online operations authenticate the registry and each publisher repository, download only requested archives, and reverify caches before use. Metadata verification failures never become network fallback. Verified root and timestamp progress survives failed refreshes. Every root transition is verified from the original bootstrap, with a 1,024-new-root per-operation budget and no fixed lifetime rotation limit. When a pass reaches that budget, the GUI explains that verified progress is saved and offers Retry to continue. The CLI retains the `root-update-pending` identifier; only the typed continuation condition receives that guidance.

Offline bundles preserve their registry revision and independent indefinite archival authorization. Old media cannot reset online rollback floors. An offline installation can later use online updates. The client retains its public application and verified media/caches so maintenance works after original downloads and USB media are removed.

Release compatibility paths also support an existing parent-directory symlink:
for example, Linux `~/wpilib` may already point directly to
`~/.local/share/wpilib` (or the configured XDG destination). The manager preserves
that link and uses the real release directory without creating a per-year
self-link. Links to other destinations and redirected release directories are
rejected before installation.

Packages may declare upstream archives that must be downloaded separately rather
than hosted in publisher repositories. Release schema 2 and offline bundle schema
4 bind each direct URL, browser filename, length and SHA-256 to the signed publisher
release and registry's exact origin allowlist. Only Qt data archives may use this
path; trust metadata and scripts remain publisher-hosted. The browser page lists
additional downloads, and the GUI accepts their intact ZIP/tar.gz files. CLI users
supply repeated `--asset PATH` arguments. Both use the same bounded, verified cache
import and private staging before Qt runs. CLI bundle operations only fetch a missing
sidecar when `--download-assets` is specified. The GUI offers this as a visible,
enabled-by-default option, which can be turned off for strictly offline use. The
review shows each needed download's size and host before license acceptance. Bundle
metadata and package versions remain pinned; the manager fetches only the signed
upstream archive, not online registry updates. Package selection and removal do not
require unrelated archives. Online
updates can fetch a newer archive directly, with redirects rejected, and retain it
for subsequent cache-only maintenance. The operation review lists missing/corrupt
prerequisites and prevents applying an incomplete offline selection.

Before changing packages, the client rejects new payload paths that already contain user files, directories blocking file paths, and unexpected links/reparse points in affected paths at or beneath the installation root. It repeats this check after downloads. Manager/Qt metadata paths cannot be owned by publisher packages. These preflight checks are not a filesystem transaction or protection against concurrent local changes. Interrupted mutations use the separately reviewed [recovery flow](operation-recovery.md).

`remove` removes selected packages while enforcing dependencies recorded in the installed state. It does not fetch repositories or read cached source metadata, so removal remains available after cache cleanup. `uninstall` removes all packages from the same local records without repository access, preserving user-created files, the maintenance application and caches for reinstall. Explicit confirmation is required. Complete manager removal remains release work.

`clean-cache` is a separate, explicitly reviewed local operation. It removes recognized downloaded bundles, payload objects, partial transfers and interrupted copies while preserving installed packages, user files, the retained application/private worker, installation records and all authenticated TUF history. Its approval fingerprint binds the current file list, sizes, timestamps and installed inventory; it does not authenticate payload contents. Cleanup does not recurse into arbitrary folders or follow cache-directory links. Failures may leave a partially cleaned cache, and retry requires a new review. After cleanup, offline reinstall may require the original bundle and upstream archives; online reinstall downloads missing files and continues from the preserved trust history. See the [command guide](../client/README.md#download-cache-cleanup).

The shared operation layer now exposes verified operation previews and an optional approval fingerprint that rejects changed plans before worker execution. The GUI shows the exact plan before installation, updates, removal and uninstall; cancellation at this review leaves packages untouched.

Offline `plan` and `check-updates` authenticate registry/release metadata and inspect archive paths and lengths without copying or extracting package payloads. Apply rereads the source, checks the approval fingerprint, and verifies selected payloads while staging them before Qt runs. Unselected payload hashes are checked by the explicit `verify` command, which still verifies the complete embedded repository set. External sidecars are checked separately as prerequisites. Copies and downloads compute SHA-256 while streaming; resumed downloads include their retained prefix in that hash. Online publisher refreshes and payload staging use at most four concurrent tasks, with shared connection pooling and per-object serialization.

The GUI shows structured phases for source verification, package planning,
file preparation, Qt changes and saving maintenance files. Offline bundle copying
and package downloads show byte totals and progress bars. Package preparation uses
signed archive lengths, counts shared objects once, includes resumed prefixes and
marks verified cached files complete. A server that restarts a transfer resets that
object's position instead of counting duplicate traffic. Bundle installs track their
external archives; online installs track all selected package archives. Other phases
remain indeterminate. These counts describe file preparation, not overall completion
or authenticated content: hashes and inventory checks still must pass. The UI polls
immutable snapshots four times a second, so incoming chunks
do not flood the dispatcher. Cancellation/error/completion messages take precedence.

Release maintenance uses the same Java, C++ and Tools checkboxes as the fresh-install
wizard. Initial choices come from actual installed inventory, including custom
packages. A mixed checkbox state indicates a partial workload. Changing a workload preserves shared
packages needed by other selected workloads and unrelated custom choices; Advanced
selection exposes individual packages. Checking a source preserves the selection
instead of enabling every workload. The installed-only view selects only packages
already present; check a source to add missing components.

New installations retain workload definitions in local state so maintenance can
group packages without network access or package caches. Older installations read
authenticated registry metadata from their retained bundle. If that metadata is
unavailable, individual installed-package selection still works and the UI asks
the user to check a source before enabling workload choices.

Progress logs include `TIMING` JSON records for source loading, bundle copying/hashing, planning, payload staging, Qt execution and the complete operation. These timings exclude launcher startup; measure from the public process invocation when comparing end-to-end latency.

The review includes a licenses and notices tab populated from authenticated package metadata. License text is plain text, available offline, and bound to the approval fingerprint. The client never fetches individual license documents or renders active markup. Historical bundles without inline text remain installable and explicitly identify missing documents; users must review their supplied license files. Removal requires no license acceptance. See the [package license contract](package-licenses.md).

Interrupted online payload downloads retain a bounded `.partial` file outside the verified object cache. A retry requests the remaining byte range; a server that ignores ranges restarts the transfer. Only a complete file matching its authenticated length and SHA-256 enters the verified cache. Invalid ranges, oversized responses and corrupt completed files are discarded. Cache-only installation never uses an incomplete transfer. Metadata freshness, signatures and rollback checks still run before payload reuse. This implements retry across attempts. The GUI Cancel action interrupts preparation, metadata requests, payload transfers and verified archive copies. An accepted cancellation leaves installed packages unchanged and preserves bounded partial downloads for a later retry. User cancellation never triggers metadata-cache fallback. Once package application starts, Cancel is disabled and closing the window is deferred until Qt finishes and the manager reconciles its state; terminating a mutating Qt process is not a supported cancellation mechanism. After a preparation failure or cancellation, the GUI offers an explicit retry using a copy of the requested source, packages and local archives. Retry discards previous plan approval and license consent, then performs verification, dependency planning and review again. Editing the source, package choices or archives clears the saved retry request. Failures after package application starts do not offer retry because the installation may require inspection or recovery. The status area gives short guidance for missing files, permission failures, invalid archives, server errors and timeouts; the original diagnostic remains in Show details. Verification failures are not described as ordinary connectivity errors. Automatic background retry remains separate. Interrupted transactions use the reviewed rollback and verification flow described in [operation recovery](operation-recovery.md).

Package mutations now run in a private coordinator using the same delivered
application. Both GUI and CLI must acknowledge the apply boundary; a lost front
end before acknowledgment cancels preparation, and a lost front end afterward
does not stop the coordinator's Qt operation, inventory checks or state commit.
The coordinator holds the installation lease until it finishes, and Qt inherits
that lease in case the coordinator itself exits abruptly. A local journal now
stages approved state and maintenance assets and records verified Qt completion.
The GUI/CLI recovery review can clear untouched preparation, finish a verified
interrupted commit, or restore verified pre-operation files, metadata and owned
Windows registration after partial Qt mutation. Rollback preserves interrupted
versions and requires separate consent to close affected applications. Damaged or
ambiguous evidence remains blocked. See the [execution and recovery boundary](operation-recovery.md)
for protocol limits, acceptance coverage and remaining storage-fault/power-loss work.

Operation previews report the additional space needed on each filesystem, combining installation, retained media, verified download cache, private worker and temporary extraction allocations when those paths share storage. The estimate includes the old and new payloads during replacements, per-file allocation overhead and a reserve of at least 64 MiB (5% for large operations). Offline media is checked for verification workspace capacity before copying or extracting it. Free space is checked again before downloads and immediately before Qt runs; insufficient space or read-only storage prevents applying the operation. Changing free-space readings does not invalidate approval of an otherwise identical package plan.

Bulk offline bundle snapshots, selected package archives and Qt extraction use
private temporary directories beside the installation, on its parent filesystem.
They do not depend on the capacity of a RAM-backed `/tmp`. Small launcher and
metadata-preview files still use the OS temporary directory. The verified bundle
snapshot is moved into the recovery journal without another full copy; recovery
retains an independent source until the final maintenance cache is committed.
Normal completion or cancellation cleans up temporary workspaces; an interrupted
mutating operation preserves its journal for recovery.

These are conservative estimates of remaining allocations after metadata/media verification, not disk reservations or a transactional disk-full recovery mechanism. Other processes, quotas and shared APFS/server storage pools can change effective capacity; a successful preflight does not guarantee an operation cannot later run out of space. The CLI includes per-purpose allocations in `plan.storage`, and the GUI displays the per-filesystem requirements in its review. Linux headless acceptance uses an isolated small filesystem to verify that the real native client reports insufficient capacity and never creates the installation or Qt worker.

After the first successful catalog check, the GUI collapses source settings into a visible source/folder summary so use-case selection stays within the minimum-size window. The source section remains expandable, and changing its values reopens it and clears the old catalog. The GUI supports source/folder/media selection, registry-defined profiles, individual packages, install/update/remove/uninstall and progress output. After an operation, package labels and update counts reflect the resulting inventory and the authenticated catalog used for that operation. Changing the source, bundle or installation folder clears the old selection until packages are checked again. Both removal commands refresh an existing catalog view using local inventory without requiring repository access. Existing installations open in a local installed-package view; the Installed packages action reloads it after changing folders. This view displays installed versions without claiming that they are the latest available versions. Source checks provide the separate available-package/update view. Choosing a profile fills the explicit package choices. Users can customize it without losing the other selections; required dependencies are visibly checked and cannot be independently deselected. Removing the last consumer releases its automatic dependencies from the selection. The final verified review still controls the exact operation. The public launcher forwards CLI output and retains the complete public application for maintenance. See the [command guide](../client/README.md) and [build instructions](../CONTRIBUTING.md).

## Keyboard and accessible status

The main window starts with focus in the installation folder, moves to Cancel
while preparing an operation, and restores an available control afterward.
Escape requests cancellation during preparation/downloads; it cannot interrupt Qt
mutation. Review dialogs initially focus Cancel. Control+Tab (or
Control+Shift+Tab) switches between package changes and licenses; the changes list
is keyboard-scrollable. Dynamic status/source/selection text remains available in
full through automation names even when its visual text is clipped. Status and
selection updates use polite live regions.

Managed and native UI reports exercise routed Tab/Shift+Tab events and actual
control automation peers, with required controls checked in both directions.
These tests cover framework navigation and labeling, not screen-reader speech,
OS accessibility bridges, physical keyboard layouts or high-contrast behavior.
The proxy password uses a dedicated masked input: its automation peer supports
writing but returns an empty value, publishes no text-change values and exports no
text-presenter children. This protects the value beyond visual masking. The pinned
source patches add the protected role to the framework peer API and desktop
bridges. External OS probes verify this independently of managed peer tests;
screen-reader speech still requires platform acceptance.
The Linux native matrix also invokes `tools/check_client_atspi.py` through an
isolated D-Bus session. An external AT-SPI client discovers the shipped application,
reads the named editable installation field, opens Network settings through its
accessible action, checks that the populated password cannot be read through the
OS bridge, and cancels without modifying settings or installing anything. This
is independent of the application's UI report hooks. Avalonia 12.1.6 fixes an
[X11 accessibility startup thread race](https://github.com/AvaloniaUI/Avalonia/blob/12.1.6/src/Avalonia.X11/X11AtSpiAccessibility.cs)
that left the native application unregistered with 12.1.1.
The Windows native job uses `tools/check_client_uia.ps1` against the shipped
application's private GUI process. An external UI Automation client verifies the
installation field's label and editable value, invokes Network settings, sets a
disposable password through ValuePattern, rejects value/text readback and exported
template descendants, then cancels without saving. Owned dialogs can appear below
the main window in the UIA tree. The harness scopes lookup to the launched process
and records the executable hash; it does not drive application test hooks.

The client builds against [small pinned Avalonia source patches](../client/vendor/avalonia/README.md)
for secure password roles. The custom password peer opts into `IsPassword` while
retaining its write-only value provider and hiding template descendants. Windows
maps this to UIA `IsPassword`, Linux to AT-SPI `PasswordText`, and macOS to
`AXSecureTextField`. Empty readback and the OS protected role are separate
requirements; all three external probes require both.

The macOS native job compiles `tools/check_client_ax.swift` as test tooling. The
probe uses Apple's AX API against only the launched native GUI process, exercises
the same field/action/cancel flow, and checks the protected subrole, accessible
password editing without value readback, and absence of template descendants.
It records the executable hash and whether macOS authorized the helper as an
accessibility client. Missing TCC authorization fails the check as blocked; the
harness does not change OS permissions. The patched native dylib and managed
bridge are built together, using an optional interface without changing the
existing automation-peer vtable.

All three OS bridges can be retested from a successful native CI artifact with
`client.yml`'s `accessibility_run` input and its usual `platform` selector. Reports
retain the distinct application and harness source revisions. This mode exercises
the actual delivered binary without rebuilding SDK/editor bundles or rerunning
unaffected installation suites. Older binaries without the protected-role patch
cannot pass the stricter probes.

Secure-field roles are tracked upstream in
[Avalonia issue #22921](https://github.com/AvaloniaUI/Avalonia/issues/22921).
The peer API and Windows bridge in 12.2.0 still lack this capability, so an upstream
version upgrade alone does not replace the patch. Retire the patch only after a
reviewed upstream release passes these same checks.

A second pinned patch registers native Wayland windows with Avalonia's existing
AT-SPI server and removes their roots when hidden or disposed. The external Linux
probe selects X11 or Wayland explicitly, including dismissal and reopening of the
Network settings dialog. Wayland checks remove `DISPLAY` so they cannot silently
pass through X11. Native CI runs both backends; the stock Ubuntu Desktop VM harness
also requires both probes using preinstalled OS accessibility libraries, without
adding guest packages. Local Linux NativeAOT checks pass on both backends; the
Wayland bridge passed native acceptance on all four targets and clean Ubuntu
24.04/26.04 Desktop acceptance on both display backends. The probes use private
runtime sockets and explicit bus addresses to avoid the real desktop's AT-SPI bus.
Managed checks alone do not close this gate.

Fresh cross-platform native acceptance is required after changing the framework
patch. Screen-reader speech, physical keyboard layouts and high-contrast acceptance
remain release work.

## High-contrast appearance

The client follows the OS high-contrast preference while retaining the Fluent
control templates and accessibility peers. It uses opaque text, boundaries,
selection and focus colors, and reserves space for visible scrollbars. Windows
uses the user's system contrast colors, including customized schemes; macOS and
Linux use light/dark contrast palettes. Disabling high contrast removes the
overrides and restores the normal theme without restarting the application.

A pinned framework patch adds Linux portal contrast reads/notifications and
propagates Windows custom-palette changes. Report-only palette overrides support
local screenshots; an isolated external Linux portal test exercises actual
preference notifications and rendered window colors. Native palette checks pass
on Windows, Linux and both macOS architectures. Live Windows settings checks
exercise dark and light contrast schemes and restoration of the normal theme
without restarting the application; the disposable runner's effective system
settings are restored afterward. Linux portal transitions pass on both display
backends. Actual macOS preference changes, physical keyboard focus and complete
screen-reader journeys still require acceptance.

## UI language resources

The first UI ships in English. Application-owned labels, review text and short
error summaries use an embedded JSON catalog, with source English as the fallback.
`--ui-language en` selects it explicitly; it does not change CLI JSON, package IDs,
versions, signed publisher data, license documents or diagnostic logs. Formatting
currently remains invariant, keeping the native application independent of ICU or
installed language packs. Human translations, locale-specific formatting and
right-to-left layout still need implementation and native platform review.

Additional reviewed catalogs can be embedded in a new client build. They must
preserve the source message's argument indices, though arguments may be reordered.
There is no downloaded UI-text mechanism. The development-only `qps-ploc` language
expands/accentuates English to expose wrapping problems and requires a UI test report;
it is not a translation or a supported user language.

## Acceptance workflows

- `client.yml` builds all four NativeAOT targets with warnings as errors and runs offline lifecycle, online/cache, TUF, archival and external-sidecar checks. Linux adds networkless headless containers and fresh Ubuntu Desktop VM checks.
- `client.yml` with `suite=offline`, `suite=online`, or `suite=extended` runs extended fixture and real Elastic/AdvantageScope lifecycle suites.
- `desktop-real.yml` packages pinned dashboard upgrades and tests fresh Ubuntu Desktop installations under native Wayland and X11.
- `tooling.yml` and `dashboard-releases.yml` verify publication tooling and native exact-package release gates.

Trust checks are maintained in `tools/client_trust_checks.py` and `tools/client_policy_checks.py`, invoked through `tools/check_client_trust.py`. They exercise signed fixtures, verified-cache failures, rollback and expiry, resumable long root histories, dynamic publishers, independent archival authority and canonical encoding. Online fixture generation reuses the same signed-root generator. The native client matrix uses disposable HTTPS roots and a credential-challenging CONNECT proxy to exercise metadata/payload transport, reject untrusted, wrong-host and expired certificates even with valid cached metadata, and verify offline/cache independence from unavailable CA files. The fixture roots never enter the operating system trust store. A separate school-inspection fixture terminates client TLS with an independent CA and verifies the real origin. Its native tests cover certificate-error guidance, settings cancellation, authenticated discovery, metadata and archive tampering, upgrade retry, and retained maintenance with the inspector and configured CA unavailable. These checks use the application's additional-CA setting; they do not certify a particular school's appliance or certificate enrollment policy.

Offline CI tests deny network access, delete the original application/media and verify retained maintenance, uninstall and reinstall. GUI lifecycle checks verify package labels across catalog checks and modifications in the same window, including the empty inventory after uninstall. Online tests include offline-to-online upgrades, on-demand payloads, unavailable-origin fallback and server-off uninstall. Real-package tests verify payload bytes, modes, symlinks, obsolete-file removal and Qt inventory; they do not launch dashboard applications.

`tools/check_client_sidecars.py` exercises signed synthetic upstream ZIPs through
the delivered app: tools-only selection without sidecars, missing/wrong-file
rejection, GUI prerequisite review, install/upgrade, obsolete-file removal and
retained maintenance after the original application and media are deleted. Its
separate online phase verifies independent TUF publisher discovery, direct URL
fetching, rejected redirects, unchanged offline registry provenance and retained
online archive reuse. Offline CI denies network access with the same native
isolation used by ordinary bundle acceptance. These are archive protocol checks;
real Microsoft editor and extension/layout acceptance is still required.

CI uploads reports, hashes, logs and rendered screenshots as build artifacts. Windows/macOS hosted-runner checks use PATH isolation and dependency audits; pristine desktop validation remains a release gate. Linux VM/container conditions and graphics-library isolation are described in the [runtime contract](self-contained-runtime.md).

## Release requirements

This is a development client. The complete first-release catalog, guided installation and maintenance, verified rollback, platform integration and authenticated manager updates are implemented with the recorded automated coverage. Production trust/publication, real macOS signing/notarization acceptance, source/relinking review, complete manual UX/accessibility and expanded clean-machine, hardware, storage-fault and reboot acceptance remain in the [readiness plan](production-readiness.md). Complete manager removal is still separate from package uninstall. RobotPy workloads and Windows Authenticode signing are deferred; existing Python API documentation remains in scope. macOS release credentials follow the existing installer's [GitHub Actions secret convention](../deployment/ci-signing.md#platform-signing-policy). Native Wayland requires further production evaluation. Test artifacts embed disposable trust keys and must not be distributed as production installers.

### Focused Linux screen-reader acceptance

The client carries a pinned Linux accessibility-name correction: unnamed layout
containers no longer acquire implementation class names as user-facing labels.
A real Orca probe verifies focused field and password-role announcements, rejects
layout class names, and checks that the session password never reaches the reader
log. A negative-control native build fails the class-name check. The corrected native
X11/Wayland probes pass, including generated labels and protected password
semantics. Windows and both macOS architectures also pass their external OS bridge,
palette, offline/online lifecycle, retained maintenance and uninstall checks. Stock
Ubuntu 24.04.4 and 26.04.1 Desktop checks pass for the same Linux application:
both X11 and Wayland speech probes, offline fixture installation/upgrades, and
retained maintenance after deleting the original installer and bundles. The probes
use external AT-SPI focus/actions and a private null audio sink; complete screen-reader and physical-keyboard journeys remain required
by the [UX acceptance gate](client-ux-acceptance.md).

### OS maintenance entry

Windows commit publishes the retained public manager in Apps & Features.
`--maintenance-action modify --root "<absolute installation>"` opens local inventory;
`--maintenance-action uninstall --root "<absolute installation>"` opens the package
removal review. Neither command accepts operation/source/consent switches or applies
changes automatically. Empty installations remain in the local inventory view.
Removing packages preserves the maintenance application, private worker and the OS
entry. Registration publication is journaled; see
[operation recovery](operation-recovery.md#public-windows-maintenance-publication).

### Per-user application entries

After a release-configured installation or package change commits, the manager
refreshes the current user's Linux application entries or Windows Start menu
folder. Entries cover the retained manager and installed editor/tools and launch
through the manager, preserving verified paths and per-user profiles. macOS gets
an alias in `~/Applications` to the retained, sealed manager app; its editor/tool
picker supplies the application actions without modifying signed app bundles.
The existing WPILib icon is used. No global entries or elevation are required.

A separate bounded receipt under `~/.wpilib-manager/shortcuts/` records the exact
owned entry bytes or link target. Changed or foreign entries are preserved and
reported. Package removal deletes only matching owned application entries; the
manager entry remains for maintenance. An interrupted publication can resume
from its saved old/new identities. On a shared Windows installation, these are
per-user entries; another user's entries are refreshed when that user runs the
command, and the retained manager rejects launches of removed packages.

A shortcut conflict or OS error does not undo a completed package operation.
Retry independently with `--command refresh-shortcuts --root INSTALLATION_ROOT`.
The Linux GUI uses the manager desktop filename as its Wayland application ID and
X11 window class, so docks and app switchers resolve the bundled WPILib icon.
Before installation, launching the downloaded manager registers a hidden per-user
desktop entry pointing to the public executable. Installation promotes that same
entry to the visible maintenance shortcut. Opening the GUI preserves other tool
shortcuts and user-edited entries; unavailable desktop metadata does not block startup.
Linux entries follow the [Desktop Entry argument rules](https://specifications.freedesktop.org/desktop-entry/latest/exec-variables.html);
Windows entries use the OS [Shell Link API](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ishelllinkw).
Focused local contracts cover ownership, interrupted publication, removal and
actual Linux desktop parsing/launch with special characters. Final NativeAOT and
platform entry acceptance remains required.

### Closing applications before package changes

If an affected editor or tool is running, the change review lists its name and
process ID. Select **Close the listed applications before continuing** to permit
the manager to request shutdown before removing or replacing its files. The
option is off by default; Cancel leaves applications and packages unchanged.
Save work first. Windows sends a normal window-close request; Linux/macOS send
SIGTERM. If a process cannot be closed or remains open after 15 seconds, the
operation stops before package mutation. Background Windows processes without a
closable window must be stopped manually, except supported Gradle daemons, which
receive a verified Gradle shutdown request as described below.

Approval binds the process ID, start time and executable path, rather than a
reusable PID alone. Newly started applications require a new review. A retry
clears shutdown consent, and another check immediately before mutation catches
applications started during staging. Process inspection remains best effort for
protected processes belonging to other users; OS file locks still apply.

CLI previews expose `running_applications` with one approval `token` per process.
After reviewing the plan, repeat `--close-application TOKEN` for each approved
process along with the usual `--expected-plan PLAN_ID` and removal/license
consent. There is no implicit shutdown in an unattended operation.

### Editor defaults

Managed editor preparation adds missing WPILib preferences to existing JSONC
settings without reformatting comments or replacing user values. Defaults include
Java runtime and terminal configuration, update/recommendation preferences and
Settings Sync exclusions. Existing runtime choices and unrelated extensions are
preserved. Configuration is prepared after installation and refreshed when launching the
installed editor.

After package commit, shell integration creates owned `wpilibcode/wpilibvars*`
helpers for the installed JDK and seeds both `~/.gradle/wrapper/dists` and
`~/.gradle/permwrapper/dists` from the verified installed Gradle archive. Source
`.sh` helpers from bash, or use the Batch/PowerShell variant on Windows. Changed
helpers and conflicting cached bytes are preserved. Removing the JDK removes only
unchanged owned helpers; user Gradle caches remain. `refresh-shortcuts` retries this
per-user setup independently after a successful package operation.

Before closing approved JDK processes, the manager queries the verified installed
Gradle distribution for daemons in the normal, permanent-wrapper and managed-editor
caches. It requests Gradle shutdown only when every active daemon reported in that
cache is among the approved process IDs and current process identities still match
the review. Shared caches containing unapproved daemons are skipped. Other running
applications retain the ordinary consent-based shutdown behavior; no daemon is
force-killed. Gradle shutdown does not require a Windows application window.

Shortcut refresh also maintains Windows desktop launchers and the Linux editor
Desktop entry, plus a verified offline user-guide launcher when that package is
installed. On Windows, `--command authorize-shared-shortcuts --root PATH` requests
UAC authorization to create all-users Start-menu and desktop entries. Shared entry
receipts live under ProgramData; ordinary package operations continue to refresh
only the current user's entries. Repeat the authorized shared refresh after package
changes to reconcile shared entries. The same action is available under **Help
and setup → Create shared shortcuts (administrator)**. `launch-documentation` verifies and opens the
installed guide without contacting a repository.

The **Help and setup** menu also provides online documentation, known issues,
release notes and SystemCore beta links. On macOS, **Show VS Code in Finder**
reveals the installed app so it can be dragged to the Dock.

Linux editor packages now carry verified, reversible Electron desktop metadata
changes. The desktop ID matches the installed WPILib launcher and its icon on
X11 and Wayland. This requires rebuilding the editor package and offline bundle;
a manager update alone preserves the old bundle's original signed metadata.

## Offline Maven metadata

After a successful install, update, remove, uninstall or recovery, the manager
rescans `ROOT/maven` and regenerates artifact-level version indexes and SHA-1,
SHA-256, SHA-512 and MD5 sidecars. A no-change update/removal also retries this
integration. The standalone `refresh-maven-metadata` command handles artifacts
copied or deleted outside the manager; see the [CLI examples](../client/README.md#offline-maven-version-indexes).
The scan uses standard Maven repository paths, checks POM coordinates (including
parent inheritance and unresolved published properties), and includes classifier
artifacts and timestamped snapshots. Checksums, signatures and incomplete-download
markers alone do not advertise a version. XML DTDs and repository links are rejected.

Each index contains the complete locally available version list. Ordering is
deterministic; Gradle applies its own version comparison and status rules when
resolving ranges and dynamic selectors. The generator does not guess `latest` or
`release` fields. Version-level timestamped-snapshot mappings and group-level
plugin-prefix mappings remain publisher inputs. All dependencies must be present
for a fully offline build; an index does not supply missing artifacts or POMs.

Generated files are derived integration files, outside signed package payloads.
Their ownership hashes live in `.wpilib-manager/maven-metadata.json`. Refresh holds
the installation lock, validates the input before publication and atomically
replaces individual files. A receipt records both possible hashes across each
write so retry can complete an interrupted refresh. Removing the final version
removes the owned index and checksums. This is retryable derived-state repair,
not an atomic transaction across every artifact's index.

Foreign or edited indexes cause a preflight conflict. Explicit
`--replace-maven-metadata` saves conflicting files in a new backup directory before
regeneration and removes any now-invalid detached signature. It never overrides
signed package ownership or snapshot/plugin mapping protection. Finish external
repository writes before invoking the command; the manager's lock cannot coordinate
unrelated artifact-copying tools. If regeneration fails after a package operation,
packages remain committed and the GUI/log reports repair instructions rather than
claiming the package operation rolled back.

## Shared Maven artifact claims

Signed `file_records` and `owned_files` are also the per-component Maven dependency
claims. Publishers include their complete resolved dependency closure in their
payload: implementation artifacts and classifiers, POMs, parent POMs, BOMs, Gradle
module metadata, and plugin marker/implementation dependencies where applicable.
The packaging pipeline freezes exact bytes and versions before signing. Neither
bundle assembly nor the installed manager resolves or fetches missing Maven
transitives. The offline acceptance build is the closure check.

Multiple components, including different publishers, can claim the exact same
standard Maven repository path when their complete file records match. Only
ordinary non-executable artifact files are shareable; links, platform attributes,
case-only aliases, group/artifact-level indexes and other installation paths retain
exclusive ownership. Different versions occupy distinct paths. Different content
at one coordinate is rejected before Qt starts. Payload archives remain independently
authenticated; the installed Maven tree has one file for matching claims.

During install/update/remove/uninstall, the manager derives the union of claims
from the complete resulting installed state. Qt may undo an earlier owner's
extraction when that owner changes. Before transaction completion, the manager
restores a surviving claim from a verified pre-operation snapshot if needed and
removes a resurrected extraction backup when its last claim disappears. It never
uses an unverified cache or assumes a missing new artifact was installed. These
changes are inside the same recovery boundary as package files and inventory;
interruption before completion requires verified rollback. Metadata generation then
indexes the resulting repository. There is no independent reference counter to drift
from installed package state.

An upgrade must continue claiming every dependency the upgraded component requires.
Another component's old-version claims keep those files installed independently of
the SDK's new version. Installer-package dependencies still control component
compatibility and prerequisite selection. Gradle resolves classpath version conflicts
separately; retaining both versions does not establish API/binary compatibility.

Externally copied artifacts remain unowned. The metadata refresh CLI indexes them
but does not adopt, pin or infer their dependencies on managed files. A project or
manual copy is not an installed consumer claim. Install its complete vendor package
to obtain managed retention, or keep externally managed dependencies in a separate
repository. Existing user-owned path collisions remain protected.

Gradle plugins use the same sharing rules. Offline projects must configure the local
repository for both `pluginManagement.repositories` and project/buildscript resolution.
The SDK gate tests a synthetic vendor library and plugin alongside real GradleRIO
and WPILib, including a shared Gson dependency, with fresh Gradle homes and no remote
repositories. It verifies the plugin marker, plugin transitives, SDK/project classpath
and actual execution. The native fixture separately checks cross-publisher claims,
removing the original owner, retained old versions during upgrades, and final removal.
