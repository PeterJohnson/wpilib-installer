# Authenticated manager delivery

Manager downloads use a separate `client_updates` TUF repository in the reviewed
registry bootstrap. Its repository ID and role keys must be independent of the
package registry. Package-publisher authority cannot authorize a new installer.
The public repository lives beneath the approved `installer/` endpoints, with
matching relative paths on R2 and Artifactory. This feed does not change the
approved package catalog or its archival authorization.

`client-publish.yml` is a protected reusable workflow. The trusted caller supplies
an immutable tooling SHA, a reviewed publication configuration, and a same-run
artifact containing:

- `manager-application.zip`, unchanged after platform signing and notarization;
- `assets/bootstrap.json`, `manager-provenance.json`, and `manager-sbom.cdx.json`;
- `assets/macos-signing.json` for macOS, recording accepted worker, private app and
  outer app notarization and the final ZIP hash;
- `acceptance.json`, with passing named native checks, target and exact public
  executable SHA-256, produced by the acceptance job for that delivered binary.

The configuration explicitly selects the release version, monotonically
increasing sequence, and reviewed build source SHA. The publisher verifies the
archive layout and executable, bootstrap equality, clean build identity, bound
provenance/SBOM hashes and exact native acceptance before signing discovery
metadata. Ad-hoc macOS builds are rejected. Windows metadata explicitly records
that Authenticode is deferred. Local provenance and a JSON acceptance report are
not independently trusted attestations: the protected caller must validate their
producing jobs and artifact provenance before invoking publication. These checks
do not waive source/license obligations or manual release approval.

Use the [replicated configuration example](manager-publications/linux-x64.json.example)
with actual reviewed deployment mappings. Provision independent
`MANAGER_TUF_TARGETS_KEY`, `MANAGER_TUF_SNAPSHOT_KEY` and
`MANAGER_TUF_TIMESTAMP_KEY` secrets in the `client-release` environment. Storage
uses the same S3/Cloudflare and Artifactory credentials and serialized-writer
contract as package publication. Initial publication requires `initialize: true`;
ordinary releases require a higher sequence and a distinct version. A rollback
must be a new reviewed sequence rather than replaying old metadata.

The publisher freezes the final ZIP, evidence and signed TUF generation once,
replicates the identical bytes, verifies both public copies, and advances discovery
only after immutable dependencies exist on both destinations. Upload interruption
retains `publication-generation/` for the shared `publication-resume.yml` workflow
under the same protected `client-release` environment and writer lock. Retry does
not rebuild or re-sign. `mode: renew` verifies all referenced origin artifacts and
refreshes TUF expiry without changing the release identity; the deployment owner
must schedule it before timestamp expiry.

Focused tests exercise real TUF signing and replicated publication with disposable
keys, exact hash binding, sequence rejection, renewal, changed acceptance,
unsafe ZIP entries and rejection of unsigned macOS release inputs. No production
keys or live endpoints were used. The client discovery/staging layer now verifies
the independent authority, scope/bootstrap binding, monotonic release identity,
platform-signing declaration, exact archive bytes and a fixed extraction layout.
Managed and Linux NativeAOT interoperation tests exercise real TUF signatures,
expiry, rollback rejection, changed downloads and cache re-verification using inert
fixture executables. These tests never execute a candidate and do not establish
platform signature or replacement acceptance. User-facing restart/handoff, atomic
replacement and recovery remain implementation work; this is not yet a working
self-update flow.
