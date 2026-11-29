# Avalonia accessibility patches

`source-lock.json` pins Avalonia 12.1.6, both source submodules, and an ordered list of
SHA-256-pinned patches. `secure-password.patch` adds `AutomationPeer.IsPassword()` with a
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

`wayland-accessibility.patch` connects native Wayland windows to the existing
AT-SPI server. One service tracks visible window roots, including windows opened
before its asynchronous connection completes. Hide and disposal unregister roots;
reopened dialogs must not leave stale or duplicate roots. Failed startup is logged
and can retry when accessibility is enabled. The X11 bridge is unchanged.

The external probe selects the display backend explicitly and removes `DISPLAY`
for Wayland, preventing an X11 fallback from satisfying the check. It covers
registration, editable fields, dialog actions, password privacy, cancellation and
reopening. It does not establish screen-reader speech, popup navigation, magnifier
coordinates or physical-keyboard behavior. Remove this patch only when a reviewed
upstream implementation passes the same native and clean-desktop checks.

`contrast-preference.patch` reads the optional Linux settings-portal `contrast`
key and propagates changes through `PlatformColorValues`. Missing or unknown
values preserve normal contrast. Windows contrast notifications also propagate
when a customized system palette changes without changing the WinRT theme/accent
summary, so the client can reread the actual system colors. The Linux behavior
follows the [portal settings specification](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.Settings.html).
These changes still require native cross-platform acceptance.

`accessible-names.patch` removes the Linux bridge's fallback from an empty
accessible name to the control's implementation class name. Orca otherwise
announces template containers such as `VisualLayerManager` and `StackPanel`
before the field label. Explicit names, labels, roles, children and actions remain
available; unnamed layout containers stay unnamed. The external Orca probe rejects
those internal class names and verifies focused labels and password privacy. This
is a small Linux-only correction, not a replacement for full reader/keyboard
acceptance. Remove it when a reviewed upstream version passes the same checks.

Prepare the source with:

```sh
python tools/bootstrap_avalonia.py
```

The command prints the source directory. It verifies the source commit and
submodule revisions, applies the hash-pinned patches in order, and selects the installer's
SDK from `client/global.json` while preserving other upstream build settings.
Preparation is atomic. The cache key covers the lock, all patches, SDK and preparation
tool; changed inputs receive a separate checkout. Cache reuse checks the source
revisions and tracked changes and rejects untracked source files. An edited cache
is never reset automatically. Build output ignored by upstream Git rules is
allowed. This is a local development cache, not an authenticated remote binary
cache or a substitute for the installer's TUF verification.

`tools/dev_ui.py` and `tools/build_client.py` consume these sources directly.
They first build the XAML compiler, then compile the desktop, Wayland and Fluent
projects with the application. Only the .NET 10 library target is built; the
installer targets .NET 11. Build outputs live under the caller's artifact directory,
so separate UI work directories do not overwrite each other's source assemblies.
The SDK/compiler/Git remain build dependencies and are never installed for users.
Direct app builds must supply the prepared source and XAML compiler paths; the
supported scripts handle this and reject an absent source path.

Native delivery includes all patches, source lock, build-input record, and Avalonia
and D-Bus licenses inside the private application. No independently downloaded
Avalonia platform binary is substituted for the patched source. On macOS the same
build generates the bridge header and builds the matching native dylib.

The external AT-SPI, UIA and AX probes require both the OS protected role and
password value privacy. Managed UI checks alone do not establish NativeAOT or OS
bridge correctness; run fresh native builds on all four supported targets after
changing these patches. Native-role checks do not replace screen-reader speech,
physical-keyboard and high-contrast acceptance.
