# Native app testing

The manual checklist for the native apps (spec 21 §10), one run per platform. Run it on each head before a release and
after changes to the web host, the bridge, the embedded server manager or packaging. Record the date, the app and
platform versions and any failures in the pull request or the release notes.

Which web host each platform uses, and what the NA-01 spike found there, is in decision D37. Until the native apps exist
(NA-02 onwards), the items below say what to check; the commands and paths name the parts that NA-02 to NA-10 build.

## 1. Before you start

- A build of the app for the platform: an app package (NA-10: `scripts/package-linux.sh linux-x64` for the AppImage,
  `scripts/package-android.sh` for the APK, both into `artifacts/packages/`; installing them:
  [`installing-apps.md`](installing-apps.md)), a publish folder from `scripts/publish-desktop.sh <rid>` (NA-06:
  self-contained, with the server in `server/<rid>/`), or `dotnet build` of the head (debug builds find the server in
  `src/Otomo.Server.Host/bin/Debug`). Record which, with its version and version code (D46).
- A remote otomo server reachable over `https://` with a certificate the device trusts, and its owner account. For pairing
  tests, the server's Settings → Devices.
- For the embedded server (desktop): nothing else running on the app's data folder.
- A small text file and an image to upload.
- The web view's developer tools, to watch the console (CSP violations, errors):

| Platform | Developer tools |
|---|---|
| Linux | WebKit inspector: the app's debug build turns on `enable-developer-extras`; right-click → Inspect Element |
| Windows | WebView2: F12 or `edge://inspect` |
| macOS, iOS | Safari → Develop menu (`isInspectable` in debug builds) |
| Android | `chrome://inspect` with USB debugging |

## 2. Checklist for every platform

Mark each item, or write why it does not apply.

### 2.1 Start and web host

- [ ] The splash shows, then the SPA loads without errors in the console.
- [ ] `window.__OTOMO_NATIVE__` exists with the right `platform` and `version`, and `invoke` and `onDeepLink`.
- [ ] The page origin is the one D37 lists (bundled origin, or the server's origin in the fallback), and
      `isSecureContext` is `true`.
- [ ] No `securitypolicyviolation` and no "Refused to …" messages in the console while using the app.
- [ ] A link to another site in a chat message opens in the system browser; the app stays on its page.

### 2.2 Embedded server (Windows, macOS, Linux)

- [ ] On a machine without .NET installed, the published app (a package, or `scripts/publish-desktop.sh <rid>`) starts
      and runs its server from `server/<rid>/` (NA-06).
- [ ] First launch: the embedded server starts within 60 s, the owner is created automatically, the overview shows.
- [ ] The connection indicator shows "Connected" (SignalR over `ws://127.0.0.1:<port>`).
- [ ] Chat with an agent streams answers live.
- [ ] Kill the `otomo-server` process: the app restarts it, the SPA reconnects (NA-05).
- [ ] Kill it four times within 5 minutes: the error screen shows its last log lines, "Restart" and "Open data folder".
- [ ] "Open data folder" opens the app's data folder in the file manager (Explorer, Finder, the desktop's default).
- [ ] Quit the app: the server process ends within 30 s.
- [ ] With "Keep the server running when the app is closed": quit, the server keeps running; start again, the app
      reconnects to it.
- [ ] The token file `<appdata>/embedded.token` has mode 0600 (macOS, Linux) and changes on every launch.
- [ ] The embedded token appears in no log, not in the app's and not in the server's.

On Linux, `scripts/test-native-linux.sh` checks these items automatically, except the chat (spec 21 NA-05 §9.1): run it
before a release and after changes to the embedded server manager, and still go through the list by hand on a real
desktop once. `scripts/test-native-linux.sh --published artifacts/desktop/linux-x64` (or `--publish`) runs the same
checks against the Release publish with .NET hidden, plus the first item as far as one machine can show it (§4,
item 10). The keep-running setting is in Settings → This device (NA-11), stored in `<appdata>/desktop.json`.

### 2.3 Remote server and pairing

- [ ] Pair with a QR code (mobile, NA-07): Settings → Devices & pairing → "Pair a device" on the server (it asks for the
      password first), then "Scan QR code" on `/connect`: the app asks for the camera permission once, shows the camera
      with a hint and Cancel, and after the scan fills in the form. Cancel and the back button return to `/connect` with
      nothing filled in; with the permission denied nothing opens.
