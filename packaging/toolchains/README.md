# Systemcore toolchain packaging

The Systemcore cross-compiler component remains in development. There is no
publishable toolchain specification or enabled production component yet. The
normalizer in `installer_tooling.toolchain_notices` prepares one required input:
the locked Systemcore OS notice aggregate. The compiler recipe must also account
for host-toolchain notices and the exact compiler/sysroot payload.

## Pinned OS notices

`systemcore-notices.json` pins the upstream release-10 `LICENSES.txt` by its
published SHA-256 and length. The aggregate covers the OS, including software
that is absent from the curated sysroot. Its package list is not a claim about
which binaries the installer ships.

```sh
python -m installer_tooling.toolchain_notices \
  --output build/systemcore-notices --cache build/upstream-cache
```

Use `--source /path/to/LICENSES.txt --offline` for a predownloaded file, or
`--offline` with a populated verified cache. The compiler recipe can use this fragment for either legacy or producer
toolchain inputs; no installed-client runtime is involved.

The output owns `systemcore/share/licenses/systemcore/`. It preserves the
original aggregate byte-for-byte, writes each distinct notice text once, and
records every package/version/source association in `index.json`. Review copies trim outer blank space and add a final newline. The normalizer
returns each distinct review text once to its caller; all package associations
remain in the index.
Dashed prose headings inside notices are preserved. Unknown versions or source
URLs remain explicitly unknown. The existing client limits on individual text,
combined text size and document count are enforced.

The source explicitly marks notices for `linux-headers`, `llcodeserver` and
`quiccomm` unavailable. This list is locked and any change fails normalization.
The compiler recipe must determine which apply to its actual payload and supply
missing applicable texts from pinned sources. Producing this notice fragment
does not resolve those omissions, establish complete redistribution compliance,
or authorize publishing a compiler component. It emits no publisher `spec.json`.
