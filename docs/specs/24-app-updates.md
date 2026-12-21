# 24 — Desktop app updates (Velopack)

## 1. Goal & scope

The desktop apps update themselves. The app finds a newer release, downloads it in the background, and offers one button: **Restart to update**. One click stops the embedded server, quits the app, swaps the files and starts the new version.

**In scope:** updates for the desktop packages that can replace themselves: the Linux AppImage, the Windows installer and its portable zip, and the macOS app when it is signed with a Developer ID. Also: the updater in the shared app code, the bridge methods, the SPA's update card and banner, packaging with Velopack, and the update feeds on GitHub Releases.

**Out of scope:**
- Updating the server in server mode (spec 22 has images and binaries for that).
- Mobile apps. The stores, or a new APK, update them.
- The MSIX (Windows updates installed packages through App Installer or the Store).
- The ad-hoc-signed macOS zip (§6.6).
- Delta packages (§11).

## 2. Depends on

- 21: the desktop heads, `EmbeddedServerManager`, the bridge, the packages of NA-10, and Settings → This device.
- 22: the release workflow (DP-06, D51, D52), which builds the packages and uploads the update feeds.
- 19: `NativeBridge` and the shell.

## 3. Concepts

- **App update** (glossary): a newer release of the desktop app that the app downloads and installs itself.
- **Update feed** (glossary): Velopack's list of packages for one runtime ID: `releases.<rid>.json` plus the full packages it names. Each package is the whole app as a `.nupkg`. The app reads every feed from the GitHub releases of its repository. The feed's name is Velopack's *channel*. Here it is the runtime ID (`linux-x64`, `linux-arm64`, `win-x64`, `osx-arm64`). This keeps two architectures from sharing one feed. Do not confuse it with the image channel of spec 22.

Facts from Velopack 1.2.161. Check them again when you upgrade:
- **`VelopackApp.Build().Run()`** must be the first call in `Main`. It handles the install and uninstall hooks on Windows and ends the process for them.
- **`UpdateManager`** comes with an update source. Use `GithubSource(repoUrl, token, prerelease)`, which merges the feeds of all listed releases. A URL or a folder gets `SimpleWebSource` or `SimpleFileSource`.
  - `IsInstalled` is false when the app does not run from a Velopack package (development, a plain publish folder, the MSIX).
  - `CheckForUpdatesAsync` returns `null` when nothing is newer.
  - `DownloadUpdatesAsync` checks the package's SHA-256 against the feed.
  - `UpdatePendingRestart` survives a restart.
  - `WaitExitThenApplyUpdates` starts the updater. The updater waits up to 60 s for the app to exit, then installs the update and starts the app again.
- **Linux.** The app must run from an AppImage (`$APPIMAGE`), with its files under `usr/bin/` next to `UpdateNix` and `sq.version`. The updater replaces the AppImage file in place by running `mv -f` from `PATH`. If that fails, it asks for `pkexec`. Downloads go to `/var/tmp/velopack/io.otomo.app/packages`, the log to `$TMPDIR/velopack_io.otomo.app.log`.
- **Windows.** `Setup.exe` installs to `%LOCALAPPDATA%\io.otomo.app` with the app in `current\`. The portable zip has the same layout and updates the same way.
- **macOS.** `vpk pack` runs only on macOS. It adds `UpdateMac` and `sq.version` to the bundle, so the bundle must be signed again afterwards. With `--signDisableDeep`, it signs only what it added and the bundle, so it expects the rest to be signed already. Velopack documents only signing with a Developer ID; it says nothing about ad-hoc signing.

## 4. Data model

App-local only:
- The preference `otomo.updates.automatic` (`ILocalPreferences`, bool, default `true`): whether the app checks and downloads updates by itself.
- The preference `otomo.updates.installing`: the version "Restart to update" started to install, kept until the next start reads and removes it (§6.3).
- Velopack keeps downloaded packages in its own folder (above). Nothing goes into the server's database.

## 5. Contracts

### 5.1 Shared app code (`Otomo.App.Shared/Updates/`)

```csharp
public interface IAppUpdateEngine                     // Velopack behind an interface, for tests
{
    AppUpdateSupport Support { get; }                 // Supported | NotInstalled | ManagedElsewhere | Disabled
    string? PendingVersion { get; }                   // a package downloaded earlier, waiting for a restart
    Task<AppUpdateFound?> CheckAsync(CancellationToken ct);
    Task DownloadAsync(AppUpdateFound update, IProgress<int> progress, CancellationToken ct);
    void ApplyOnExit(bool restart);                   // WaitExitThenApplyUpdates for the pending package
}

