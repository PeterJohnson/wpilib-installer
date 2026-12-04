# Initial production provisioning

The repository is `wpilibsuite/wpilib-installer`. Main builds downloadable
development media. Only a pushed installer `v*` tag starts coordinated production
publication, and its name must equal the release composition. Manual coordinated
runs never publish. The current channel is explicitly `alpha`.

The existing organization secrets supply storage access and Apple signing:

- `ARTIFACTORY_CLI_SECRET` is the original JFrog CLI configuration export.
- `CLOUDFLARE_ENDPOINT`, `CLOUDFLARE_ACCESS_KEY_ID`, and
  `CLOUDFLARE_SECRET_ACCESS_KEY` are the existing R2 credentials.
- `APPLE_CERTIFICATE_DATA`, `APPLE_CERTIFICATE_PASSWORD`,
  `APPLE_KEYCHAIN_PASSWORD`, `APPLE_DEVELOPER_ID`,
  `APPLE_NOTARIZATION_API_KEY_BASE64`, `APPLE_NOTARIZATION_API_KEY_ID`, and
  `APPLE_NOTARIZATION_API_ISSUER_ID` retain the old installer's names.

Registry/bundle jobs accept their existing `REGISTRY_*` / `BUNDLE_*` scoped storage
secrets, falling back to the shared Cloudflare/JFrog names. Configure one credential
mechanism per storage service: scoped AWS keys or Cloudflare keys, and a direct
Artifactory token or the JFrog export. Credentials never select publication URLs;
the reviewed endpoint must match the credential handoff.

## Create persistent trust once

The old installer does not supply TUF, archival, or bundle signing keys. On a
trusted administration machine, install this checkout's tooling and run:

```sh
python -m pip install -e '.[ci]'
python -m installer_tooling.production_setup \
  --output /secure/location/wpilib-installer-initial-trust \
  --r2-endpoint https://YOUR_ACCOUNT.r2.cloudflarestorage.com \
  --staging-repository YOUR_EXISTING_INSTALLER_STAGING_REPOSITORY \
  --bundle-version 2027.0.8
```

Use a new output directory outside the checkout and back it up securely. The
command performs no uploads, changes no repository settings, and refuses to
replace an existing output. It uses the current release manifest/composition,
R2 bucket `wpilib1-enam` and Artifactory release repository `installer`, matching
the old installer's destinations. Supply the actual Cloudflare endpoint and a
**distinct existing Artifactory staging repository** with upload and promotion
permissions. The old installer's direct-upload credentials may need that additional
permission. The public download roots remain `https://packages.wpilib.org/installer/`
and `https://frcmaven.wpi.edu/installer/`.

The output has two trees:

- `public/`: reviewed bootstrap roots, approved registries, 36 publisher configs,
  four registry/bundle/manager configs each, and `deployment/production-release.json`.
  Copy this tree's contents into the checkout and commit after review.
- `private/`: 11 offline root keys plus 44 online/archive/bundle keys, with a
  `secrets.json` inventory mapping each online key to its environment and secret
  name. Keep this entire directory out of Git, caches and Actions artifacts.

Each publisher has independent archival and TUF roles. The registry, bundle signer,
and manager authority are independent; one publisher cannot authorize a manager.
An authority's keys are shared across its four target feeds, whose repository IDs
and scope validation remain distinct. Root keys expire after two years; retain them
offline for reviewed root rotation. Never upload root keys to Actions.

## Install keys and review configuration

Create these GitHub environments and configure their desired release protection:
`registry-authority`, `offline-bundles`, `client-release`, and one
`publisher-NAME` environment for each of the nine publishers in the composition.
Give this repository access to the existing organization storage/Apple secrets.
The new persistent keys belong in their environment from `private/secrets.json`.
For example, upload one key without putting its value in a command argument:

```sh
gh secret set TUF_TARGETS_KEY --repo wpilibsuite/wpilib-installer \
  --env publisher-core < /secure/location/wpilib-installer-initial-trust/private/publisher-core/targets.pem
```

The inventory provides the other exact names and paths. Registry keys are named
`REGISTRY_SIGNING_KEY` and `REGISTRY_TUF_{TARGETS,SNAPSHOT,TIMESTAMP}_KEY`;
manager keys are `MANAGER_TUF_{TARGETS,SNAPSHOT,TIMESTAMP}_KEY`; the bundle key is
`BUNDLE_SIGNING_KEY`. Publisher environments use `PUBLISHER_SIGNING_KEY` and
`TUF_{TARGETS,SNAPSHOT,TIMESTAMP}_KEY`. Do not copy one publisher's keys into another
environment. The workflows load environment keys inside their protected jobs.

