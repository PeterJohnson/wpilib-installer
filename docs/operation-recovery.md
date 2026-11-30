# Interrupted-operation recovery

Status: implementation work remains. This design scopes the recovery required by
both the Installation behavior and Client UX release gates. It does not describe
an available repair command.

## Current failure boundary

The manager holds its installation lock while invoking Qt. It checks the resulting
inventory, retains maintenance assets, and then atomically writes manager state.
If the manager exits between those steps, Qt and manager state can disagree. The
current client rejects that mismatch; it cannot yet recover it.

The installation lease is now passed to Qt as its noninteractive standard-input
handle using the pinned [.NET process API](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/ProcessStartInfo.cs).
The manager retains its own handle until Qt exits. An abrupt manager exit leaves the same open file owned by Qt, excluding
another manager until the worker exits. No PID is used as lock ownership evidence,
and the manager's standard input is not changed. On Unix, explicitly disposing
the manager's FileStream unlocks the shared open file description, so the normal
path must continue waiting for Qt before releasing that stream.

Subprocess contracts on all four native targets cover normal completion, abrupt parent exit,
concurrent acquisition, startup failure and preserving parent input. A separate
check uses the actual pinned Qt engine, pauses it at a controlled loopback
repository, terminates the parent, and verifies exclusion until Qt exits. This
checks ownership during repository loading; it does not establish recovery from
interrupted extraction/removal. The four-platform native workflow includes both
checks and the normal packaged installation/maintenance suites. The current
coordinator checkpoint below includes these ownership checks. The worker ownership
fault check uses the managed core with the actual Qt engine; the lifecycle suites
use the packaged NativeAOT application.