- [ ] Pair by typing the URL and code.
- [ ] An `http://` URL to a private address asks for confirmation and shows the warning; a public `http://` URL is refused.
- [ ] The connection indicator shows "Connected" over `wss://`.
- [ ] The device token is in the platform's secure storage, not in preferences or logs.
- [ ] Revoke the device on the server: the app returns to `/connect`.
- [ ] Switch between two profiles; each shows its own data.
- [ ] Desktop: switching to a remote server stops the embedded server (with keep-running on, it keeps running); "This
      computer" starts it again; the next launch opens the last active server.
- [ ] Remove a remote server: it disappears from `/connect`, the server lists the device as revoked, and the token is
      gone from the secure storage. "This computer" has no Remove.
- [ ] After a revocation, `/connect` names the server and offers "Pair again" with its URL and name filled in; pairing
      again keeps the profile.
- [ ] Reset the server (an empty data folder, D58): the app opens `/connect` as after a revocation, never `/setup`. Set the
      server up in a browser, then pair again from `/connect`: the profile is kept.
- [ ] Linux without a Secret Service (no gnome-keyring or similar running): adding a server says the device has no
      secure storage, and nothing is written to a file.

`scripts/test-native-linux.sh` checks most of this list on Linux without a desktop (§4, scenario 6): pairing by URL and
code against a second local server, `http://127.0.0.1` (loopback), switching, removing, revocation, a reset server and
the Secret Service. Still manual: the QR code, `https://` and `wss://` with a real certificate, a private `http://` address from
another device, and Android and iOS.

### 2.3a A desktop that other devices connect to (Windows, macOS, Linux; NA-11)

- [ ] Settings → This device shows "This computer's server" in the desktop apps only, with this computer's LAN and
      Tailscale addresses (LAN first). The browser and the phone apps do not show it.
- [ ] "Keep the server running when the app is closed": Save, quit, the server keeps running; the next launch
      reconnects. Turned off again, quitting stops it.
- [ ] "Allow other devices to connect" without a password asks for one first; after setting it (at least 8
      characters), Save restarts the server and the page comes back to Settings → This device, showing
      "Other devices can connect at http://<address>:5280".
- [ ] Windows and macOS: the first time, the system firewall asks whether otomo-server may accept incoming
      connections. Allow it for private networks only. On Linux a host firewall (ufw, firewalld) may block the port:
      the app changes no firewall rules.
- [ ] "Pair a device" shows a code with a countdown, the server address, the `otomo://pair` link and a QR code. The
      code works once and expires after 5 minutes; "New code" gives another.
- [ ] With another program on port 5280, the status says the port is in use, and the app keeps working on its own.
      Saving again after the port is free starts sharing.
- [ ] Turning sharing off: the phone can no longer connect, and the app keeps working.

**Android over the LAN (NA-11's criterion).** One desktop and one Android phone on the same Wi-Fi:

1. On the desktop: Settings → This device, set a password, turn on "Allow other devices to connect", choose the LAN
   address and Save. Allow the firewall prompt (Windows, macOS) for private networks.
2. From the phone's browser, open `http://<address>:5280/health/ready`: it must answer. If it does not, check the
   firewall, and that the Wi-Fi does not isolate clients (guest networks often do).
3. On the desktop: "Pair a device". On the phone, open the app's `/connect`, scan the QR code (or type the address and
   code), and confirm the `http://` warning. The app opens the desktop's overview with "Connected".
4. On the desktop, the phone is listed as a device (`GET /api/devices` until Settings has a devices page). An agent
   chat on the phone streams answers.
5. Turn sharing off on the desktop: the phone loses the connection. Turn it on again: it connects again without
   pairing (same address and port).
6. Repeat 3 with the Tailscale address when both devices are on a tailnet.

On Linux, `scripts/test-native-linux.sh` checks everything in this list except the firewall prompts, a real phone and
the camera. Its sharing phase runs in a private network namespace (§4, item 15).

### 2.4 Files

- [ ] Attach files in the composer (native picker, `PickAndUploadFiles`): single and multiple files upload and show as
      chips.
- [ ] Cancel the picker: nothing is attached and no error shows.
- [ ] Share a file of a chat (spec 21 NA-08, D42): the file itself is shared (the share sheet offers apps that take a
      file; on Linux a "Save a copy" dialog saves it where you choose). Cancelling shares nothing and shows no error.
- [ ] Share text or a link: the share sheet offers it (on Linux it is copied to the clipboard).
- [ ] Drag and drop and paste of an image still work where the platform supports them.
- [ ] Download an artifact; preview an HTML artifact (it renders in its sandboxed frame).