Review `deployment/production-release.json` before tagging. Initial provisioning
sets `initialize: true` and manager sequence 1. Subsequent releases set initialize
false and advance the manager sequence/version and each publisher revision. The
manager configuration must agree with the production plan. The workflow supplies
the exact build commit at runtime; no self-referential SHA is committed. The
numeric macOS bundle version is explicit and separate from the display version.
The alpha-8 default is `2027.0.8`; review/advance it for later builds.

Validate the public configuration before committing it:

```sh
python - <<'PY'
from installer_tooling.production_release import plan
plan('.', 'deployment/production-release.json', 'packaging/release.json')
print('Production routes and trust configuration validated')
PY
```

This is configuration validation, not proof that storage permissions or Apple
signing work. First publication still needs real signing/notarization and native
acceptance. Windows Authenticode remains deferred. No release tag is created by
provisioning or by the validation command.

## Release order and artifacts

A coordinated tag performs these gates in order:

1. Build and accept the direct-producer catalog on all four platforms, alongside
   the selected package regression suites. Share the Linux debugger build.
2. Apply the reviewed signed registry to both endpoints.
3. Publish all accepted publisher handoffs with their environment-scoped keys.
4. Assemble a production-signed bundle from authenticated feeds, test the exact
   candidate and previous baseline, and publish identical bytes to both endpoints.
5. Build managers with the persistent production bootstrap. Sign/notarize/staple
   the macOS worker, private app and outer application, then test those exact final
   executables against the accepted production bundle on their native platforms.
6. After every manager passes, publish its archive, acceptance, provenance, SBOM
   and source snapshot through the independent manager authority to both endpoints.

Production manager jobs reuse the same-run bundle candidate and the small accepted
catalog artifact. They download Microsoft's editor privately for acceptance;
editor archives and installed test profiles are never uploaded as release artifacts.
A development-trust manager cannot be reused as a production manager: its embedded
bootstrap differs. Likewise, package-specific regression fixtures retain their own
matching manager builds when their trust differs.

The main manager/bundle artifacts remain clearly development-only. Production
manager artifacts are `production-manager-TARGET`. The production download pages
and immutable paths follow [the HTTP layout](http-layout.md).

## Renewal and interrupted publication

After all initial feeds exist, enable `REGISTRY_RENEWAL_ENABLED=true` and
`PUBLICATION_RENEWAL_ENABLED=true`. These schedules renew registry authorization
and publisher/manager TUF metadata daily, without rebuilding payloads. TUF
timestamps currently expire after two days; monitor failures promptly. Enable
`BUNDLE_ASSEMBLY_ENABLED=true` separately if independently released dashboards
should update production offline media on the periodic/package-published trigger.
Scheduled config discovery supports the checked-in deployment files; remove retired
configs or disable their schedule when retiring a feed.

Publication is not atomic across 36 publisher feeds. If a replica upload fails,
retain its publication artifact. Dispatch `publication-maintenance.yml` at the
**same commit/tag as the original run**, choose `operation=resume`, and provide
that run ID, its publication evidence artifact name and the exact configuration
path. The workflow validates the original repository, workflow, event, completed
status and commit before downloading evidence. The existing frozen-generation
verifier then checks the original destination and identical signed bytes; recovery
does not rebuild or re-sign. Artifact retention limits still apply.

Resume completes one interrupted destination; it does not skip failed release
gates or automatically replay completed publisher jobs. After partial multi-feed
publication, inspect every result and reconcile revisions before scheduling a new
release. Never reset revisions or clear publication evidence to force a retry.

## Workflow validation

Install the `ci` extra and run `python -m unittest tests.test_workflow_contracts tests.test_production_setup`. The workflow contracts check local calls, inputs,
release gate dependencies and artifact publication boundaries. Native acceptance
and protected production execution remain separate validation.

Actionlint 1.7.12 accepts the workflows with its outdated `queue` diagnostic excluded:
`actionlint -ignore 'unexpected key "queue" for "concurrency" section'`.
GitHub supports [`queue: max`](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency),
which preserves pending publication writers instead of replacing them. Keep that
queue policy with `cancel-in-progress: false`.
