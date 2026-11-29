# Avalonia secure-password support

`source-lock.json` pins Avalonia 12.1.6, both source submodules, and the SHA-256 of
`secure-password.patch`. The patch adds `AutomationPeer.IsPassword()` with a
protected override, then maps it to Windows UIA `IsPassword`, Linux AT-SPI
`PasswordText`, and macOS `AXSecureTextField`. The default is false. The installer
must opt its always-masked password peer into the role; ordinary text fields keep
their existing behavior.

The macOS bridge uses a new optional COM interface queried by IID. It does not
change the layout of the existing automation-peer interface. The managed bridge
and native dylib must both come from this patched source when shipping the client.
The patch does not implement stock TextBox reveal-password transitions or replace
the installer's write-only value provider. A secure role alone does not prevent
password disclosure through value, text, events or template descendants.

This change addresses the capability tracked in
[Avalonia issue #22921](https://github.com/AvaloniaUI/Avalonia/issues/22921).
Keep it small and remove it when a reviewed upstream release supplies the same
behavior and passes the external OS accessibility acceptance checks. Avalonia's
MIT license is preserved in `LICENSE.txt`.

Prepare the source with:

```sh
python tools/bootstrap_avalonia.py
```

The command prints the source directory. It verifies the source commit and
submodule revisions, applies the hash-pinned patch, and selects the installer's
SDK from `client/global.json` while preserving other upstream build settings.
Preparation is atomic. The cache key covers the lock, patch, SDK and preparation
tool; changed inputs receive a separate checkout. Cache reuse checks the source
revisions and tracked changes and rejects untracked source files. An edited cache
is never reset automatically. Build output ignored by upstream Git rules is
allowed. This is a local development cache, not an authenticated remote binary
cache or a substitute for the installer's TUF verification.

The patch is currently prepared separately from the shipping package references.
An isolated managed client has passed Linux AT-SPI protected-role and value-privacy
checks. NativeAOT integration, Windows UIA and macOS AX checks against freshly
built patched applications remain required before enabling it in delivery builds.