public sealed class AppUpdater                        // singleton; desktop heads only
{
    public AppUpdateState State { get; }              // what getAppUpdate returns (§5.2)
    public Task StartAsync(CancellationToken ct);     // the automatic schedule (§6.2)
    public Task<AppUpdateState> CheckNowAsync(CancellationToken ct);       // check, then download
    public Task<AppUpdateState> SetAutomaticAsync(bool on, CancellationToken ct);
    public Task ApplyAsync(CancellationToken ct);     // §6.3; never returns normally: the app quits
}

public interface IAppQuitter { void Quit(); }         // per head: ends the UI loop the normal way
```

`EmbeddedServerManager.StopForUpdateAsync(ct)` stops the server this app run supervises. It also stops a server an earlier run kept running (`embedded.json`), if that server provably belongs to this app (its token is accepted, the same check as at reconnect). It ignores "Keep the server running": the server's files are about to change.

### 5.2 Native bridge (spec 19 §5.6)

| Method | Arguments | Result |
|---|---|---|
| `getAppUpdate` | — | `AppUpdateState` |
| `checkForAppUpdate` | — | `AppUpdateState` once the check (and the download it starts) has begun |
| `setAppUpdateAutomatic` | `{ enabled }` | `AppUpdateState` |
| `applyAppUpdate` | — | Nothing. The app quits and restarts. Rejects with `unsupported` when no update is ready. |

```ts
interface AppUpdateState {
  support: 'supported' | 'notInstalled' | 'managedElsewhere' | 'disabled' | 'unavailable'; // 'unavailable': browser, mobile
  currentVersion: string;
  automatic: boolean;
  status: 'idle' | 'checking' | 'upToDate' | 'downloading' | 'ready' | 'applying' | 'failed';
  availableVersion: string | null;   // checking found it, downloading or ready
  progress: number | null;           // 0–100 while downloading
  checkedAt: string | null;          // ISO 8601 UTC of the last finished check
  releaseUrl: string | null;         // the release page of availableVersion, or of the releases when not supported
  releaseNotes: string | null;       // Markdown notes of availableVersion from its package (vpk --releaseNotes, D84)
}
```

`applyAppUpdate` is refused while the app is locked (D43), like the other methods that act. In the browser and the mobile apps:
- `getAppUpdate` returns `support: 'unavailable'`.
- The other methods reject with `unsupported`.

### 5.3 Build configuration

- MSBuild `OtomoUpdateRepository` (default `https://github.com/nor0x/otomo`, set in `Directory.Build.props` and shared with the server update notice of spec 25) becomes assembly metadata of `Otomo.App.Shared`. Any value that is not a `https://github.com/<owner>/<repo>` URL, such as `none`, means `Disabled`, for forks and private builds.
- The environment variable `OTOMO_UPDATE_URL` replaces the source with a feed at a URL or in a folder. It exists for the update test (AU-06) and for mirrors.

## 6. Behavior

### 6.1 Where updates work

| Package | Updates | `support` |
|---|---|---|
| Linux AppImage (`otomo-<v>-<arch>.AppImage`) | yes | `supported` |
| Windows `otomo-<v>-windows-<arch>-setup.exe` and the portable `otomo-<v>-windows-<arch>.zip` | yes | `supported` |
| macOS `otomo-<v>-macos-<arch>.zip` (Developer ID, notarized) | yes | `supported` |
| macOS `…-adhoc.zip`, the MSIX, a development build or a plain publish folder | no | `notInstalled`; the MSIX gives `managedElsewhere` |
| Android, iOS, the browser | no | `unavailable` |

The update card shows `releaseUrl` with "Download the new version" when updates do not work.

### 6.2 Checking and downloading

- **Automatic on** (the default):
  - The first check runs 1 minute after start, then every 6 hours while the app runs.
  - When a check finds a newer version, the app downloads it at once, in the background.
  - A failed check or download sets `failed`, and the next scheduled check tries again.
- **Automatic off:** the app never contacts the update source by itself. "Check for updates" checks and downloads once.
- **Prereleases.** A prerelease build also sees prerelease releases. A release build sees only releases.
- **Pending update.** If a package from an earlier run is still waiting (`PendingVersion`), the state is `ready` from the start, and no check runs before the restart.
- **Downgrades.** There are none. Velopack offers only newer versions, and the server's data migrates forward only.

### 6.3 Restart to update

`applyAppUpdate`:
1. Sets the status to `applying`. The SPA shows "Restarting…".
2. Stops the embedded server with `StopForUpdateAsync`, with the same up-to-30-s timeout as quitting.
3. Calls `ApplyOnExit(restart: true)`. On Windows and macOS this uses Velopack's progress window. On Linux it is silent: the swap is a single file move.
4. Quits the app through `IAppQuitter`, the same path as closing the window. The head then quits the server again, which is idempotent.

After the swap, the updater starts the new version. That version starts its server, which migrates the data, and the SPA comes back on the route it was on (spec 21 §9.1 return route).