### 2.5 Notifications, badge and deep links

- [ ] With the app in the background, an approval request shows an OS notification with the app's name.
- [ ] With the app in front, the same event shows no OS notification (the inbox has it).
- [ ] Clicking it opens the app on the inbox or the thread, also when the app was in the background.
- [ ] A second notification for the same thread replaces the first instead of adding one.
- [ ] The badge shows the number of pending input requests (where the platform has a badge), and 0 on `/connect`.
- [ ] `otomo://open?route=/inbox` opens the app on the inbox, both when the app is running and when it is not.
- [ ] `otomo://open?route=//example.com` and `otomo://open?route=javascript:alert(1)` do nothing.
- [ ] `otomo://pair?url=…&code=…` (every platform) opens `/connect` with the server address, code and a name filled in;
      nothing is paired until you press Pair. A pairing link whose `url` is not an `http(s)` address does nothing.
- [ ] With no server connected, only pairing links are followed.

### 2.6 Lifecycle (mobile)

Resume (spec 21 NA-09, D44):

- [ ] Put the app in the background for 10 minutes, bring it back: it reconnects and shows fresh data (NA-09). To see
      "fresh", change something from another device while the app is away (send a message in an open chat, approve a
      request): the app shows it within seconds of coming back, without a reload and without pulling to refresh.
- [ ] Turn on airplane mode while the app is in the background for a few minutes, bring it back, turn airplane mode
      off: the connection indicator goes back to connected within seconds, not after 30.
- [ ] With the app in the background and a chat open in it, an event for that chat shows a notification (presence is
      cleared while the app is hidden).
- [ ] In the web view's developer tools (debug build), `document.visibilityState` is `hidden` while the app is in the
      background and `visible` after; note whether `visibilitychange` fired on this platform (the app's `onResume`
      covers it either way).

App lock (D43), in Settings → This device:

- [ ] The switch "Require device unlock to open otomo" asks for the device credential to turn on and to turn off;
      dismissing the prompt leaves it as it was and says so.
- [ ] On a device without a screen lock (or Android 9 and older) the switch is off and disabled, with the reason.
- [ ] With it on: a fresh start shows the lock screen and the device prompt before any content.
- [ ] Under 5 minutes in the background: no prompt on return. After 5 minutes or more: the lock screen and the prompt.
- [ ] Dismissing the prompt leaves the lock screen with an Unlock button; it does not prompt again by itself.
- [ ] While the app is in the background with the lock on, the app switcher shows the otomo cover, not the content.
- [ ] While locked, `otomo://open?route=/inbox` and a notification tap only bring the app forward; after unlocking
      the app opens the route.
- [ ] Remove the device's screen lock while the setting is on: the next start does not lock, and the switch is off.

### 2.7 Bridge contract page (debug builds)

The bridge contract page (D39, spec 21 NA-04) calls every `NativeBridge` method through `maui-bridge.ts` and the native
side and checks arguments, results and error codes. It exists only in debug builds of the heads.

- [ ] Open the web view's developer tools and run `location.assign('/_dev/bridge-contract/index.html')`. The summary
      says `PASS` and no row says `FAIL`; the console shows no CSP violation. Three checks are skipped: they show something
      outside the page.
- [ ] Open `/_dev/bridge-contract/index.html?sideEffects=1`: those checks run too (a notification, the share sheet, the
      browser on `https://example.com/`, the file picker when the app is connected, the QR scanner on mobile). Answer the
      dialogs; dismissing them also passes.
- [ ] In a release build, `/_dev/bridge-contract/index.html` is not found.

On Linux without a desktop (§4), the remote inspector navigates the page and reads `document.body.dataset.status`
(`pass` or `fail`) and the rows of `#results`.

## 3. Per platform

### 3.1 Linux (GTK4)

Requirements: GTK 4.12 or newer, WebKitGTK 6.0 (`libwebkitgtk-6.0`), a Secret Service provider (GNOME Keyring,
KeePassXC) and, for portal file dialogs and notifications, xdg-desktop-portal with a backend for the desktop.

- [ ] Record the versions: `pkg-config --modversion gtk4 webkitgtk-6.0` and the desktop (GNOME, KDE, Hyprland, …).
- [ ] The file chooser is the desktop's portal dialog where a portal runs (GNOME, KDE), otherwise GTK's own.
- [ ] Notifications show the app's name and icon, not "dotnet". They need a notification server (the desktop's, or
      mako, dunst, swaync on a bare compositor); without one nothing shows and nothing fails.