Package versions alone cannot prove that Qt finished. Qt 4.11.0 writes component
inventory during installation and commits maintenance-tool data separately; its
normal exception path can undo operations in the current session. That is not a
power-loss recovery guarantee. See the pinned [Qt implementation](https://github.com/qtproject/installer-framework/blob/4.11.0/src/libs/installer/packagemanagercore_p.cpp)
and [rollback API](https://doc.qt.io/qtinstallerframework/qinstaller-packagemanagercore.html#rollBackInstallation).

## Execution boundary and remaining journal work

GUI and CLI install, update, package removal and uninstall now run in a private
coordinator process using the same shipped application and core code. The
coordinator owns the installation lock, Qt child, retained maintenance assets and
final state commit. Losing the front end before the apply acknowledgment cancels
preparation; after acknowledgment, the coordinator continues through inventory
verification and state persistence. This adds no public executable or installed
runtime. Verification, planning and cache cleanup still run in the front end.
Coordinator termination or power loss can still interrupt bookkeeping: the durable
operation record and repair path described below remain unimplemented.

Before mutation, persist a bounded operation record and stage the information
needed to finish bookkeeping. Bind it to the installation, bootstrap scope, exact
approved plan, before/after inventories and package records, authenticated source
identities, and retained application/worker versions. Reserve space for this state
before starting Qt. Keep the original offline registry identity across an online
update. Journal writes must survive process exit, and corrupt/truncated records
must fail closed.

The operation record is local bookkeeping, not a new package-signing authority.
It must not authorize arbitrary paths, changed package bytes, rollback of TUF
history, expired online metadata, or an unreviewed newer plan. Recovery that needs
another package mutation requires authenticated inputs and a new explicit review.
Finalizing an already completed operation must not fetch newer packages.

## Coordinator implementation constraints

Launch the coordinator through the retained/public application so it owns a fresh
private extraction. Starting it directly from the GUI's extracted directory would
let the GUI's launcher delete libraries/resources that the coordinator still
needs. The launcher must wait for its coordinator child before removing that
extraction. This preserves single-application delivery and avoids trusting an
unverified persistent executable cache.

Use a bounded, versioned, current-user IPC channel for the operation request,
progress, result and cancellation. Do not put proxy passwords in arguments,
journals or log frames. Preserve lazy network initialization: reading credentials,
settings or a missing additional CA file merely to launch an offline operation
would regress retained offline maintenance. A configured in-memory session must
be transferred without silently replacing it with different on-disk settings.

Make the apply handoff explicit. During preparation, disconnection or cancellation
must stop before mutation. Before Qt starts, the coordinator requests permission
to cross the apply boundary; the front end atomically checks cancellation, disables
further cancellation, and acknowledges the already reviewed operation. An absent
acknowledgment must not start Qt. Once acknowledged, front-end loss must not stop
Qt, inventory verification or state persistence. Acknowledgment conveys the user's
existing consent; the coordinator still verifies the approved plan and licenses.
It cannot accept a replacement plan merely because the channel is authenticated.

Treat output delivery separately from operation success. A closed reader, failed
progress callback or full logging channel must not stop draining Qt's pipes or
release the installation lease before Qt exits. Keep progress queues bounded;
diagnostics may be truncated with an explicit notice, but result/journal writes
must not silently disappear. The launcher now drains child output after a
destination write failure and reports output-delivery failure after the child exits. This prevents a full redirected
log file from stalling the child. It returns a nonzero delivery status without
claiming that package mutation failed. The coordinator has a separate bounded protocol described below. Independent
result persistence remains required; launcher output is not durable completion evidence.

A local diagnostic using the previous launcher completed 4 MiB with both a normal
reader and a closed reader. Redirecting to Linux `/dev/full` reproduced a stall:
the child could not complete its output and exited only when the test deadline
terminated it. Do not generalize the closed-reader success to every output error.
A packaged Linux offline install with a full log destination also completes,
verifies its payload, retains the updated manager and successfully uninstalls
through that retained manager with networking disabled (application SHA-256
`26e8e8b657d6612fc9d96d81371d7dbea4f0227bd626cf5d4873654694e1fa84`).
The [focused launcher matrix](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46353002091)
passes on Windows, Linux and both macOS architectures at `1708d74`: six checks per
target, plus two real full-device checks on Linux. It uses the production NativeAOT
launcher with a synthetic child. It is separate from the full client matrix for
the preceding worker-lease checkpoint.

The private coordinator and apply handshake are implemented. The public launcher
starts a detached copy with a fresh extraction; its inherited input carries only a
random pipe name and one-time 256-bit secret. A current-user asynchronous named
pipe must return that secret before receiving the operation or session credentials.
The request also binds the compiled trust bootstrap. Unix endpoints use a short
absolute `/tmp/wpilib-op-<random>` path, avoiding the domain-socket path limit under
macOS's long per-user temporary directories without changing other staging paths.
The pinned [.NET implementation](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.IO.Pipes/src/System/IO/Pipes/PipeStream.Unix.cs)
supports absolute socket paths for this purpose. This protects the handoff
within the current user's session; it is not a boundary against a compromised user
account. No listening TCP port, persistent service or executable cache is added.

Length-prefixed JSON frames bound requests to 2 MiB, control messages to 1 KiB and
responses to twice the 64 MiB installed-state limit. A 64-message output queue,
8 KiB log messages, explicit truncation notices and a 15-second write deadline
prevent a stalled display from blocking an acknowledged operation. Critical apply
messages require a frontend acknowledgment; dropped logs cannot authorize Qt.
Errors retain allowlisted exception categories for existing retry/TLS guidance.

Network handoff is memory-only. It preserves a configured session's public CA
certificates and proxy credentials, removes proxy-password variables from the
coordinator environment and does not log the handoff. An uninitialized session
remains lazy, so invalid or missing online settings do not block offline work.

Core contracts exercise framing, peer proof, cancellation, disconnection on both
sides of apply acknowledgment, failed callbacks, slow readers and network handoff.
Subprocess tests terminate their actual frontend child before and after apply,
checking cancellation or lease ownership and completion respectively. Their
operation delegate is synthetic; they do not establish recovery from interrupted
Qt extraction. The managed GUI install/upgrade/uninstall checks pass locally. The packaged Linux
checkpoint passes 45 offline, 69 online and 11 school TLS-inspection checks,
including retained maintenance, offline-to-online upgrades and authenticated proxy
credential isolation (application SHA-256
`953208f9a772fe2fbe18508ae45b90a1a25111c0c8da630814283b1144797542`).
The subsequent request-validation and Unix endpoint fixes pass focused contracts
and a new packaged Linux check with networking disabled. That executable rejects
`--operation` on a mutating command before creating the installation, completes an
install with stderr directed to `/dev/full`, verifies the installed payload and
uninstalls through its retained manager (application SHA-256
`e2813426ca8bae8c32b8cd4070d940390196fc7848ce1374e3005176e21821da`).
Native acceptance of the coordinator checkpoint passes on all four targets:

| Target | Source revision | Passing CI evidence |
| --- | --- | --- |
| Linux x64 | `c862a5f` | [Native Linux job](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46358988257/job/141649702130) |
| Windows x64 | `d965c80` | [Windows run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46360420576) |
| macOS ARM64 | `d965c80` | [macOS ARM run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46360330520) |
| macOS Intel | `d965c80` | [macOS Intel run](https://github.com/PeterJohnson/wpilib-installer/actions/runs/46360334009) |

Each target passes the core contracts, three actual Qt ownership checks, 45 offline,
69 online, 11 school TLS-inspection, 18/12 offline/online sidecar and 39 trust checks.
The online suite includes same-window retry through 1,030 root rotations. The
application hashes agree across each target's lifecycle reports. `d965c80` changes
the macOS test isolation and documentation; application code is unchanged from
`c862a5f`. The Linux job completed successfully before the remaining superseded
jobs in its containing run were canceled.

macOS offline acceptance now permits only coordinator Unix socket paths while
denying IP networking. A preflight and each isolated worker verify permitted
IPC and denied IPv4/IPv6 TCP/UDP operations. The first packaged macOS attempt
exposed the old harness's blanket denial of Unix sockets; it did not establish a
package failure. This policy is test tooling, not part of the shipped application.
The durable operation record, independent completion evidence and repair UI remain
unimplemented. Preserve the existing cancellation, retry, network privacy and
retained-maintenance checks while adding those recovery paths.

## Recovery classification

On restart, first establish that no coordinator or Qt worker can still mutate the
installation. A PID alone is insufficient because it can be reused. Define and
test lock handoff, worker ownership and abrupt coordinator death before enabling
any repair action.

Then distinguish these outcomes:

- **No mutation began:** discard only staged manager-owned bookkeeping, after
  confirming the original installation remains intact.
- **Qt completed and durable completion evidence is valid:** verify inventory,
  affected payload records and maintenance data, then finish the staged manager
  commit. A matching inventory alone is insufficient.
- **Qt rolled back:** verify the actual original files and maintenance state before
  discarding the pending operation. Preserve modifications users made to installed
  files; package manifest hashes do not describe such pre-operation changes.
- **Partial, ambiguous or externally changed installation:** preserve evidence and
  user files, block normal mutation, and show an explicit repair/reinstall plan.
  Do not silently bless the current inventory or delete the installation tree.

Expose a short recovery status, the affected installation and operation, useful
next actions, and detailed diagnostics. Returning to maintenance must work without
the original installer/media when the necessary authenticated assets are retained.
Missing assets must produce a specific request for compatible media or connectivity.

## Acceptance required before release

Inject termination before Qt starts, during extraction/removal, after Qt inventory
writes, after worker exit, and during maintenance/state persistence. Also exercise
closed output consumers, front-end disconnection before/during mutation, worker
nonzero exit, failed rollback, disk exhaustion during mutation and commit, reboot,
concurrent launch, stale process identity, malformed records, modified user
files, and Windows replacement/reboot behavior. Repeat relevant scenarios for
fresh installation, upgrade, package removal and uninstall on all native targets.
Verify both the recovered files and the next offline/online maintenance operation;
a readable journal or successful relaunch alone does not satisfy the gate.