If the swap fails (no permission and no `pkexec`), the updater starts the old version again. The package stays pending, and the card says the last update failed: before step 3 the app keeps the version in `otomo.updates.installing`, and a start that finds that version still pending is `failed` instead of `ready`. The schedule then runs as usual, so the next check makes it `ready` again.

### 6.4 Windows specifics

- The installer creates a Start menu shortcut, not a desktop shortcut.
- The portable zip keeps one top folder named like the zip (D62); inside it, Velopack's layout: `Update.exe`, a starter `Otomo.App.exe` and the app in `current\`.
- Signing (D46): `signtool` signs through vpk's `--signTemplate`. The certificate is imported into the user's store for the run and named by its thumbprint, so no password reaches vpk or its log.
- The uninstall hook removes `HKCU\Software\Classes\otomo` when it points at this installation (D62).
- `otomo://` keeps being written at every start (D62). The path is `current\Otomo.App.exe`, which updates do not change.

### 6.5 Linux specifics

- The AppImage's app folder moves from `usr/lib/otomo` to `usr/bin`. Velopack finds itself only there.
- `AppRun` stays a link to the launcher.
- A kept server runs from the mount of the old image, so `StopForUpdateAsync` stops it before the swap.

### 6.6 macOS specifics

- With the Apple secrets of D46, `scripts/package-macos.sh` first signs everything inside out (D61). It then runs `vpk pack --signDisableDeep` with the same identity, the same entitlements and a notarytool keychain profile made from the API key. The result is the notarized `otomo-<v>-macos-<arch>.zip` (Velopack's portable zip) and the feed.
- Without the secrets, the ad-hoc zip stays as it is, without an updater. Velopack documents only Developer ID signing, and an ad-hoc app needs the user's Gatekeeper override anyway.

## 7. UI

- **Settings → This device → Updates** (desktop apps): the current version, the status line, and one button. The button changes with the status:
  - "Check for updates" when idle, up to date or failed.
  - Disabled with a progress bar while checking or downloading.
  - "Restart to update" when ready.

  Below the button: "What's new in otomo <version>" with `releaseNotes`, rendered as sanitized Markdown, when the update found has notes (D84). Then the checkbox "Check for and download updates automatically", and the time of the last check. When updates do not work: the reason, and "Download the new version" (`openExternal(releaseUrl)`).
- **Banner** in the app shell, when the status is `ready`: "otomo <version> is ready to install." with **Restart to update** and **Later**. "Later" hides it until the next app run. The SPA polls `getAppUpdate`:
  - every 5 minutes in the shell;
  - every second while the card shows checking, downloading or applying.

## 8. Configuration & security

- **Source.** Updates come only from the configured repository's GitHub releases, over HTTPS. Velopack checks every package against the SHA-256 in its feed.
- **Signing.** Windows packages are signed with `signtool` when `WINDOWS_CERT_*` exist (D46). macOS updates are always signed with a Developer ID and notarized. Linux packages are not signed, the same trust as the download (D46).
- **No secrets** go to the update source: requests are anonymous, with no token, user name or workspace data.
- **Bridge input.** The bridge takes no URL or path from the page. `releaseUrl` is built from the configured repository and a version the feed gave.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| AU-01 ✅ | This spec, D68, glossary terms, cross-references from spec 21 §11 and spec 22 | Docs merged |
| AU-02 ✅ | `AppUpdater`, `IAppUpdateEngine` with `VelopackUpdateEngine`, `StopForUpdateAsync`, the preference, `IAppQuitter`; `AddOtomoAppUpdates()` | Unit tests: schedule, automatic off makes no request, pending at start, prerelease rule, failure and retry, apply order (server stopped before the updater, then quit) |
| AU-03 ✅ | Bridge methods of §5.2 in `NativeBridgeTarget`, the dispatcher, `bridge.ts`, `maui-bridge.ts`, `web-bridge.ts` and the contract page | Dispatcher and TypeScript tests; `applyAppUpdate` refused while locked |
| AU-04 | Heads: `VelopackApp.Build().Run()` first in every desktop `Main`, `IAppQuitter` for GTK, WinUI and AppKit, the Windows uninstall hook, MSIX reported as `managedElsewhere` | All heads build; a Linux debug run reports `notInstalled` |
| AU-05 ✅ | SPA: the Updates card and the shell banner, i18n, polling | Component tests for every status; `check`, `lint`, `test` pass |
| AU-06 ✅ | Linux packaging with `vpk` (AppImage and feed) and `scripts/test-app-update.sh`: version A updates to version B from a local feed | The headless test passes: A shows "Restart to update", the click restarts into B, and B's embedded server is running with A's data |
| AU-07 | Windows (`setup.exe`, portable zip) and macOS (Developer ID) packaging with `vpk`; the release workflow uploads the feeds; `installing-apps.md` | The release dry run has the feeds and packages; installs and updates on Windows and macOS are checked by hand |

### 9.1 Implementation notes

- **AU-01 to AU-05** (2026-12-18). `Otomo.App.Shared/Updates/` holds `AppUpdater`, `VelopackUpdateEngine`, `AppUpdateOptions` and `AppUpdateStartup` (the `VelopackApp` call of every desktop `Main`; on Windows its uninstall hook removes `otomo://`, D62). `AddOtomoAppUpdates<TQuitter>()` registers them for the Linux, macOS and Windows heads; the MSIX build reports `managedElsewhere`. `EmbeddedServerManager.StopForUpdateAsync` also stops a kept server after the token check of a reconnect. Covered by `AppUpdaterTests` (schedule, automatic off, pending, failed install, prerelease, apply order, `StopForUpdateAsync`), the dispatcher tests, the contract page checks and the SPA's component tests. The Linux head builds and runs. AU-04 waits for the CI's Windows and macOS rows: this Linux machine has neither workload, so those heads have not been built with this code yet.
- **AU-06** (2026-12-18, Linux, GTK 4.24, WebKitGTK 2.54, .NET SDK 11.0.101, vpk 1.2.161).
  - `scripts/package-linux.sh` builds the AppDir as before, with the app in `usr/bin`, and `vpk pack` makes the AppImage and the feed. vpk needs `mksquashfs` with gzip (`squashfs-tools`); neither Arch's build on the machine nor appimagetool's bundled copy (zstd only) has it. The local runs used Debian's `squashfs-tools` in a container behind a `mksquashfs` wrapper on `PATH`. `scripts/test-packaging.sh` passes 39 checks (layout, modes, `sq.version` with the channel, the feed's three files).
  - `scripts/test-app-update.sh` publishes and packages `0.1.0-update.1` and `0.1.0-update.2` (B reuses A's server and SPA) and runs the `update` scenario of `scripts/native-linux/app-test.mjs` under `scripts/test-native-linux.sh --appimage`. It passes 19 checks: A reports `supported`, makes an agent, "Check for updates" downloads B and the card and banner offer "Restart to update"; the click stops the server and A, the AppImage file becomes B's (same SHA-256), B starts from it within a second, reports `0.1.0-update.2` and `idle`, and its server lists A's agent. Velopack's folder in `/var/tmp` is removed afterwards unless it was there before.
  - The first run failed in a useful way: the test's private `PATH` had no `mv`, so the swap failed, and the updater started A again with B pending. That showed the failure path and led to `otomo.updates.installing` (§6.3). The test's `PATH` now has `mv`, as every desktop does.
- **AU-07** (2026-12-18, written, not run). `scripts/package-windows.sh` packs with `vpk` (Setup.exe, the portable zip under one top folder, the feed), signs through `--signTemplate` with the certificate's thumbprint, and gives the app's icon when the MAUI build made one. `scripts/test-windows-app.sh` checks the new zip layout, `sq.version` and the files beside the zip, and starts `current\Otomo.App.exe`. `scripts/package-macos.sh` hands the signed bundle to `vpk pack --signDisableDeep` with the Apple secrets (notarytool profile in the temporary keychain), checks the result with `codesign`, `stapler validate` and `spctl`, and keeps the ad-hoc zip without an updater. The macOS vpk options follow Velopack's documentation: `vpk [osx] pack` does not run on Linux, so not even its help was seen. `release.yml` installs `squashfs-tools` and uploads the Linux feed with the AppImage. `release.sh` describes the feed in the notes, and its dry run (2026-12-18) had `releases.linux-x64.json` and the full package in the assets and `SHA256SUMS`. Windows and macOS are not in a release yet (spec 22 §9.1), so their feeds are not either.
  - **Open:** the CI's Windows and macOS rows with these scripts; a signed macOS run with the Apple secrets; installing and updating by hand on Windows (Setup.exe and the zip) and on a Mac; release jobs for Windows and macOS (DP-06), which then upload `releases.win-x64.json` and `releases.osx-arm64.json`.

## 10. Tests

- Unit: `AppUpdater` with a fake engine, a fake time provider and a fake server manager. `StopForUpdateAsync` with the process launcher fakes of spec 21. The dispatcher, the TypeScript bridges, and the SPA components.
- Integration (Linux): `scripts/test-app-update.sh` builds two AppImages with versions A < B, serves B's feed from a folder, starts A headless with `OTOMO_UPDATE_URL`, drives the button, and checks that B runs.

## 11. Open questions / later

- Delta packages: download the previous release's package in the release workflow so `vpk` can make deltas.
- Updates for the ad-hoc macOS zip, once ad-hoc signing through `vpk` is shown to work on Apple Silicon.
- A release notes view in the update card (the feed carries the notes).