- [ ] The AppImage (D45) starts after `chmod +x` on a machine without .NET, and shows the icon in the window list and
      the dock where the desktop takes it from the desktop entry. Record whether the desktop runs AppImageLauncher, and
      try once with Gear Lever or AppImageLauncher integration and once by hand ([`installing-apps.md`](installing-apps.md) §2).
- [ ] The integrated desktop entry (`io.otomo.app.desktop`, with `Exec` pointing at the AppImage) registers
      `x-scheme-handler/otomo`: `xdg-mime query default x-scheme-handler/otomo` names it, and
      `xdg-open 'otomo://open?route=/inbox'` reaches the running app (the second process ends at once).
- [ ] "Keep the server running" (§2.2) with the AppImage: after quitting, `grep .mount_otomo /proc/mounts` still lists
      the first launch's mount while the server runs, and it is gone once the server stops.
- [ ] Sharing text or a link copies it to the clipboard; sharing a file opens "Save a copy".
- [ ] Starting the app a second time brings the running window forward instead of opening a second one.
- [ ] A sandboxed frame (an HTML artifact preview) sees `window.webkit.messageHandlers.otomo` (WebKitGTK offers it to
      every frame), but a call from it answers `forbidden` (bridge key, spec 21 §9.1).
- [ ] Run on both Wayland and X11 (`GDK_BACKEND=x11`) once per release.
- [ ] Minimize the window (where the desktop can) for a minute and bring it back; in the web inspector, note whether
      `document.visibilityState` was `hidden` meanwhile (NA-09: in the headless sway it never is, so the SPA's resume
      check does not run on Linux and SignalR's own reconnect brings the data back).

### 3.2 Windows

Requirements: Windows 10 1809 or newer, or Windows 11, with the WebView2 runtime (present on Windows 11).

- [ ] The MSIX installs (sideload) and the zip runs without installation.
- [ ] `otomo://` links are handled through protocol activation, also when the app is not running.
- [ ] Notifications appear in the Action Center and clicking one opens the route.

### 3.3 macOS (AppKit)

- [ ] The `.app` starts after unzipping (ad-hoc signed: right-click → Open the first time; signed and notarized builds
      start directly).
- [ ] `otomo://` links open the app (`CFBundleURLTypes`).
- [ ] Notifications ask for permission once; clicking one opens the route.
- [ ] The Dock badge shows the pending count.

### 3.4 Android

- [ ] The APK installs ([`installing-apps.md`](installing-apps.md) §3); note which one (`-android.apk`, release key,
      or `-android-debugkey.apk`) and that the launcher shows the icon and the name "otomo". On Android 13+, the app
      asks for the notification permission once, the next time it comes to the foreground after the first notification
      it could not show; that notification is only in the inbox (D59).
- [ ] With the release-signed APK: a newer release installs over it and keeps the paired servers.
- [ ] Scanning the pairing QR code works with the camera (ZXing.Net.Maui).
- [ ] `otomo://` links open the app (intent filter), from a browser and from another app.
- [ ] The back button navigates inside the SPA before it leaves the app.
- [ ] The app lock's prompt (§2.6) is the system's biometric sheet and offers the PIN, pattern or password too; on
      Android 10 it falls back to the device credential.
- [ ] A file picker with an accept list greys out the other files; Back returns no files.

On the emulator (spec 21 §9.1, "Android (NA-08, D59)"):
- Install a debug APK for `android-x64` that carries its assemblies:
  `dotnet build src/Otomo.App -f net11.0-android -r android-x64 -p:EmbedAssembliesIntoApk=true`, then
  `adb install -r src/Otomo.App/bin/Debug/net11.0-android/android-x64/io.otomo.app-Signed.apk`.
- Headless: `emulator -avd <name> -no-window -no-snapshot -gpu guest -audio none`. With emulator 37.3 the host GPU
  modes (`swiftshader_indirect`) crashed QEMU during boot on Linux; `-audio none` still gives the guest a microphone
  that records silence, enough for voice input with the Fake provider (spec 28 SP-09). `avdmanager` from the
  cmdline-tools could not read the `package.xml` that `InstallAndroidDependencies` writes; an AVD folder with a
  hand-written `config.ini` works.
- Reach a server on the host with `adb reverse tcp:<port> tcp:<port>` and pair with `http://127.0.0.1:<port>`.
  Emulator 37's network stack (netsim) did not reach the host's loopback through `10.0.2.2`.
- Debug builds' WebViews can be inspected: `adb forward tcp:<local port> localabstract:webview_devtools_remote_<pid>`
  gives the DevTools protocol for the app's process (`adb shell pidof io.otomo.app`).
- `adb shell am start -W -a android.intent.action.VIEW -d 'otomo://open?route=/inbox'` sends a link; with
  `am force-stop io.otomo.app` first it is a cold start.

### 3.5 iOS

- [ ] The TestFlight build installs.
- [ ] Scanning the pairing QR code works.
- [ ] `otomo://` links open the app (URL types).
- [ ] Notifications ask for permission once; the app icon badge shows the pending count.
- [ ] An `http://` private address works only after the confirmation (App Transport Security exception).
- [ ] The app lock (§2.6) asks for Face ID permission once with the app's reason (`NSFaceIDUsageDescription`), and
      offers the passcode when Face ID or Touch ID fails.

## 4. Testing the Linux app without a desktop

The NA-01 spike ran the GTK4 head on a headless Wayland compositor with its own D-Bus session, so nothing reached the
real desktop. The same setup suits automated tests on Linux (NA-05) and CI runners without a display.

1. A private session bus **without activatable services**. With the system's service folders, the bus starts
   xdg-desktop-portal and its backends, which inherit the outer display and open dialogs on the real desktop. A bus
   configuration with an empty `<servicedir>` and only `<allow ... />` policies avoids that; start it with
   `dbus-run-session --config-file=<file>` after unsetting `WAYLAND_DISPLAY`, `DISPLAY` and `DBUS_SESSION_BUS_ADDRESS`.
2. A headless compositor: `WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman sway -c <config>`. The
   config's `exec` lines write the new `WAYLAND_DISPLAY` to a file for the test and start any helpers.
3. Separate data folders: point `XDG_DATA_HOME`, `XDG_CONFIG_HOME`, `XDG_CACHE_HOME` and `XDG_STATE_HOME` at a
   temporary folder, so the app, WebKit and GTK write nothing to the user's folders.
4. Notifications: a small stand-in for `org.freedesktop.Notifications` on the private bus records `Notify` calls and can
   emit `ActionInvoked(id, "default")` to simulate a click.
5. Screenshots with `grim -o HEADLESS-1`, keys with `wtype`. The headless seat has no keyboard and no pointer, so clicks
   cannot be simulated, and each `wtype` call brings a virtual keyboard of its own. Two consequences (NA-08): GTK loses
   the first key while the compositor takes the new keyboard, so start each call with a pause (`wtype -s 150 …`); and
   between calls the seat has no keyboard at all, which GTK treats as an inactive window, so the page reports
   `document.hasFocus()` false. Keep one idle virtual keyboard for the whole run (`wtype -s <long>` in the background),
   then focus follows the window: false on another workspace (`swaymsg workspace <name>`), true again after.
6. Keep the compositor's sockets out of the user's runtime folder too: start `dbus-run-session` with `XDG_RUNTIME_DIR`
   pointing at a private folder (mode 0700), and give the app the same.
7. To look into the page without test code in the app, start a debug build with `WEBKIT_INSPECTOR_HTTP_SERVER=127.0.0.1:<port>`:
   WebKitGTK then serves its remote inspector there. A small script connects to
   `ws://127.0.0.1:<port>/socket/1/1/WebPage`, wraps each protocol message in `Target.sendMessageToTarget` for the page
   target it is told about (`Target.targetCreated`), and uses `Console.enable` (console messages, CSP reports) and
   `Runtime.evaluate` (there is no `awaitPromise`: evaluate to a Promise, then `Runtime.awaitPromise`). Code evaluated
   by the inspector is not subject to the page's CSP; to check the CSP, run code as page code (a string timer, an
   inserted `<script>`). For a navigation with a user gesture, focus a link through the inspector and press Return
   with `wtype`. NA-03 checked the Linux web host this way, and NA-04 the bridge contract page (§2.7, spec 21 §9.1).
