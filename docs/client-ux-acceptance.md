# Client UX acceptance

This checklist expands the Client UX gate in [production readiness](production-readiness.md).
It does not mark that gate complete. Record the exact application revision/hash,
platform, display backend, settings, and result for an acceptance run. An application
artifact reused with a newer harness still represents its original application
revision. Passing a managed fixture is not evidence for a packaged native client.

## Automated coverage

| Requirement | Required behavior | Existing evidence mechanism |
| --- | --- | --- |
| Profiles and components | Registry profiles select explicit components; required dependencies remain visible and cannot be removed independently; installed versions refresh after operations. | Core planning contracts, populated managed UI reports, native offline/online suites. |
| Review and licenses | The review identifies exact changes and authenticated license text. Cancel leaves the installation unchanged; changed plans require fresh review and consent. | Core approval/license contracts and native review/cancellation checks. |
| Progress and errors | Long operations stay responsive; phase and byte counters describe actual work; status, errors and diagnostics remain accessible at minimum window size. | Managed and native UI reports, bounded-copy/download contracts, rendered screenshots. |
| Cancellation and retry | Preparation can be cancelled without mutation. Qt mutation clearly disables cancellation. Retry repeats verification and review, and uses only authenticated completed downloads. | Cancellation/download contracts and native offline/online scenarios. |
| Disk space | Combined allocations on each filesystem are checked before mutation; insufficient capacity does not create an installation or worker. | Storage contracts and native headless small-filesystem acceptance. |
| Cache cleanup and maintenance | Cleanup needs separate consent, preserves installation and trust history, and supports later removal/uninstall without repositories. | Cache contracts, native offline/online suites, retained-manager checks. |
| Network settings | Proxy credentials stay in memory; custom roots do not disable hostname, expiry or server-authentication checks. Missing settings do not break offline maintenance. | Native HTTPS/CONNECT-proxy suite and external password privacy probes. |
| Keyboard and accessible controls | Controls have useful names, logical navigation, focus restoration and accessible actions. Passwords have protected OS semantics and no readable value. | Managed navigation checks plus external UIA, AX and AT-SPI probes. Linux probes must pass separately on X11 and Wayland. |
| Language and layout | Shipped English text is complete; format arguments survive translation; expanded text, populated dialogs and minimum-size layouts remain usable. | Catalog validation, UI text contracts, expanded-text reports and screenshot inspection. |
| Self-contained delivery | The public application and retained manager support the same flows without an installed development runtime. | Four-platform NativeAOT matrix, headless containers and clean Ubuntu Desktop VMs. |

The Linux Orca probe additionally exercises real generated speech for the
installation folder, network action and protected password field on both display
backends. Its silent audio sink and external accessible focus/actions do not
establish audible output or keyboard navigation. It rejects the implementation
class names previously announced by the Linux bridge. Record native and stock
Desktop results separately from managed development results.

