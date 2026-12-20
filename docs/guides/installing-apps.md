# Installing the otomo apps

How to install the app packages of a release (spec 21 §6.7, D45, D46), and what you see when a package is not signed
with the project's own keys. The release notes link here. The desktop apps run their own otomo server; the mobile apps
connect to a server you run elsewhere (see the deployment guides, starting with
[deploy-tailscale.md](deploy-tailscale.md)).

## 1. Check the download

Every release lists the SHA-256 of each file in `SHA256SUMS`. Download it next to the package and run:

```bash
sha256sum -c SHA256SUMS --ignore-missing
```

The line for your file must say `OK`. Do this especially for packages that are not signed (Linux, and builds without
release signing), because then the checksum is the only check that the file is the one the release built.

## 2. Linux (AppImage)

`otomo-<version>-x86_64.AppImage` (or `-aarch64`). One file that contains the app and its server. It is not signed;
check its SHA-256 (§1).

**What the system needs.** GTK 4.12 or later, WebKitGTK 6.0, libsecret, ICU, OpenSSL and FUSE 3 (`fusermount3`), which
current desktop distributions have; on Debian and Ubuntu the packages are `libgtk-4-1`, `libwebkitgtk-6.0-4`,
`libsecret-1-0` and `fuse3`. To add a remote server (pairing), a Secret Service must run (GNOME Keyring, KeePassXC or
KWallet with its Secret Service); without one the app works with its own server only (D41).

**Start it.**

```bash
chmod +x otomo-*.AppImage
```
```bash
./otomo-0.1.0-x86_64.AppImage
```

Without FUSE, `./otomo-0.1.0-x86_64.AppImage --appimage-extract-and-run` works too. The app keeps its data in
`~/.local/share/otomo` (or `$XDG_DATA_HOME/otomo`); replacing the AppImage with a newer one keeps it.

**Updates.** The AppImage updates itself (spec 24): it looks for a new release a minute after it starts and every 6
hours, downloads it in the background, and Settings → This device → Updates (and a banner) then offers **Restart to
update**. The click stops the app and its server, replaces the AppImage file with the new one under the same name, and
starts it again. Keep the file in a folder you can write to (such as `~/.local/bin` or `~/Applications`); otherwise the
updater asks for an administrator password through `pkexec`. Turn off "Check for and download updates automatically" to
make the app contact GitHub only when you press "Check for updates". The download waits in
`/var/tmp/velopack/io.otomo.app` until the restart.

**Menu entry, `otomo://` links and notifications.** The app never registers itself (D42). An AppImage integration tool
(Gear Lever, AppImageLauncher) adds the menu entry and the `otomo://` handler when you integrate the file. By hand, with
the AppImage in `~/.local/bin/otomo.AppImage`:

```bash
cd "$(mktemp -d)" && ~/.local/bin/otomo.AppImage --appimage-extract 'io.otomo.app.*'
```
```bash
mkdir -p ~/.local/share/applications ~/.local/share/icons/hicolor/scalable/apps && sed "s|^Exec=.*|Exec=$HOME/.local/bin/otomo.AppImage %u|" squashfs-root/io.otomo.app.desktop > ~/.local/share/applications/io.otomo.app.desktop && cp squashfs-root/io.otomo.app.svg ~/.local/share/icons/hicolor/scalable/apps/
```
```bash
update-desktop-database ~/.local/share/applications
```

Without the entry, pairing links from the browser do not reach the app and notifications show a generic icon.

## 3. Android (APK)

The first releases have no Android app (D78): it comes back with a Google Play testing track. Until then a release
lists no APK, and the files below appear only in releases built with `RELEASE_ANDROID` set.

- `otomo-<version>-android.apk`: signed with the project's release key. Updates install over it.
- `otomo-<version>-android-debugkey.apk`: built without the release key, signed with the build machine's debug key.
  It installs and works the same, but a build signed with another key cannot replace it: Android then refuses the
  update, and you have to uninstall first, which removes the paired servers (pair again afterwards).

To install: open the file on the phone, and allow the app you opened it with (browser, file manager) to install
unknown apps when Android asks. Google Play Protect may warn that the developer is unknown; "Install anyway" goes on.
Android 7.0 or later on an arm64 phone or an x86_64 emulator or Chromebook. The `.aab` file of a release is for Google
Play and does not install directly.

## 4. Server binaries (bare metal)

`otomo-server-<version>-<runtime>.tar.gz` (`linux-x64`, `linux-arm64`, `osx-arm64`) or `.zip` (`win-x64`): the
self-contained server for running otomo without Docker or a desktop app. It needs no .NET installation. Unpack it and
start `otomo-server` (`otomo-server.exe`) from its folder:

```bash
tar -xzf otomo-server-0.1.0-linux-x64.tar.gz && cd otomo-server-0.1.0-linux-x64 && ./otomo-server
```

It listens on `127.0.0.1:5280` by default and serves the web UI from the `wwwroot/` folder beside it (D53). To run it
as a service, see [deploy-bare-metal.md](deploy-bare-metal.md) (systemd, `otomo-server install-service`), and for HTTPS
[deploy-tailscale.md](deploy-tailscale.md) or [deploy-caddy.md](deploy-caddy.md). On macOS the binary is ad-hoc signed only: a download from a browser is quarantined, and macOS refuses to run it
until you remove that flag from the unpacked folder (`xattr -dr com.apple.quarantine otomo-server-0.1.0-osx-arm64`).
The SBOM of each archive (`.spdx.json`) lists the packages it contains.

## 5. Windows, macOS and iOS apps

The Windows and macOS packages are built and checked in CI but not yet part of a release, and nobody has installed
them on a real PC or Mac yet (spec 21 §9.1). What to expect:

- **Windows installer** (`otomo-<version>-windows-x64-setup.exe`): installs for your user into
  `%LOCALAPPDATA%\io.otomo.app`, with a Start menu entry, and uninstalls from Settings → Apps. Without the project's
  certificate, SmartScreen says "Windows protected your PC"; "More info" → "Run anyway" starts it. Needs the WebView2
  runtime, which Windows 11 has.
- **Windows zip** (`otomo-<version>-windows-x64.zip`): the same app, portable. Unpack it anywhere and start
  `Otomo.App.exe` in its folder (the app itself is in `current\`). Each start registers `otomo://` links for your user,
  pointing at that copy.
- **Windows MSIX**: `otomo-<version>-windows-x64.msix` is signed and installs by double-click. Without the certificate
  the release has `otomo-<version>-windows-x64-unsigned.msix` instead, which only
  `Add-AppxPackage -AllowUnsigned <file>` in PowerShell installs. The packaged app keeps its own data, apart from the zip's.
- **macOS** (`otomo-<version>-macos-arm64.zip`, or `…-adhoc.zip` without Developer ID signing and notarization): unzip
  it and move `otomo.app` to Applications. The ad-hoc app makes macOS say it cannot check the app for malicious software;
  System Settings → Privacy & Security → "Open Anyway" starts it once, after which it opens normally.
- **iOS**: only through TestFlight, and only when the project has an Apple developer account.

**Updates** (spec 24). The installed and the portable Windows app and the Developer ID macOS app update themselves the
way the AppImage does (§2): **Restart to update** in Settings → This device → Updates installs the downloaded release
and starts it again. The MSIX is updated by Windows, not by the app, and the ad-hoc macOS app cannot update itself: the
Updates card then offers "Download the new version". Android updates by installing the new APK over the old one (§3).