8. Without dconf, GTK's file chooser opens in "Recent", where typing searches instead of opening the location entry. Give
   the dialog an initial folder (`Gtk.FileDialog.SetInitialFolder`; the app's `GtkFilePicker` starts in the home folder
   or the last one used). Ctrl+L opens the location entry, Ctrl+A selects what is in it, a typed full path replaces it,
   and Return accepts it (NA-08, with the keyboard of item 5). In the Save dialog the name entry has the focus: Ctrl+A
   and a full path save there. Without a portal on the bus the dialogs are GTK's own; dialogs are found by their title
   in `swaymsg -t get_tree`. The chooser lists the real home folder (it is the user's), so screenshots show its entries.
9. `scripts/test-native-linux.sh` puts items 1–3, 6 and 7 together and runs NA-05's automated test (and NA-07's, NA-08's, NA-09's and NA-11's, items 11 to 13 and 15) with
   `scripts/native-linux/app-test.mjs` (`--keep` keeps logs and screenshots, `OTOMO_TEST_ONLY` picks scenarios). What it
   learned: the debug launchers are framework-dependent, so `DOTNET_ROOT` must name the SDK's runtime when `dotnet` is
   not in `/usr/share/dotnet` (mise, a user install); take the inspector's socket path from its target list
   (`http://127.0.0.1:<port>/`) rather than assuming `/socket/1/1/WebPage`; `swaymsg '[pid=<app>] kill'` closes the
   window the way a user does; `GSETTINGS_BACKEND=memory`, `NO_AT_BRIDGE=1` and `GTK_A11Y=none` keep GTK from looking for
   dconf and the accessibility bus on the private session bus; WebKit's console can contain WebSocket URLs with
   `access_token=`, so mask console messages before keeping them. `RemoteInspector failed to connect to inspector server`
   in the app's log is harmless (it shows in every run).
10. `--published <folder>` (spec 21 NA-06 §9.1) tests a Release publish from `scripts/publish-desktop.sh linux-x64`. The
    test hides .NET instead of needing a machine without it: `DOTNET_ROOT` is an empty folder, `PATH` is a folder of
    links to `node`, `swaymsg`, `grim` and `ss` only (a `dotnet` may sit in `/usr/bin`), and `/proc/<pid>/maps` of the
    app and its server must show no file from a .NET installation (`libcoreclr.so` comes from the publish folder; the
    single-file server has the runtime inside). What it learned: WebKit's remote inspector works in a Release build
    (it needs only `WEBKIT_INSPECTOR_HTTP_SERVER`, not the developer extras), so the page checks run there too, and the
    contract page answers 404; to test a folder without `server/`, copy it: links would not do, because the .NET host
    resolves them and the app's folder is then the original's. For a machine that never had .NET, a container or VM
    with GTK 4 and WebKitGTK 6.0 is still the stronger test.
11. Server profiles (spec 21 NA-07 §9.1, scenario 6 of `app-test.mjs`):
    - The Secret Service is `gnome-keyring-daemon --foreground --unlock --components=secrets`, started by the test on
      the private bus. Its keyring lives in the private `XDG_DATA_HOME`, and its password is random, read from stdin
      and never written down. `busctl --user list --acquired` shows when `org.freedesktop.secrets` is on the bus, and
      `secret-tool lookup key otomo.profile.<id>.token` reads what the app stored.
    - Killing the daemon leaves the bus with no provider. Because the bus has no service files, libsecret fails at once
      and starts nothing on the real desktop.
    - The second server is `otomo-server --mode server --data-dir <work>/remote-server --urls http://127.0.0.1:<port>`:
      the debug build, or the publish's bundled server with `--published`.
    - On loopback the server asks for no setup token. The test makes the owner with `POST /api/setup`, gets its own
      device token with `POST /api/auth/token` and creates pairing codes with `POST /api/devices/pairing`, after
      confirming the password with `POST /api/auth/confirm` (a pairing code needs a fresh authentication, D56).
    - A reset server (D58) is the same server stopped, its data folder deleted and started again on the same address
      without an owner. The test opens `/agents` and `/setup` with a full page load (a marker on the old page tells the
      new page apart) and expects `/connect?reason=unauthorized`; then it sets the server up and pairs again.
    - The app's `addProfileByPairing` and `switchProfile` reload the page, so the test starts them without awaiting
      them across the reload, and then waits for the new page.
    - The CSP is read from the `content-security-policy` header of a `fetch('/')`. A `securitypolicyviolation` event
      during a `fetch` tells a blocked origin from a closed port.
    - The token scan reads every file under the work folder, except `embedded.token` and the copy of the publish folder.
      That includes the app's `preferences.json`, both servers' data and logs, and the keyring file, which is encrypted.
    - `--published` adds `gnome-keyring-daemon`, `secret-tool` and `busctl` to the test's `PATH` folder.
12. Integrations (spec 21 NA-08 §9.1, scenarios 8 and 9 of `app-test.mjs`, and "Open data folder" in scenario 3). Two
    stand-ins, both for the test only and both inside the work folder:
    - **Notifications** (item 4): `scripts/native-linux/notification-server.py` (Python with PyGObject) owns
      `org.freedesktop.Notifications` on the private bus and refuses to start on any other bus. It writes each `Notify`
      call to `artifacts/notifications.jsonl` and shows nothing. Its test-only method
      `io.otomo.Test.Notifications.Click(id, action)` emits `ActionInvoked`, which is what a click does; the test calls it
      with `busctl --user call`. GLib's freedesktop backend sends `app_name` `otomo`, the action `default` and the hint
      `desktop-entry` `io.otomo.app`, and passes `replaces_id` for a notification with the same ID.
    - **Opening outside the app**: a recorder `.desktop` entry in the private `XDG_DATA_HOME` runs a shell script that
      appends its arguments to `artifacts/opened.txt`, and a private `mimeapps.list` in `XDG_CONFIG_HOME` makes it the
      default for `x-scheme-handler/http`, `https`, `mailto` and `inode/directory`. Before anything starts, the script
      checks with `gio mime` that GIO picks the recorder for each of them (and the app's own entry for
      `x-scheme-handler/otomo`), and refuses to run otherwise: a real browser would open with the user's profile. GIO
      passes a local folder to `%u` as a path, not a `file://` URI.
    - The app's `io.otomo.app.desktop` is installed into the private `XDG_DATA_HOME` with `Exec` pointing at the app under
      test, so `gio open 'otomo://…'` reaches it like a click in a browser would.
    - A second launch with a link (`<app> 'otomo://open?route=…'`) must end within seconds with exit code 0 (2 for a
      refused link) and start no server: that shows the link went to the running instance.
    - "Open data folder" is a native button; the test reaches it with Shift+Tab (the last control of the window) and
      Space.
    - The tools: `gio`, `wtype` and `python3` with PyGObject (`python-gobject`; on Debian and Ubuntu `python3-gi`); CI
      runners need `python3-gi` and `wtype` installed. `--published` adds the three to the test's `PATH` folder.
13. Resume (spec 21 NA-09 §9.1, scenario 10 of `app-test.mjs`). Mobile lifecycle cannot be shown on Linux and is not
    simulated: the GTK4 backend raises no `Window.Stopped` or `Resumed`, and the test never makes the page look hidden.
    - The inspector client records network events (`enableNetwork`: new WebSockets, sent WebSocket frames, requests,
      all masked), so the test sees SignalR calls and refetches without any test code in the page.
    - WebKitGTK 2.54 in the headless sway keeps `document.visibilityState` `visible`, and fires no `visibilitychange`,
      with the window on another workspace, in sway's scratchpad and with the output disabled (only
      `document.hasFocus()` changes). The scenario records this and runs the hidden-page checks (a `SetPresence` check
      of the connection after 35 s hidden, no new WebSocket) only if the page is ever reported hidden. Whether a real
      desktop (GNOME, KDE) reports a minimized window as hidden is not known.
    - A stalled server is `SIGSTOP` on the embedded server (and `SIGCONT` in a `finally`): its socket stays open and
      nothing answers. SignalR's own server timeout (30 s from the last message received) drops the connection, 15 to 30 s into the stall; after `SIGCONT` the hub reconnects and
      resyncs, and every query is fetched again (`/api/preferences/…` included, which only the global refetch of D44
      fetches), with no request in the 5 s before the stall.