The root-history continuation UI passes focused contracts, managed screenshots,
and the 69-check native online suite on all four targets in the
[coordinator checkpoint](operation-recovery.md#coordinator-implementation-constraints).
Its same-window Retry completes a 1,030-rotation history without changing
verification limits or the CLI identifier. The same application builds pass
school-inspection, offline maintenance and trust regression acceptance.

These checks intentionally overlap, but do not replace the acceptance still needed
below. In particular, an accessibility tree with correct roles does not prove that
a person can use the installer with a screen reader.

## Remaining accessibility acceptance

Run the following with the delivered application on supported Windows, macOS and
Linux desktops, including both Linux display backends. Use the platform screen
reader and real keyboard input, not the application's automated-report commands.

1. Launch into a new installation and into retained maintenance. Identify the
   installation folder, selected source, current status and available actions.
2. Select a profile, customize components and inspect required dependencies. The
   reader must distinguish explicit selection, required selection, installed
   version and available update without relying on color or visual position.
3. Open the change review, switch to licenses, scroll long content, and cancel.
   Focus must return to a useful control. Repeat the review and complete an
   installation; status announcements must be useful without reading every byte
   counter update or trapping navigation in the progress area.
4. Exercise preparation cancellation, retry, a verification failure and a missing
   offline archive. Read the actionable summary and reach detailed diagnostics.
5. Open network settings. Edit the session password without exposing its value in
   speech, accessible text, logs or saved configuration. Cancel, reopen, and close
   the dialog; stale or duplicate windows must not remain navigable.
6. Review cache cleanup and remove a component after deleting original media.
   Required dependencies and confirmation requirements must remain understandable.
7. Check popups, file selection, tab order, reverse navigation, Escape and focus
   restoration. Include platform keyboard conventions and representative compose
   input; routed test events do not prove physical keyboard behavior.

High-contrast rendering passes native light/dark palette checks on Windows,
macOS Intel/ARM and Linux. Live Windows dark/light/normal transitions and Linux
X11/Wayland portal transitions also pass without restarting the application.
Actual macOS preference changes remain untested. Complete desktop acceptance must
verify readable text and control boundaries,
visible keyboard focus, selected/disabled/error states, and populated reviews on
both light and dark high-contrast settings where the OS provides them. Screenshots
must show the actual state; ordinary dark mode is not high-contrast acceptance.
Magnifier coordinates and screen-reader behavior need desktop validation beyond
the current headless role/action probes.

## Remaining network and failure acceptance

The selected deployment case is **school TLS inspection**. No school test
environment is available, so use a controlled HTTPS-intercepting proxy with a
school CA distinct from the origin CA. Exercise discovery, package downloads,
retries, settings cancellation and offline maintenance. Trusted inspection
certificates must work; untrusted, expired and wrong-host certificates must fail
with actionable guidance. A trusted inspector must still be unable to alter signed
metadata or package bytes without verification failing before installation changes.

The school-inspection harness terminates CONNECT with an independent CA and
validates its upstream TLS connection. Its eleven lifecycle checks pass in NativeAOT
on Windows, Linux and both macOS architectures, using the application's additional
public-CA setting. Existing forwarding proxy tests remain separate. Representative
fixture acceptance must be reported
separately from validation against a particular school appliance,
certificate deployment or administrative policy. PAC discovery and integrated
proxy authentication remain unvalidated and are outside this selected acceptance
case. No test may bypass certificate or metadata verification.

The Qt worker now inherits the installation lease, preventing another manager
from acquiring it after abrupt parent termination while the worker remains active.
Focused ownership checks pass on all four targets. The later launcher change also
passes its [focused NativeAOT matrix](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46353002091):
it keeps draining child output after a destination write failure, so a full log
device does not stall the child. That matrix uses a synthetic child; a packaged
Linux install and retained uninstall also pass with failed log delivery.

Preparation cancellation is not interrupted-transaction recovery. Forced exit,
worker failure, exhausted storage during mutation and reboot/replacement scenarios
still require implementation and lifecycle acceptance. Those cases also belong to
the Installation behavior gate; the UX gate needs an understandable, safe way to
present and recover from their outcomes. A successful preflight cannot substitute
for that work. The [recovery design](operation-recovery.md) records the current
failure boundary, private coordinator/apply handshake, implemented local journal
and explicit recovery review, and remaining fault checks. Native process-termination
acceptance passes on Windows, Linux and both macOS architectures for verified
preparation and completed Qt mutations, including retained maintenance. Ambiguous
partial mutation stays blocked; extraction/rollback repair, power-loss durability
and the full interruption matrix remain open. The separate
[backup-copy groundwork](operation-recovery.md#backup-copy-groundwork) passes
focused NativeAOT checks on all four targets, including actual platform metadata,
cancellation, independent copies, and non-following directory/link capture.
Journal preparation stores digest-bound pre-operation snapshots, includes root and
directory/link metadata, and accounts for actual backup and intent storage. Proof
version 5 also binds Windows registration identity, ownership and before/completed
state. The integrated native matrix passes at `066670b`, with the Windows GUID
spelling correction validated at `8396079`: eight interruption scenarios per target,
four Windows registry-only tamper rejections, offline-to-online updates and school
TLS inspection. See the [recovery design](operation-recovery.md) for workflow links,
report scope and earlier real-package checkpoints. No partial-operation restore
action is enabled, and those recovery gates remain open. Proof version 7 now also
allows explicit cleanup after a start record when the complete pre-operation
snapshot remains intact. Local contracts and ten standalone Linux scenarios pass;
its cross-platform lifecycle checks are pending.

Windows Apps & Features routing through the public manager passes native
acceptance on all four targets (`1fe596c`, with the Windows fixture correction
validated at `413e9ae`). Modify loads local inventory; uninstall opens the existing
removal review without preaccepting changes. The journal supports resuming the
fixed registration publication sequence while rejecting unrelated changes. See the
[publication contract](operation-recovery.md#public-windows-maintenance-publication).
The reports verify three entry cases per target and thirteen Windows interruption
cases, including each registry publication boundary. This retains the manager
after package removal; complete application removal and the temporary private Qt
entry before a fresh installation commits remain separate work.

An already empty managed installation now treats repeated uninstall as a verified
no-op: no removal consent, worker, journal or installation-state rewrite. A supplied
plan must still match, and inconsistent Qt inventory or bootstrap scope is rejected.
Nonempty removal retains its explicit review/consent requirement. Focused core
contracts and managed minimum-size empty/populated review checks pass locally.
The standalone Linux application passes the expanded 48-check offline lifecycle
(application SHA-256
`b3fb76883afdb0a162bc2f49fa80ca78f03e2bfffc3625150e4e0009661094cb`),
using the shared local display without network isolation; cross-platform isolated
acceptance of this follow-up is pending. The fixture-only extended offline workflow
selects those native checks without rebuilding real dashboard packages.

Use the local iteration and CI cadence in [CONTRIBUTING.md](../CONTRIBUTING.md).
Do not rerun SDK/editor packaging for presentation-only changes, and do not use a
previous successful binary to claim acceptance of later application changes.
