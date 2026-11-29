# Installed C#/Avalonia application

The selected client is one NativeAOT executable (one `.app` on macOS), containing the GUI/JSON CLI, public trust bootstrap, native libraries and private Qt installation engine. End users do not install .NET or Python. Build from the repository root with `tools/build_client.py`; see [CONTRIBUTING](../CONTRIBUTING.md).

- `launcher/`: public application; extracts compiled private assets into a fresh per-run directory, forwards arguments/results, and identifies the retained public executable.
- `app/`: Avalonia UI and JSON CLI entry point; both invoke the same background operation layer. Native Wayland is selected when `WAYLAND_DISPLAY` exists; otherwise platform detection selects X11, Cocoa or Win32.
- `core/Installation.cs`: package operations, installed state, locks, worker execution and retained maintenance application.
- `core/Bundle.cs`, `Files.cs`: bundle verification, safe extraction, inventory, ownership and dependency planning.
- `core/OnlinePackages.cs`: authenticated registry/publisher selection, compatibility and bounded payload downloads.
- `core/CatalogStore.cs`, `Online.cs`, `TrustHistory.cs`: current-clock TUF verification, signed rollback checkpoints, historical proof authentication, resumable roots and verified caches.
- `core/ExternalAssets.cs`: authenticated direct upstream archives, offline sidecar imports and prerequisites.
- `core/Archive.cs`: independent indefinite archival authority; never bypasses online expiry.

`Tuf` 1.1.1 verifies online metadata and root thresholds. Historical cache proofs are authenticated from the original pin through the library's public threshold verifier, solely to establish rollback history; obtaining a usable view still requires a new current-clock `TufClient` verification. No cached root becomes an independent trust anchor.

Commands: `verify`, `check-updates`, `list`, `install`, `update`, `remove`, `uninstall`; source selection: `--bundle ZIP`, `--online`, `--cached`, or the last installed source. Use repeated `--package ID` or an install `--profile NAME`. Mutations require `--accept-licenses`. `uninstall` removes every package from installed records without contacting repositories, preserving user files, the manager and caches; this supports later reinstall. A complete manager/cache removal command remains future work.

For packages with separately supplied upstream archives, add repeated `--asset PATH`
arguments or use **Additional upstream downloads** in the GUI. The archive must
match the signed size and SHA-256; browser-renamed files are accepted by content.
Offline operations use only supplied files or the retained verified cache. Online
operations use the approved direct URL and reject redirects. Package catalogs
include `external_downloads`; plans include `archive_prerequisites` with each
required file's availability. A missing/corrupt prerequisite disables Apply in the
GUI, and CLI installation rejects it before invoking Qt. Removing packages does
not require their archives.

`--command plan --operation install|update|remove|uninstall` authenticates source metadata and returns the exact proposed package changes without running Qt or creating an installation. Install/update plans include dependency closure, before/after versions and known selected payload bytes (not a temporary-space estimate). Uninstall planning uses installed records and works without repositories. Metadata/cache verification can still update authenticated trust checkpoints. Offline previews do not extract payloads; Apply verifies the selected archives before Qt runs, while `verify` checks all embedded repository files.

Pass the returned `plan_id` as `--expected-plan ID` on the matching modifying command to reject a changed installation, catalog or selection before running the worker. License acceptance remains separate. The GUI displays these changes in a review window before applying them. Cancel leaves packages untouched, and approval is bound to the displayed plan. Inline license content and the remaining UX gate items are still in progress.

Running a separately downloaded manager with `--root EXISTING_ROOT` does not automatically replace the retained manager until a successful modifying operation. The bootstrap's scope/archival key must match; arbitrary test binaries are not interchangeable.

See [architecture](../docs/architecture.md), [acceptance and limitations](../docs/client.md), and [release gates](../docs/production-readiness.md).