14. Packages (spec 21 NA-10 §9.1, D45, D46).
    - **AppImageLauncher.** Where it is installed, it is the kernel's binfmt handler for AppImages: running any
      AppImage, also from a script, asks in a dialog on the real desktop whether to integrate it. Scripts and tests
      start an AppImage only with `APPIMAGELAUNCHER_DISABLE=1`, which makes it run the file as it is, and in an empty
      environment (no display, no session bus, a private `XDG_RUNTIME_DIR`, `QT_QPA_PLATFORM=offscreen`), so even a
      handler that ignored the variable could not reach the desktop. `cat /proc/sys/fs/binfmt_misc/appimage-type2`
      shows whether one is registered.
    - `scripts/test-packaging.sh` checks the version numbers, `package-linux.sh` on a small stand-in publish folder
      (layout, files and modes on the mounted image, desktop entry, icons, the start through `AppRun`, refusals) and
      `package-android.sh`'s signing: some variables only, bad base64, the debug key, and a throwaway JKS keystore made
      by `keytool` in the work folder (random passwords, kept in memory; afterwards no password in the build output,
      the packages or `obj/`, `bin/`). The runtime's `--appimage-extract` creates folders 0755, so modes are compared on
      a mount (`--appimage-mount`). `--skip-android` leaves out the two Android builds.
    - `scripts/test-native-linux.sh --appimage <file>` runs the `--published` scenarios against the AppImage. Each
      launch mounts it under the test's `TMPDIR`; where AppImageLauncher's bypass runs it, the app is a child of the
      launched process, so the test takes the descendant whose executable is `…/usr/bin/Otomo.App.Linux` (a plain
      type 2 runtime may start it differently). The app's `APPDIR` names its mount. One more mount, kept for the whole
      run, gives the contents for the static checks and the remote server of the pairing scenario; the AppImage's desktop
      entry and icons are installed into the private XDG folders with `Exec=<file> %u`, as integration tools do. The
      missing-server scenario is left out (`--published` covers it). `--publish` and `--appimage` cannot be combined: run
      `scripts/publish-desktop.sh linux-x64` and `scripts/package-linux.sh linux-x64` first.
