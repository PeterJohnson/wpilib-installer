# Package catalog development and producer CI

Implement the [approved component catalog, dependencies, and profiles](package-catalog-review.md) within the [first-release scope and fixed roots](production-readiness.md#first-release-milestone), agreed on 2026-11-30. Its [JSON companion](package-catalog-draft.json) is non-deployable design data. Component boundaries, publisher ownership and workload defaults are approved; symbolic constraints still require concrete release-specific versions and ABI acceptance. The first release covers the current WPILibInstaller-Avalonia Java/C++ workloads, editor, tools, training support and documentation, including existing Python API docs. RobotPy workloads and Python editor support are deferred.

Build the catalog in parallel with the eventual producer integrations. During development, create real packages from the last released legacy installer and/or its published Maven and upstream artifacts. Do not require every producer to change its CI, or rebuild every project from source, before testing the new installer. In parallel, develop the shared packaging scripts and GitHub Actions interfaces that the respective repositories will invoke after their normal release builds.

Systemcore is the only robot-controller target for this catalog; roboRIO support is out of scope. Legacy releases are sources for compatible inputs, not a requirement to preserve every retired controller payload. Exclude roboRIO-specific toolchains, libraries and deployment runtimes, and obtain missing Systemcore artifacts from locked Maven/upstream or producer outputs. Romi/XRP training packages remain separately selectable and are included in the first-release component scope.

The first implemented SDK slice is the [real Java/Systemcore package set](../packaging/sdk/README.md), with a pinned legacy importer, shared producer-output recipe, packaging action, and offline functional/lifecycle checks. The [five native WPILib tools](../packaging/native-tools/README.md) now have locked legacy/producer recipes and explicit complete-core publisher composition. The [Systemcore compiler recipe](../packaging/toolchains/README.md) now shares a portable normalization path across pinned OpenSDK and legacy archives on all four targets. Its versioned Linux debugger repair and the C++ library recipe are integrated into the native SDK acceptance workflow; production activation requires that expanded matrix to pass. Dashboard importers and the reusable publisher workflow also exist. The remaining first-release catalog, direct Maven download adapter and integration remain implementation work; RobotPy workloads are deferred; synthetic demo fixtures are not production packages.

## One package definition, multiple input sources

Each component should have one reviewed definition for its stable ID, publisher, target, installed paths, dependencies, version mapping, licenses, and installation/removal operations. Source adapters obtain and normalize the inputs; the common recipe produces the package. Switching from imported release artifacts to producer build outputs must not change the component identity or installation contract.

```text
Pinned legacy release contents ─┐
Pinned Maven/upstream artifacts ├─> common component recipe ─> spec.json + payloads
Producer CI build outputs ──────┘                            └─> release.tar
                                                                  │
                                                   independent publisher workflow
                                                                  │
                                                    TUF repository / offline bundle
```

The common output is the existing publisher input contract: `spec.json`, relative payload directories, and a tar handoff preserving executable modes and contained links. Recipes also record source provenance and any transformations. The same package validation, publication tooling, client, and offline assembler consume either source. Maven remains a packaging input; users download larger combined installer packages, not individual Maven artifacts.

Do not create temporary public component IDs for imported packages. Development repositories use separate trust and publication destinations; the approved component IDs are the intended final ones. Existing synthetic fixture IDs do not, by themselves, establish compatibility or a migration promise for installed development builds.

## Development inputs

The selected test baseline is the released **`v2027.0.0-alpha-8`**, not the unreleased `2027_beta1` configuration in the current source checkout. Reuse the existing alpha-8 locks and extend them for remaining first-release components, recording exact source revisions, platform asset URLs, lengths and SHA-256 digests. Preserve alpha-7 as the older input for existing alpha-7 → alpha-8 package-upgrade coverage through the new manager. Baseline updates must be explicit lock changes, not floating “latest” downloads. Audit differences between alpha-8 inputs and the approved current component inventory without silently switching to unreleased payloads.

Extract the released resource and artifact archives, without running the old installer to populate the packaging host. Audit the configuration and setup code at that exact legacy release tag; the current legacy checkout is useful for discovery but is not proof of a release's contents. Preserve upstream executable bytes, modes, contained symlinks, app signature metadata, licenses, and notices. Keep old installer executables and maintenance state out of the new payloads.

Where the release does not contain a required artifact, or a direct artifact is a better input, use pinned Maven/upstream downloads. The lock must include Maven repository URL, group/artifact/version, classifier, extension, and digest/length for every resolved artifact, including required POMs and parent/BOM metadata. Resolve the dependency closure from the chosen release's GradleRIO/build metadata and validate it offline; copying only top-level JARs is insufficient. Freeze snapshot content if unavoidable rather than resolving mutable snapshots during repeat builds. Record the precise dependency-resolution inputs and tool versions.

Download only the selected host platform's package set, plus platform-independent material and cross-compile target artifacts that those packages require. A Linux development installation can still need Systemcore-target libraries; filtering to the host classifier alone is incorrect. Use a verified download cache so repeat packaging can run without network access once inputs are present. Missing inputs must fail with their identities, not silently produce an incomplete package.

Do not blindly re-run the legacy installer's setup steps. Inventory them and assign each to a recipe transformation, an explicit reversible component operation, or future OS integration. Maven metadata generation, Gradle setup, VS Code settings/extensions, tool launchers, and shortcuts need this review. Generated metadata must have clear ownership, especially when multiple components share a Maven directory. User-edited configuration and project files are not disposable package payloads.

## Editor layout and activation contract

The pinned Linux alpha-7/alpha-8 legacy payloads contain the WPILib, C++, Java language,
Java debugger and Java dependency VSIX files. Their `installUtils/vscodeConfig.json`
identifies VS Code `1.134.0` as a separate download, including its platform lengths
and SHA-256 digests. The VSIX files alone are not the editor runtime. The two
releases share the editor and Java extensions, while the WPILib and C++ extensions
change. Preserve those independent version identities when constructing upgrade tests.

The pinned Linux editor's `resources/app/LICENSE.rtf` contains the same restriction
on sharing/publishing the product as Microsoft's [VS Code binary license](https://code.visualstudio.com/license)
(section 5). The source repository's MIT license is not the binary distribution's
license. Do not assume that the distribution publisher may rehost/repack this
archive or put it in a publicly hosted offline ZIP. A separately established
redistribution authorization would need to be recorded before doing so.

The development design should preserve direct acquisition from Microsoft's locked
URL. The browser download page can list the matching editor archive beside the
WPILib bundle, with its exact version, length and digest; users transfer both files
to the offline machine. Implement authenticated external-asset descriptors and a
local import path before advertising this as a complete editor installation.
The importer must verify the exact archive and preserve its license and notices;
a missing sidecar must produce an explicit prerequisite, never an unexpected
network fetch during offline installation. The shared protocol and native import
path are implemented below. The [managed editor recipe](../packaging/editor/README.md)
now locks the real Linux, Windows and universal macOS archives and emits identical
metadata-only packages from legacy configuration or producer archives. Its native
Qt gate covers initial installation and same-version maintenance; editor activation
and extension/SDK integration remain separate required work. Replacing Microsoft
VS Code with a source-derived editor is a separate compatibility decision, including
the licenses of its language extensions.

The shared publisher/composition path now supports an optional `data_archive` on a
package alongside its ordinary `payload` directory. The record contains `path`
(relative to `spec.json`), `prefix` (a literal install-relative directory), `size`,
and `sha256`. For example, an archive rooted at `VSCode-linux-x64/` with prefix
`editor` must exactly match a normalized payload rooted at
`editor/VSCode-linux-x64/`. ZIP and tar.gz inputs retain their original bytes.

Publication copies and hashes the input, safely extracts it for comparison with
all declared payload records, and rejects differences in names, content, executable
modes or contained symlinks. A generated Qt component script extracts the original
archive under the prefix; Qt owns installation, replacement and removal. After
`repogen`, publication checks that the archive digest and length still match.
Composition and `release.tar` preserve the archive and rewrite only its local
handoff path. Inputs requiring extended-attribute restoration are not supported by
this unchanged-archive mode yet; the existing normalized macOS recipes remain the
path for those packages. Native tests exercise both formats, version replacement,
obsolete-file removal, failed-publication preservation and uninstall.

The ordinary `data_archive` mode hosts the archive and includes it in offline
bundles. For a distribution that must be acquired directly, use the separate
**metadata-only external handoff**: `external_archive` contains `url`,
`download_name`, `prefix`, `size` and `sha256`; the package supplies exact
`file_records` instead of a local `payload` directory. Composition and `release.tar`
then contain metadata only, without an upstream binary or extracted payload.

The registry authority must approve the publisher's exact `external_origins`.
Sources use direct HTTPS URLs; redirects are rejected even to another approved
origin. Pin a stable final asset URL, not an expiring redirect. Explicit loopback
HTTP origins are supported for acceptance fixtures. The publisher downloads the
locked input privately and uses the same extraction/inventory check as ordinary
unchanged archives. Release schema 2 signs an `external_files` mapping from Qt
archive names to their direct URLs and browser names, with lengths/digests in the
ordinary signed file table. Only `DownloadableArchives` entries may be external.
The local publisher and both CI publication paths omit those archive bytes from
hosted output. Indexes, scripts and other metadata remain hosted and verified.

The Python reference adapter can acquire these archives explicitly online, import
local files with repeatable `run --asset PATH` arguments, and replay verified
cache entries offline without fetching. Offline bundle schema 4 binds the exact
`external_downloads` list to its signed publisher releases and pinned registry,
while omitting upstream archive bytes. Browser publication schema 2 lists direct
upstream links, filenames, lengths and SHA-256 values alongside the bundle ZIP.
Users transfer those intact files with the ZIP and installer. Only selected
packages require their sidecars; removal needs no archive. Local files are copied
into the private cache and verified before Qt runs.

The C# manager now supports release schema 2 and bundle schema 4, including
registry-approved direct downloads, repeated `--asset PATH` arguments, GUI archive
selection, prerequisite review and the shared verified cache. Missing media never
initiates an offline fetch; removal requires no original archive. Native client
acceptance covers isolated offline installation/upgrades, retained maintenance,
redirect rejection and offline-to-online updates on all four CI targets.

The automated publication gate acquires exact candidate and baseline sidecars into
private temporary storage before isolating the native worker. It verifies them
again inside isolation and imports them into independent empty caches for each
operation. Acceptance suite 3 binds all required archive hashes/lengths. Acquisition,
verification or installation failure preserves the last successful public bundle;
no upstream archive enters shared CI caches or uploaded artifacts. Do not enable
the editor recipe in the production registry until the real editor/layout checks
are complete. Older clients reject release schema 2 and bundle schema 4. No Microsoft
editor binary is rehosted by these changes.

The external-asset contract must bind each archive's repository filename, HTTPS
source, browser download name, length and SHA-256 to the authenticated publisher
manifest and authority-approved source policy. Only declared data archives may be
external; repository indexes, scripts and trust metadata remain ordinary verified
publisher files. Publication and offline assembly must omit external archive bytes
from hosted output while preserving the exact required identities. Offline clients
must verify local sidecars or retained cache entries before invoking Qt, and must
never turn missing local media into an implicit online fetch. Reject unsupported
manifest/bundle formats in older clients. Exercise wrong-file/corruption rejection,
selection of packages that need no sidecar, offline install and upgrade, and
maintenance after both the original bundle and sidecars are removed before enabling
this recipe in the catalog. Both reference-adapter and installed-client tests cover
these sidecar flows with synthetic upstream archives; they do not establish real
editor compatibility or redistribution rights.

The historical alpha-8 WPILib VSIX (`21f0f21418ffad867c763d6b3bf2ac299f9a4b7a8d41c18a9cafe324fdedeac4`),
from the locked [legacy SDK input](../packaging/wpilib-sdk-lock.json), computes a
fixed `2027_alpha7` SDK location in its bundled `extension/out/extension.js`:

- Windows: `%PUBLIC%/wpilib/2027_alpha7` (with `C:/Users/Public` as the fallback).
- Linux: `$XDG_DATA_HOME/wpilib/2027_alpha7` when that variable is absolute;
  otherwise `$HOME/.local/share/wpilib/2027_alpha7`.
- macOS: `$HOME/.wpilib/2027_alpha7`.

It does not expose an SDK-root preference in its extension configuration. The
installer's arbitrary-root CLI build checks therefore do not establish editor
compatibility. The production decision is now to preserve the current legacy
installer's [fixed roots](production-readiness.md#fixed-installation-roots), including
`$HOME/wpilib/<year-folder>` on macOS. Lock a matching extension/release and validate
its discovery, launch wrappers and settings at those roots. The old alpha-8 VSIX's
`.wpilib/2027_alpha7` expectation is historical evidence, not permission to change
the selected production root. If the selected extension needs a compatibility fix,
make it in an explicitly versioned integration. Do not redirect the user's home,
modify a bundled VSIX without a new package identity, or silently create a second
SDK installation to hide this mismatch.

Editor acceptance must activate the installed extensions and exercise project
creation and offline builds from the selected SDK, including a path with spaces,
SDK upgrades, and retained maintenance. Check the actual native extension servers
and first-run downloads, preserve editor/extension licenses, and keep generated
settings and user extensions separate from immutable package-owned files. Listing
installed extensions is a useful prerequisite, not the complete functional gate.

## Initial catalog work

The following are recipe families to implement, not a final list of component IDs. Keep independently updated components separate while making tightly coupled SDK closures explicit.

| Family | Development source | Eventual producer integration |
| --- | --- | --- |
| WPILib Java/C++ libraries, headers, native libraries, examples and documentation | Legacy release payloads and locked Maven closure matching its SDK/GradleRIO version | Release outputs from allwpilib and the relevant SDK producers, normalized by the same recipes |
| Gradle/GradleRIO offline support and vendor metadata | Legacy archives plus exact plugin, wrapper/distribution, dependency and vendor inputs | Producer build outputs or locked dependencies assembled by the owning release workflow |
| JDK and native toolchains | Legacy payloads or the exact upstream distributions named by its release configuration | A distribution-maintenance workflow using the same pinned upstream recipes; not every third-party dependency has a WPILib-controlled CI |
| VS Code and extensions | Legacy payloads where present, supplemented by pinned editor/VSIX assets | Extension producer CI plus a pinned editor-distribution recipe |
| WPILib desktop tools | Legacy or Maven release artifacts, including runtime dependencies | Respective tool/allwpilib release outputs |
| Elastic and AdvantageScope | Existing pinned official WPILib release adapters | Each project's release CI, preserving its independent repository and schedule |
| RobotPy | Pinned standalone Python and compatible wheel/runtime closure; do not assume it exists in the legacy installer | RobotPy's release workflows using the same Python/runtime recipes |

For shared files, choose one owner and declare dependencies instead of duplicating ownership across packages. Define version ordering and a packaging revision scheme before publishing: corrected or differently assembled content needs a new component version, even when the upstream version is unchanged. A higher repository revision alone does not make same-version replacement safe. Retain the original upstream version separately in provenance.

## Producer workflow interfaces

Develop small, versioned packaging actions/scripts alongside each importer. A producer should supply its already built, tested, and platform-signed outputs plus the recipe, target, version, and provenance. Packaging should not repeat the producer's build or require downloading the old monolithic installer. For dependencies not built in that repository, the recipe can continue consuming reviewed locked upstream inputs.

The packaging interface should:

1. Validate native architecture, required files, compatibility, licenses, signature metadata, and ownership using the common recipe.
2. Emit the existing `spec.json`/payload tree and `release.tar`, together with an inventory/provenance report; use native runners where signature verification requires them.
3. Run on PRs with disposable trust and no publication credentials. Package creation must be independently usable as a local script, so it can also drive import tests.
4. Hand the same-run artifact to the existing SHA-pinned [`publisher-release.yml`](../.github/workflows/publisher-release.yml) on authorized releases. Publication and renewal retain publisher-specific secrets, TUF roles, Artifactory/R2 behavior, and serialized index updates.

A publisher release currently supplies its complete current component set. A repository producing only part of a publisher's catalog must not replace the catalog with that subset. During integration, either compose that publisher's complete input in its owning workflow or give independently released components their own authorized publisher repository. Do not introduce multiple uncoordinated writers to one feed. Independent Elastic, AdvantageScope, and RobotPy publication remains the intended arrangement.

The first [SDK producer-facing action](../.github/actions/package-sdk/action.yml) is implemented for the locked Linux/Windows/macOS Java closures; additional recipes and producer integrations remain work. The reusable publication workflow is implemented today. See [CI signing and handoff](../deployment/ci-signing.md). Pin both the action/tooling and reusable workflow to reviewed immutable revisions when integrating them into producer repositories.

## Equivalence and acceptance

Equivalence means the same supported installed functionality and component contract, not necessarily byte-identical compressed archives. For inputs from the same upstream release, compare installed file inventories, hashes, modes, links, signature metadata, dependencies, and licenses between import and producer-output paths. Explicitly record allowed differences such as source provenance and regenerated metadata. Do not claim equivalence to a release by comparing only two newly generated inventories; use the locked upstream contents and expected layout as the reference.

For each recipe, add its import/build-output parity checks and native installation tests together. Test fresh installation, a real older-to-newer upgrade, removal and reinstallation from retained caches after deleting original media, and dependency-removal protection. Include an upgrade pair with removed/renamed files, or a separate targeted case if the real pair does not have them. Preserve package-owned/user-owned file boundaries.

SDK acceptance must also compile representative Java and C++ projects with networking disabled and no pre-existing user Gradle/Maven caches, using the installed toolchain and package closure. RobotPy needs equivalent offline Python import/build or tooling checks against its bundled runtime and wheels, with deployment assets validated for the selected Systemcore OS/architecture and Python ABI. Installation hashes alone do not establish a usable development environment. Physical-device deployment and application-specific integration remain separately identified coverage.

## Implementation order

1. Complete the released alpha-8 input locks and inventory its package contents and setup behavior per supported platform. Record missing externally downloaded inputs and differences from the approved current component scope explicitly.
2. Implement one real SDK recipe end to end with both a release-import adapter and a local producer-output adapter. Emit the current publisher handoff and establish offline functional acceptance.
3. Wrap that recipe in a producer-facing action/example workflow while expanding the rest of the catalog through the same pattern. Keep existing dashboards on their working real-package path.
4. Validate upgrades from imported packages to packages built from producer outputs in development feeds. Coordinate version allocation and activate each producer's publication independently when ready.
5. Retain the pinned import path for reproducible historical baselines and regression tests after routine publication moves into producer CI.

Importing legacy release payloads is separate from adopting an existing legacy installation. The first release requires the old installation at the same root to be removed first; detect it and stop without mutation, then allow fresh installation after removal. In-place legacy migration is outside the milestone. Normal new-manager upgrades, the approved fixed roots, OS integration and full uninstall remain lifecycle work in the [production-readiness plan](production-readiness.md#existing-same-root-installations).
