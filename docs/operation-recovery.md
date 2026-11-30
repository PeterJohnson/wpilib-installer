# Interrupted-operation recovery

Status: implementation work remains. This design scopes the recovery required by
both the Installation behavior and Client UX release gates. It does not describe
an available repair command.

## Current failure boundary

The manager holds its installation lock while invoking Qt. It checks the resulting
inventory, retains maintenance assets, and then atomically writes manager state.
If the manager exits between those steps, Qt and manager state can disagree. The
current client rejects that mismatch; it cannot yet recover it. A fresh operation
can also lose its manager lock while its Qt child is still running.

Package versions alone cannot prove that Qt finished. Qt 4.11.0 writes component
inventory during installation and commits maintenance-tool data separately; its
normal exception path can undo operations in the current session. That is not a
power-loss recovery guarantee. See the pinned [Qt implementation](https://github.com/qtproject/installer-framework/blob/4.11.0/src/libs/installer/packagemanagercore_p.cpp)
and [rollback API](https://doc.qt.io/qtinstallerframework/qinstaller-packagemanagercore.html#rollBackInstallation).

## Proposed execution boundary

Run mutation in a private coordinator process using the same shipped application
and core code. The coordinator owns the installation lock, Qt child, retained
maintenance assets, and final state commit. Closing or losing the GUI must not
release that lock or terminate progress processing in a way that abandons Qt.
Disconnected progress/log pipes must not turn an otherwise successful operation
into a failed installation. This adds no public executable or installed runtime.
The CLI must use the same coordination and recovery rules.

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