15. Other devices (spec 21 NA-11 §9.1, scenario 8 of `app-test.mjs`, a second phase of the script). The app must not
    listen on this machine's real interfaces, so this phase runs in a network namespace of its own:
    - `unshare --user --map-root-user --net` creates it, with root inside it only, to add `lo`. It also adds a dummy
      `lan0` (10.77.0.1/24, with a default route via 10.77.0.254 so it counts as a LAN) and a dummy `ts-test0`
      (100.100.77.1).
    - A nested `unshare --user --map-user=<uid> --map-group=<gid>` then runs the test as its own uid again. The private
      bus checks the uid, and files keep their owner.
    - The headless session's sockets (Wayland, sway, D-Bus) are files, so they work from inside. The remote inspector
      is TCP on loopback, so the test and the app must both run inside.
    - The scenario first checks that it runs in another network namespace than the script, with only those three
      interfaces, and stops otherwise.
    - The app has its own data folder. With `--appimage` it runs from the run's mount of the AppImage: inside a user
      namespace the kernel ignores the setuid bit of `fusermount`, so a launch cannot mount the image.
    - Where unprivileged user namespaces are not allowed (`unshare --user --map-root-user --net true` fails), or
      `unshare` or `ip` is missing, the phase is skipped with a note; it never falls back to the real interfaces.
    - The test plays the phone with `fetch` and Node's WebSocket over 10.77.0.1 and 100.100.77.1. It reads the pairing
      code from the SPA's dialog, and reads the QR code back from a screenshot with `zbarimg` when that is installed.
    - It drives the SPA by clicking elements and setting inputs through the inspector. The owner's throwaway password,
      the pairing code and the phone's device token are kept in memory only and added to the token scan.
    - `/sys/class/net` still shows the host's interfaces (sysfs is not mounted again in the namespace). Dummy links
      report their state as `unknown`. The app counts Unknown as up, as it must for many real links, so the dummies
      are listed.
    - `OTOMO_TEST_ONLY=sharing` runs only this phase.
16. App updates (spec 24 AU-06, scenario 11 of `app-test.mjs`). `scripts/test-app-update.sh` publishes the Linux head
    twice with the versions `0.1.0-update.1` (A) and `0.1.0-update.2` (B; it reuses A's server and SPA) and packages
    both with `scripts/package-linux.sh`. Then it copies A's AppImage into a folder of its own and runs
    `scripts/test-native-linux.sh --appimage` on that copy with only the `update` scenario:
    - A starts with `OTOMO_UPDATE_URL=<B's package folder>`, a Velopack feed in a folder, so nothing goes to GitHub.
    - The test makes an agent in A. It clicks "Check for updates" in Settings → This device, waits for
      "Restart to update" and the banner, and clicks it.
    - A and its server must end. Velopack's updater then replaces the AppImage file with B's (same SHA-256) and starts it
      again. The restarted app inherits A's environment, so its inspector listens on the same port.
    - B must report its version and no pending update, and its server must list A's agent.
    - The updater swaps the file with `mv` from `PATH`, so the test's private `PATH` holds `mv`. Velopack keeps the
      download in `/var/tmp/velopack/io.otomo.app`; the test removes that folder afterwards unless it was there before.
    - `--packages <folder>` keeps the two packages there and reuses them on the next run; `--keep` keeps the work
      folders. Like `scripts/package-linux.sh`, it needs `mksquashfs` with gzip (`squashfs-tools`).
