# 21 — Native apps (.NET MAUI)

## 1. Goal & scope

Ship otomo as native apps that host the web UI (spec 19) in a web view: desktop apps for Windows, macOS (AppKit, via maui-labs) and Linux (GTK4, via maui-labs) that run their own embedded server (D2), and mobile apps for iOS and Android that connect to a remote server. Add native integrations the browser cannot provide.

**In scope:** a mandatory **spike** that validates the web-view approach on the experimental backends, project structure (shared library + heads), hosting the SPA, the native bridge, the embedded server manager (sidecar), server profiles and pairing, notifications, file picking, deep links, app lock, packaging per platform.

**Out of scope:** any UI built in XAML beyond a splash/error screen — the UI is the SPA. Remote push notifications (later, spec 15 §11).

## 2. Depends on

- 03 (embedded mode, pairing, CORS), 19 (SPA, `NativeBridge`). Spec 22's release workflow (`DP-06`) consumes this spec's packaging (`NA-10`).

## 3. Concepts

Embedded mode, server profile (glossary). Facts from research (verify again at implementation time):
- maui-labs provides `Microsoft.Maui.Platforms.MacOS` (AppKit, WKWebView) and `Microsoft.Maui.Platforms.Linux.Gtk4` (GTK4 via GirCore, WebKitGTK 6.0). Both are experimental. Linux is not a `UseMaui` target; it needs a **separate head project** referencing shared code.
- Their docs cover `BlazorWebView`; **HybridWebView support is not documented** for either backend.
- Official MAUI supports HybridWebView on Windows (WebView2), Android, iOS and Mac Catalyst.

## 4. Data model

App-local only:
- `ServerProfile { Id, Name, Kind (Embedded | Remote), BaseUrl, DeviceId?, CreatedAt, LastUsedAt }` in `Preferences` (MAUI Essentials or the backend's equivalent); the device token in `SecureStorage` under `otomo.profile.<id>.token` (Linux: Secret Service; spec 22 docs mention the requirement).
- Embedded server: data dir = the platform app-data folder (spec 00 §5); token file `<appdata>/embedded.token` (0600), regenerated per launch.

## 5. Contracts

### 5.1 Projects

```
src/
  Otomo.App.Shared/     MAUI class library: App, MainPage (web host), NativeBridgeTarget, EmbeddedServerManager,
                        ServerProfileStore, platform service interfaces, Resources/Raw/wwwroot (SPA build output)
  Otomo.App/            MAUI single project: net11.0-android, net11.0-ios, net11.0-windows10.0.19041.0
  Otomo.App.MacOS/      maui-labs AppKit head: net11.0-macos (MacOSMauiApplication, UseMauiAppMacOS<App>())
  Otomo.App.Linux/      maui-labs GTK4 head: net11.0 (GtkMauiApplication, UseMauiAppLinuxGtk4<App>())
```

The SPA build (`web/build`) is copied into `Otomo.App.Shared/Resources/Raw/wwwroot` by an MSBuild target (`BuildSpa`) that runs `npm --prefix ../../web run build` when sources are newer, or takes a prebuilt artifact in CI. Spec 00 §3's layout is updated accordingly when these projects are created.

### 5.2 Web host abstraction

```csharp
public interface IOtomoWebHost
{
    View View { get; }                                               // the control MainPage shows
    Task LoadAsync(WebHostSource source, CancellationToken ct);     // BundledSpa | ServerUrl(baseUrl)
    Task SendToJsAsync(string json, CancellationToken ct);           // native → JS events (deep links, notifications clicked)
    event EventHandler<string> MessageFromJs;                        // fallback channel when InvokeDotNet is unavailable
}
```

Implementations: `HybridWebViewHost` (default where HybridWebView works; uses `InvokeJavaScriptAsync` / JS `window.HybridWebView.InvokeDotNet`), `WebViewBridgeHost` (fallback: plain web view + injected user script + platform script-message handler: WKWebView `WKScriptMessageHandler`, WebKitGTK `UserContentManager` `script-message-received`).

Which host each platform uses is decided in D37. Linux (GTK4) uses `WebViewBridgeHost`: the GTK4 backend has no HybridWebView. The bundled SPA works there for embedded and remote profiles, so `ServerUrl` is only the fallback. The other platforms keep the hosts D37 expects until their spike results are recorded.

### 5.3 Native bridge target (JS → .NET)
`NativeBridgeTarget` exposes the methods of the TypeScript `NativeBridge` (spec 19 §5.6): `GetConnection`, `ListProfiles`, `AddProfileByPairing`, `SwitchProfile`, `RemoveProfile`, `ScanQrCode`, `Notify`, `SetBadgeCount`, `PickAndUploadFiles`, `Share`, `OpenExternal`. All arguments and results are JSON-serializable records (source-generated `JsonSerializerContext`). `PickAndUploadFiles` uploads directly with `HttpClient` to `/api/files` of the active profile and returns the DTOs (no large base64 through the bridge).

The page receives `window.__OTOMO_NATIVE__ = { platform, version }` before the SPA boots.

### 5.4 Embedded server manager (desktop)

```csharp
public sealed class EmbeddedServerManager
{
    public EmbeddedServerState State { get; }       // Stopped, Starting, Running, Crashed
    public EmbeddedServerFailure Failure { get; }   // why Crashed: NotFound, StartFailed, NotReady, CrashedTooOften (NA-05)
    public Uri? BaseUrl { get; }
    public string DataDirectory { get; }            // the app-data folder, for "Open data folder" (NA-05)
    public Task StartAsync(CancellationToken ct);   // idempotent
    public Task StopAsync(CancellationToken ct);
    public Task QuitAsync(CancellationToken ct);    // the app quits: stop, or leave a kept server running (NA-05)
    public SharingState Sharing { get; }            // Off, On, PortInUse, Stopped: do other devices reach it (NA-11, D48)
    public Task<DesktopSettings> GetSettingsAsync(CancellationToken ct);              // <appdata>/desktop.json (NA-11)
    public Task ApplySettingsAsync(DesktopSettings settings, CancellationToken ct);   // saves, restarts when needed (NA-11)
    public event EventHandler<EmbeddedServerState> StateChanged;
    public IReadOnlyList<string> RecentOutput { get; } // last 500 lines for the error screen
}
```

- The app package contains a self-contained, single-file `otomo-server` for its runtime ID under `server/<rid>/` (built by spec 22).
- Start: pick a free loopback port; generate token; write the token file; launch `otomo-server --mode embedded --data-dir <appdata> --urls http://127.0.0.1:<port> --embedded-token-file <file> --parent-pid <appPid>`; capture stdout/stderr; poll `/health/ready` (timeout 60 s, splash shows progress and the last log lines).
- Crash: restart up to 3 times within 5 minutes, then show the error screen with logs and "Restart" / "Open data folder".
- Quit: `POST /api/internal/shutdown` with the embedded token (server-mode returns 404 for this route), then wait up to 30 s, then kill.
- Setting "Keep the server running when the app is closed" (desktop): the server is started without `--parent-pid` and keeps running; the app reconnects on next launch by reading `<appdata>/embedded.json` (`port`, token file, pid).
- Setting "Allow other devices to connect" (NA-11, D48): restarts the server bound to `0.0.0.0:<fixed port>` (default 5280; `--public-base-url <url>` for the pairing link) after the owner has set a password (spec 03); the embedded token stays loopback-only (D47); Settings → This device shows the LAN/Tailscale URL and the pairing QR (D49). A port that is in use leaves the server on loopback (`portInUse`).

## 6. Behavior

### 6.1 Spike (first task, time-boxed to 3 days)
Build a minimal app on each head that: loads the bundled SPA, calls .NET from JS and back, connects to `http://127.0.0.1:<port>` (embedded server) **and** to an `https://` remote server from the SPA's origin (fetch + WebSocket/SignalR), opens a file picker, shows a notification, handles a deep link. Record per platform: which host works (HybridWebView or fallback), the page origin, mixed-content behavior for loopback HTTP, WebSocket support, and gaps. Write the result as decision **D37** in `docs/decisions.md` and adjust this spec. Decision rules:
- If HybridWebView is unavailable on AppKit or GTK4 → use `WebViewBridgeHost` there.
- If the bundled-SPA origin cannot call the loopback server (mixed content) on a platform → for **embedded** profiles, load the SPA from the embedded server itself (`ServerUrl` source; same origin, bridge injected by user script).
- If the AppKit backend is not usable at all → fall back to a **Mac Catalyst** head in `Otomo.App` and note it in D37.

### 6.2 Startup flow
1. Show a native splash.
2. Desktop: start the embedded server (unless an active remote profile was last used). Mobile: load the last used remote profile.
3. No profile (mobile first run) → load the SPA at `/connect`.
4. Load the SPA (bundled, or from the server per D37) with `__OTOMO_NATIVE__`.
5. The SPA asks `GetConnection()` and proceeds with spec 19's session flow.

### 6.3 Pairing (mobile and remote desktop profiles)
`/connect` in the SPA: "Scan QR code" (`ScanQrCode` → parses `otomo://pair?url=…&code=…`, spec 03 §5.6) or manual URL + code. The bridge calls `POST {url}/api/devices/pair`, stores the token in secure storage and the profile in preferences, then switches to it. Remote URLs must be `https://` unless they are loopback or the user explicitly confirms an `http://` private address (warning shown).

### 6.4 Notifications and lifecycle
- While the app is connected, `notification.created` events (spec 15) are turned into local OS notifications by the SPA via `Notify` when the app is not focused. Clicking one deep-links to its route.
- Mobile background: the SignalR connection drops after the OS suspends the app; on resume the SPA reconnects and resyncs. The docs recommend a webhook channel such as ntfy (spec 15) for reliable phone alerts.
- Badge count = pending input requests.

### 6.5 Deep links
Scheme `otomo://`: `otomo://pair?...`, `otomo://open?route=/agents/<id>/threads/<id>`. Registered per platform (Android intent filter, iOS URL types, Windows protocol activation, macOS `CFBundleURLTypes`, Linux `.desktop` `MimeType=x-scheme-handler/otomo`).

### 6.6 App lock (mobile, optional)
Setting "Require device unlock to open otomo": uses biometric/device credential on resume after 5 minutes in the background.

### 6.7 Packaging
| Platform | Format | Notes |
|---|---|---|
| Windows | MSIX (sideload) and a zip | WebView2 runtime required (present on Windows 11) |
| macOS | `.app` in a zip/dmg | ad-hoc signed by default; Developer ID signing + notarization when secrets exist (spec 22) |
| Linux | AppImage (and later Flatpak) | needs GTK 4.12+, WebKitGTK 6.0, a Secret Service provider |
| Android | APK (and AAB) | signed with the release keystore when present |
| iOS | IPA via TestFlight | needs an Apple developer account; built only when signing secrets exist |

## 7. UI

Native UI is limited to the splash screen, the embedded-server error screen (logs, restart, open data folder), and OS integrations. Everything else is the SPA. The SPA's `/connect` page (spec 19) is the profile manager.

## 8. Configuration & security

- Device tokens only in secure storage; never written to logs or preferences.
- Embedded token: random per launch, passed by a 0600 file, loopback bind only.
- The web view only navigates to the bundled origin or the active server's origin; other navigations open in the external browser (`OpenExternal`).
- File uploads from the bridge go only to the active profile's server.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| NA-01 | **Spike** per §6.1 on Windows, macOS (AppKit), Linux (GTK4), Android, iOS; write D37 | D37 recorded with a per-platform table; this spec updated |
| NA-02 | Project structure: `Otomo.App.Shared`, `Otomo.App`, `Otomo.App.MacOS`, `Otomo.App.Linux`; `BuildSpa` target | All heads build in CI (iOS/macOS on macOS runners) |
| NA-03 | `IOtomoWebHost` with the implementations D37 requires; `__OTOMO_NATIVE__` injection | SPA loads and round-trips a bridge call on every platform |
| NA-04 | `NativeBridgeTarget` methods + `maui-bridge.ts` | Bridge contract test page (dev only) passes on each platform |
| NA-05 | `EmbeddedServerManager` (start, health wait, crash restart, quit, keep-running mode) | Manual + automated (Windows/Linux) test: kill the server process → it restarts; quitting the app stops it |
| NA-06 | Bundle self-contained `otomo-server` per RID into desktop packages | App starts on a machine without .NET installed |
| NA-07 | Server profiles, secure storage, pairing via QR (ZXing.Net.Maui on mobile) and manual entry | Pair the Android app with a dev server over LAN |
| NA-08 | Local notifications, badge, deep links, open external, share, file pick + upload | Manual checklist per platform |
| NA-09 | Mobile lifecycle (resume resync), app lock | Background 10 min → resume shows fresh data |
| NA-10 | Packaging per §6.7 (unsigned by default, signed when secrets exist) | Release workflow (spec 22) produces installable artifacts |
| NA-11 | "Allow other devices to connect" (§5.4) and the desktop settings in the SPA (§9.1, NA-05): fixed port, embedded token only from loopback clients (spec 03), `PublicBaseUrl` for the pairing QR, LAN and Tailscale URLs, `getDesktopSettings`/`setDesktopSettings` (spec 19 §5.6) | Pair the Android app with a desktop app over LAN; both settings change from the SPA |

### 9.1 Implementation notes

- **Decision number (NA-01).** This spec named the spike's decision D18, which was already taken; it is D37.
- **`__OTOMO_NATIVE__` (NA-01).** Besides `platform` and `version` (§5.3), the injected object carries `invoke(method, args)` (a Promise of the result) and `onDeepLink(handler)` (returns an unsubscribe function), the shape `web/src/lib/native/maui-bridge.ts` already uses. `invoke` gets the TypeScript method names (`getConnection`, `pickAndUploadFiles`, …), which `NativeBridgeTarget` maps to its methods.
- **Linux web host (NA-01, D37).** Tested with `Microsoft.Maui.Platforms.Linux.Gtk4` 0.1.0-preview.17.26612.1 (MAUI 11.0.10, GirCore 0.8.1) on GTK 4.24 and WebKitGTK 2.54 (API 6.0). `WebViewBridgeHost` takes the `WebKit.WebView` from the backend's `WebViewHandler`. The bundled SPA is served from the URI scheme `app` on host `0.0.0.1`, registered on the web view's `WebContext` as secure and CORS-enabled, so the page origin is `app://0.0.0.1` (already in spec 03's CORS list) and a secure context; unknown hosts and paths outside the SPA folder are refused, and extension-less paths fall back to `index.html`. JS → .NET uses `RegisterScriptMessageHandlerWithReply("otomo")` (`postMessage` returns a Promise), .NET → JS the backend's `RunJavaScriptAsync`. The user script is injected at document start in the top frame only; WebKit's allow-list patterns cannot contain a port, so the script also checks `location.origin`. `decide-policy` keeps navigation on the bundled origin and the active server's origin (§8).
- **Linux deep links (NA-01, D37).** The GTK4 backend creates its `Gtk.Application` with no flags and no hook, so `HandlesOpen` is off. `Main` takes an `otomo://` argument itself: if the app ID already owns its bus name, it registers a `Gio.Application` with `IsLauncher`, activates the action `app.deep-link` (string parameter) on the running instance and exits; otherwise it starts the app and delivers the link after the page has loaded. The action validates the URI (only `otomo://open?route=/…` with a route that starts with a single `/` is routed; `otomo://pair` goes to pairing, NA-07). GirCore needs `Gio.Module.Initialize()` before this code uses Gio. The `.desktop` file (§6.5) is installed by packaging (NA-10); the backend's own desktop entry is turned off (`CreateDesktopEntry => false`).
- **Linux notifications and files (NA-01, D37).** `Notify` sends a `Gio.Notification` through the `GApplication` with the default action `app.deep-link` and the route as its target, so a click goes the same way as a deep link. The app sets its application name, or notifications show the process name. `PickAndUploadFiles` uses `Gtk.FileDialog` (`OpenAsync`/`OpenMultipleAsync`, the portal's chooser where xdg-desktop-portal runs); a dismissed dialog (`GLib.GException`) returns an empty list. Linux has no standard badge API, so `SetBadgeCount` does nothing there.
- **Essentials on Linux (NA-01).** `Microsoft.Maui.Platforms.Linux.Gtk4.Essentials` (Preferences, SecretStorage over Secret Service, FilePicker, Share) is a separate package, not a dependency of the GTK4 backend, and was not used: the spike did everything with GirCore. Whether NA-02/NA-07 add it is still to be decided.
- **Testing on Linux without a desktop (NA-01).** The spike ran in a headless sway on a private D-Bus session with no activatable services; `docs/guides/native-testing.md` describes the setup, which also suits NA-05's automated Linux tests.
- **Target frameworks (NA-02).** `Otomo.App.Shared` is a plain `net11.0` library that references `Microsoft.Maui.Controls` as a package, without `UseMaui`: `UseMaui` needs a MAUI workload even for `net11.0` (NETSDK1147). The GTK4 head (plain `net11.0`) and the MAUI heads (`net11.0-android`, `-ios`, `-windows10.0.19041.0`, `-macos`) all reference it; at run time each MAUI head brings its platform build of `Microsoft.Maui.Controls`, which has the same assembly identity as the `net11.0` build Shared compiles against. Multi-targeting Shared instead would need every workload on every machine that builds it, and its Windows and iOS targets build only on their own OS. Consequence: Shared holds no platform code. The platform-specific parts (the web hosts D37 assigns, notifications, file pickers, deep links) live in the heads behind interfaces in `Otomo.App.Shared/Platform`; the first is `INativePlatform`, which gives the platform name `NativeBridge.platform` reports (spec 19 §5.6). A head registers its implementation with `AddOtomoApp<TPlatform>()` after its backend's `UseMauiApp…<App>()`. The folders `WebHost/`, `Bridge/`, `EmbeddedServer/` and `Profiles/` hold only a README until NA-03, NA-04, NA-05 and NA-07 fill them.
- **Solutions (NA-02).** The app projects are in `otomo.apps.slnx`, not in `otomo.slnx`: `Otomo.App` and `Otomo.App.MacOS` cannot even be restored without their workloads, and `Otomo.App.Shared` runs npm (`BuildSpa`), which the .NET CI jobs do not install. `otomo.slnx` keeps building and testing with the plain SDK. `ProjectReferenceRulesTests` checks both solutions and that app projects and server projects never reference each other (D2). The native CI job builds each head by its project file (spec 22 §5.5, §9.1).
- **`Otomo.App` targets (NA-02).** Android on every OS, iOS on macOS, Windows on Windows, as each OS can build them. `-p:OtomoAppTargetFrameworks=<list>` overrides the list; a global `TargetFrameworks` would also reach Shared. The project clears the `TargetFramework` that `Directory.Build.props` sets, which would otherwise turn multi-targeting off.
- **`BuildSpa` (NA-02).** `Otomo.App.Shared/BuildSpa.targets` runs before Shared's build. Locally it runs `npm --prefix ../../web run build` when a file in `web/src`, `web/static` or the web project's package and config files is newer than `Resources/Raw/wwwroot/index.html`, then replaces `wwwroot` with `web/build` (stale hashed files do not pile up) and touches `index.html`. Without `web/node_modules` it stops with an error that says to run `npm ci` in `web/`. CI passes `-p:OtomoSpaPrebuiltDir=<folder>` with a built SPA and npm does not run; `-p:OtomoBuildSpa=false` skips both. `wwwroot` is in `.gitignore`. The heads collect the files through Resizetizer's `GetMauiItems` as `MauiAsset` items with the logical name `wwwroot/…`, added in a target after `BuildSpa` because a clean build evaluates the project before the files exist. So every head bundles the SPA under `wwwroot/` (Linux: next to the executable; Android: assets; iOS and macOS: the bundle's resources; Windows: the output folder), where a `HybridWebView` with `HybridRoot = "wwwroot"` looks for it.
- **First CI builds (NA-02, spec 22 DP-03).** 2026-12-17, pull request #5: every row of the native job built (runs and the server side: spec 22 §9.1, "First CI run"). What the heads needed:
  - **macOS and iOS.** The .NET 11 workloads (packs 27.2) need Xcode 27.2, which `macos-latest` (macOS 26, Xcode 26.6) does not have. The two rows run on GitHub's `xcode-27` image and select its newest Xcode 27 (`XCODE_MAJOR` in `ci.yml`), because `dotnet workload restore` takes the newest packs, which follow Xcode's minor releases (packs 27.3 need Xcode 27.3).
  - **iOS.** The iOS 27 SDK refuses an app without a scene manifest (MT7199). `Info.plist` declares `UIApplicationSceneManifest` with one window scene whose delegate is `SceneDelegate : MauiUISceneDelegate`, so `otomo://` links now arrive through the scene (`OpenUrlContexts`), not `OpenUrl` of the app delegate; NA-08's check on a device covers it.
  - **Windows.** A `using` only Android and iOS need was unused in the Windows build, where IDE0005 is an error; it moved into their `#if`.
  - **Android and Linux** built as they were.
  - **macOS SPA.** maui-labs' AppKit backend turns only a head's own `MauiAsset` items into bundle resources for `net11.0-macos`: `_MacOSCollectProcessedMauiAssets` skips those collected from project references and removes every `BundleResource` that is a `MauiAsset`, so the SPA that Shared adds was missing from the bundle (runs 3 and 4; in run 4 the items were added before that target, which removed them again). `Otomo.App.MacOS.csproj` adds Shared's `wwwroot/` assets as `BundleResource` items after it (`OtomoBundleSpa`), `OtomoCheckBundleSpa` fails the build when the bundle resources have no `wwwroot/index.html`, and `publish-desktop.sh` checks the published bundle. Run 5 built, packaged and started the app.
  - **Windows head code (D62).** Its first CI build (run 4) found two compile errors in the new entry point: a lambda parameter named `_` that `_ = new App()` then assigned to, and the obsolete `MauiWinUIApplication.Services` (now `IPlatformApplication.Current.Services`). Run 5 then found two analyzer errors in `WindowsActivation.cs`: a collection expression typed as `IEnumerable<string>` (no concrete type for WinRT trimming) and `FirstOrDefault` on the window list (CA1826). The packaging steps (`package-windows.sh`, `test-windows-app.sh`) have not run yet.
- **App identity (NA-02).** `Otomo.App.Shared/Otomo.App.Heads.props`, imported by every head, sets `ApplicationId`, `ApplicationTitle` (`otomo`), `ApplicationDisplayVersion` (the `Version` of `Directory.Build.props`) and `ApplicationVersion` (`1` until the release workflow sets it, NA-10). The application ID `io.otomo.app` is provisional: it becomes the GTK application ID and D-Bus name, the Android package name and the Apple bundle IDs, which cannot change once a build is published, so it is to be confirmed before NA-10. The GTK4 backend reads it from the assembly metadata `MauiApplicationId` that its build targets write.
- **Heads (NA-02).** The Linux head is marked `[SupportedOSPlatform("linux")]` (the GTK4 backend's APIs are, CA1416) and turns off the backend's desktop entry. The macOS head starts `NSApplication` with an `[Register]`ed `MacOSMauiApplication` delegate, as the maui-labs README shows. The Windows target is unpackaged (`WindowsPackageType=None`) until MSIX comes with NA-10; its `App.xaml` only declares the WinUI application object MAUI needs. Android: `allowBackup="false"` (the app keeps device tokens), `INTERNET` and `ACCESS_NETWORK_STATE`. No icons or splash images yet: the splash (§6.2) comes with NA-03/NA-05, icons with NA-10. The placeholder page shows "otomo" and the platform name; the GTK4 backend places it top left, ignoring its centering options.
- **`IOtomoWebHost` (NA-03).** `SendToJsAsync` takes a `CancellationToken`, as every I/O method does (AGENTS.md); §5.2 had none. The interface also gives the control `MainPage` shows (`View`). `WebHostSource` is a closed record: `WebHostSource.BundledSpa` or `WebHostSource.ServerUrl(baseUrl)`, which keeps only the server's origin. A head registers its host with `AddOtomoWebHost<THost>()` after `AddOtomoApp<TPlatform>()`. `MainPage` shows the host and loads `BundledSpa` when the page is loaded; the splash of §6.2 comes with NA-05, when there is a server to wait for. A head without a host (macOS, until its `WebViewBridgeHost` exists) keeps the placeholder.
- **Shared and heads (NA-03).** What every host needs is platform-neutral and lives in `Otomo.App.Shared` (`WebHost/`, `Bridge/`, `Profiles/`), with unit tests in `tests/Otomo.App.Shared.Tests` (in `otomo.apps.slnx`; the native job's `linux` row runs them): `NativeHostScript` (the injected script), `WebNavigationPolicy` (§8), `BundledSpaContentSecurityPolicy` (D38), `BundledSpaFiles` (a custom scheme's requests → bundle files), `NativeBridgeDispatcher` and `NativeBridgeTarget`, `ActiveConnection` (glossary) and `ExternalLauncherStub`. What touches a platform web view is in the head (Linux: `Platforms/Linux/WebViewBridgeHost.cs`).
- **Injected script (NA-03).** It returns at once unless it runs in the top frame on an allowed origin (the bundled origin; with the `ServerUrl` source also that server). It defines `window.__OTOMO_NATIVE__` (frozen, not writable) and the receiver `window.__otomoNativeReceive` for native → JS messages. `invoke(method, args)` sends `{"key", "method", "args"}` and resolves with the reply's `result`, or rejects with an `Error` named `NativeBridgeError` that carries `code` (`bad_request`, `forbidden`, `unknown_method`, `invalid_argument`, `cancelled`, `internal_error`). The only native → JS message so far is `{"type": "deepLink", "route"}`; a route must start with a single `/`, and up to 16 routes are kept until the SPA registers its first `onDeepLink` handler. `version` is the informational version of `Otomo.App.Shared` (the `Version` of `Directory.Build.props` and the commit), which every head builds from the same props.
- **Bridge key (NA-03).** WebKitGTK offers the script-message handler to every frame of the page, sandboxed frames with an opaque origin included (checked: an `<iframe sandbox="allow-scripts">` sees `window.webkit.messageHandlers.otomo`), and its signal does not say which frame sent a message. So `NativeBridgeDispatcher` makes a random key per app run, the injected script keeps it in its closure and sends it with every request, and requests without it get `forbidden`: an artifact or port preview cannot ask for the connection's token. The check is in the dispatcher, so it holds for every host.
- **Round trip (NA-03).** NA-03 implements `getConnection` and `openExternal` (the owner's choice; NA-04 keeps both and adds the other methods). `getConnection` returns the active connection, which stays empty until NA-05 and NA-07 set it: `{ baseUrl: "", token: null, profileId: null }`, so the SPA's start (`routes/+layout.ts`) opens `/connect`, as §6.2 step 3 says for "no profile". `openExternal` takes only absolute `http`, `https` and `mailto` URLs and calls `IExternalLauncher`, which until NA-08 is a stub that opens nothing and logs the scheme and host.
- **Navigation rule (NA-03).** `WebNavigationPolicy`: the bundled origin and the active server's origin stay in the web view, also as `blob:` URLs, and so do `about:blank` and `about:srcdoc` frames. Other `http`, `https` and `mailto` URLs go to the external launcher only when the user started the navigation (a click or key press: WebKit's `is_user_gesture`); a page or frame that navigates by script stays where it is (D16). Other schemes (`file:`, `data:`, other apps' schemes) and new windows on the allowed origins (the app has one window) are ignored. WebKitGTK's navigation action does not say whether the main frame or a subframe navigates, so the rule is the same for both.
- **Frame route (D73, spec 26 HD-08).** Every web host answers `<bundled origin>/_frame/<server path>` with `NativeFrames`: the script block frames of home designs and the files of artifact versions, fetched from the active server with the bearer token (no redirects, no cookies, 32 MB), always under `Content-Security-Policy: sandbox allow-scripts` and `nosniff`. Linux and macOS answer when the fetch is done (macOS skips tasks WebKit stopped). `HybridWebViewHost` answers `200` at once, with the type the path implies, and streams the body. The bridge script does nothing on `/_frame/` paths. Checked on Linux by the `home` scenario of `scripts/native-linux/app-test.mjs`; macOS, Windows and Android are built in CI but not run yet.
- **Linux host (NA-03).** As D37 describes: the scheme `app` on host `0.0.0.1`, registered once on the shared `WebContext` as secure and CORS-enabled, serving `wwwroot` next to the executable through `BundledSpaFiles`; refused requests get `404` (an empty body needs an empty stream: GirCore's `GLib.Bytes.New` refuses an empty buffer). The CSP header goes only on `index.html` and is computed per request from the file and the active connection. The user script is replaced on every `LoadAsync`, with an allow list of scheme and host per allowed origin. Debug builds turn on WebKit's developer extras; WebKit's console is never copied to the app's log, because console messages can contain tokens (D37). The head logs to standard error (`StandardErrorLoggerProvider`, information and up), the GTK4 head's only log sink.
- **`HybridWebViewHost` (NA-03).** It compiles in `Otomo.App.Shared` against the portable `Microsoft.Maui.Controls` API and `Otomo.App` registers it, but it has not run on any platform. The control serves `wwwroot` itself; the host answers the requests for `index.html` and extension-less routes through `WebResourceRequested` with a copy that first loads `/_framework/hybridwebview.js` and the injected script, and sends the CSP (its hashes include the injected script). JS → .NET goes through `window.HybridWebView.InvokeDotNet('Invoke', [request])` to the dispatcher, .NET → JS through `EvaluateJavaScriptAsync`, raw messages are `MessageFromJs`. To check on each platform: that `WebResourceRequested` sees the requests for the app's own origin, the script path, and that the web view enforces the CSP. Missing: the navigation rule (the control has no portable navigation event; each head adds it through the platform web view, e.g. `WebViewInitializing`), and `ServerUrl` (D37 does not expect it there). The macOS `WebViewBridgeHost` (WKWebView with a `WKURLSchemeHandler` for `app://0.0.0.1`, `WKScriptMessageHandlerWithReply`, and the same shared parts with `NativeHostScript.WebKitReplyTransport`) is not written: the head cannot be compiled without a Mac.
- **Checked on Linux (NA-03).** Headless as `docs/guides/native-testing.md` §4 describes, 2026-12-15, GTK 4.24.2, WebKitGTK 2.54.3: the SPA loads from `app://0.0.0.1` and opens `/connect` after its `getConnection` call; `__OTOMO_NATIVE__` has `platform`, `version`, `invoke` and `onDeepLink`; `isSecureContext` is true; `invoke('getConnection')` round-trips, unknown methods and bad arguments reject with their codes; a fresh load logs nothing to the console, while the CSP blocks a request to another server, a string timer and an inserted inline script; a script navigation to another site is ignored, and links to other sites activated with the keyboard (same tab and `target="_blank"`) go to the `OpenExternal` stub while the page stays; a sandboxed frame gets `forbidden`. Not exercised: `SendToJsAsync` (nothing sends native → JS messages before NA-08) and the `ServerUrl` source. NA-03 stays open until the other platforms pass.
- **Scope (NA-04).** NA-04 builds the bridge contract end to end; what happens behind it on each platform belongs to the task the table names. Per method of spec 19 §5.6 that `maui-bridge.ts` forwards:

  | Method | NA-04 (contract, in `Otomo.App.Shared`) | Behavior behind it |
  |---|---|---|
  | `getConnection` | Unchanged from NA-03 | NA-05, NA-07 set the active connection |
  | `listProfiles` | `NativeServerProfile[]` (`id`, `name`, `baseUrl`, `isLocal`; never a token) from `IServerProfiles` | NA-07 (`ServerProfileStore`); until then `ServerProfilesStub`, an empty store |
  | `addProfileByPairing` | Checks `url`, `code`, `name`; returns the new profile | NA-07: pairing, token storage, the `http://` rule of §6.3; the stub answers `unsupported` |
  | `switchProfile`, `removeProfile` | Checks `profileId` | NA-07; the stub answers `not_found` |
  | `scanQrCode` | Text or `null` from `IQrCodeScanner` | Desktop: `NoQrCodeScanner` (always `null`, final); Android, iOS: NA-07 (ZXing.Net.Maui) |
  | `notify` | Checks `title`, `body`, `route`; `ILocalNotifications` | NA-08 on every platform (Linux: `Gio.Notification`, click → `app.deep-link`); until then `LocalNotificationsStub` |
  | `setBadgeCount` | Checks `count`; `IAppBadge` | Linux: `NoAppBadge` (no badge API, final); others NA-08 |
  | `setThemeColor` | Checks `color` (`#rrggbb`, lowercase) and `dark`; `IThemeColor` (spec 26 §6.7) | Android: `AndroidThemeColor` (status and navigation bars, icon contrast); others `NoThemeColor` |
  | `pickAndUploadFiles` | Checks `multiple`, `accept`; needs the active connection; streams each file to its `/api/files` (`ServerFileUploader`, final) and returns the `FileDto`s | The dialog (`INativeFilePicker`): NA-08 on every platform (Linux: `Gtk.FileDialog`); until then `NativeFilePickerStub`, which answers like a dismissed dialog |
  | `share` | Checks `title`, `text`, `url`, `fileId`; `IShareSheet` | NA-08, which also decides what a `fileId` share sends; until then `ShareSheetStub` |
  | `openExternal` | Unchanged from NA-03 | NA-08 (`IExternalLauncher`); until then `ExternalLauncherStub` |

  `pushState`, `subscribePush` and `unsubscribePush` stay in `maui-bridge.ts` (`unsupported`, `null`, `null`; spec 15 §11), and `onDeepLink` in the injected script (NA-08 adds the sources of deep links). The stand-ins do nothing and log that they did nothing, never the content; a head replaces one by registering its own service (`AddSingleton`, before or after `AddOtomoApp`). The platform interfaces are in `Otomo.App.Shared/Platform` (MAUI's implicit usings bring Essentials' `IFilePicker` into scope, hence `INativeFilePicker`); `IServerProfiles` is in `Profiles/`, because the store is shared code over platform storage. `NativeBridgeTarget`'s methods carry the `Async` suffix (`GetConnectionAsync`, …).
- **Contract (NA-04).** Arguments and results are records of `NativeBridgeJsonContext` (source-generated, camelCase); arguments are one object, and unknown fields are ignored. Limits, all checked in `NativeBridgeTarget` before a platform service sees a value (D16), with messages that name the rule and never the value: `url` of `addProfileByPairing` an absolute `http` or `https` URL with a host, without user info, query or fragment, at most 2,048 characters; `code` 4–32 letters, digits or `-`; `name` one line of 1–100 characters (trimmed); `profileId` 1–64 letters, digits, `.`, `_` or `-`; `notify`: `title` one line of 1–200 characters, `body` up to 2,000 characters (line breaks and tabs allowed), `route` a SPA route (below) or absent; `count` an integer ≥ 0 (a fraction or a string does not parse); `multiple` a boolean, `accept` up to 50 entries, each an extension (`.pdf`) or a MIME type with an optional `*` subtype (a hint for the dialog, as in a browser); `share` needs at least one of `title` (one line, ≤ 200), `text` (≤ 10,000), `url` (absolute `http`/`https`, ≤ 2,048) and `fileId` (a GUID; needs the active connection); scanned text longer than 4,096 characters counts as nothing scanned. Void methods answer `{"result": null}`, which `maui-bridge.ts` turns into `undefined`. Error codes (`NativeBridgeErrorCodes`, the same list in `bridge.ts`): NA-03's `bad_request`, `forbidden`, `unknown_method`, `invalid_argument`, `cancelled`, `internal_error`, plus `not_found` (unknown profile), `not_connected` (the call needs an active connection), `unsupported` (this platform or build cannot do it) and `upload_failed`.
- **Routes (NA-04).** `SpaRoute.IsValid`: a single leading `/`, at most 2,048 characters, no backslash, whitespace or control character. `//host` and `/\host` are refused, because a browser resolves both to another site on an `https` origin (`https://0.0.0.1` on Windows and Android). The injected script's `isRoute` (deep links) now applies the same rule; NA-08 checks native deep links and notification routes with `SpaRoute` before it sends them.
- **Uploads (NA-04).** `ServerFileUploader` posts `multipart/form-data` (`file`, `origin=ChatUpload`) to `{baseUrl}/api/files` (a path prefix of the base URL is kept) with `Authorization: Bearer <token>` when the connection has one and `X-Otomo-Client: <platform>`, streaming from the picked file. Its `HttpClient` uses `HttpClientHandler` (the native handler on Android and iOS) with redirects and cookies off, so a file goes to the active server and nowhere else, and a timeout of one hour for large uploads on slow networks. The connection is checked before the dialog opens (`not_connected`). Files are uploaded one after the other; the first failure answers `upload_failed` (already uploaded files stay on the server, as in the browser). Its message carries the HTTP status and the server's `errorCode` (Problem Details), never other server text; answers over 64 KiB are not read. A picker that gives no MIME type gets one from the extension (`FileContentTypes`). Without `multiple`, only the first picked file is uploaded.
- **`maui-bridge.ts` (NA-04).** It sends each method's arguments as one object with exactly the fields above (absent optional fields as `null`), and rejects with `NativeBridgeError` (`bridge.ts`, exported from `#lib/native`), an `Error` subclass with `code`; an unknown code becomes `internal_error`. `NativeHost` gains `version`, and `invoke` takes the native method names (`NativeMethod`). The TypeScript `NativeBridge` interface is unchanged.
- **Contract page (NA-04, D39).** `web/src/dev/bridge-contract/` (`checks.ts`, with a unit test that runs the checks against a stand-in host), built by `npm run build:bridge-contract` and bundled by debug builds of every head as `/_dev/bridge-contract/index.html`; `?sideEffects=1` adds the calls that show something outside the page. Every HTML document the hosts serve from the bundle gets the D38 policy. How to run it: `docs/guides/native-testing.md` §2.7.
- **Private `http://` confirmation (NA-04; settled by NA-07, D41).** Spec 21 §6.3 lets the user confirm an `http://` URL to a private address. NA-04's `addProfileByPairing(url, code, name)` had no argument for that confirmation, so it checked only the URL's shape. NA-07 added the fourth argument `{ allowPrivateHttp }` with the error codes `confirmation_required` and `pairing_failed`; `/connect` asks the user and sends it (see "Decisions (NA-07, D41)" below).
- **Checked on Linux (NA-04).** Headless as `docs/guides/native-testing.md` §4 describes (private D-Bus without activatable services, headless sway, private runtime and XDG folders, the remote inspector; no test code in the app), 2026-12-15, GTK 4.24.2, WebKitGTK 2.54.3, debug build of the Linux head: the contract page passed 27 checks with 3 skipped (the side-effect calls), and with `?sideEffects=1` all 30; the console stayed empty; on the page the CSP refused a string timer and an inserted inline script; the app's log had only the stand-ins' lines, no token. A release build answers 404 for the page. Not exercised: uploads against a server (no active connection before NA-05; covered by unit tests with a fake server) and the real platform services (NA-07, NA-08). NA-04 stays open until the contract page passes on Windows, macOS, Android and iOS.
- **Scope (NA-05).** NA-05 builds the embedded server manager of §5.4 with its native screens (§7) and the desktop startup of §6.2. Left to other tasks: bundling the self-contained `otomo-server` per RID under `server/<rid>/` (NA-06); server profiles, and so "unless an active remote profile was last used" in §6.2 (NA-07: until then the profile store is the stub, so a desktop head always starts the embedded server); what "Open data folder" does (NA-08: until then `IFolderLauncher` is `FolderLauncherStub`, which opens nothing and logs that); "Allow other devices to connect" (NA-11, split off by the owner: it needs a fixed port, a spec 03 change so the server accepts the embedded token only from loopback clients (§8 says "loopback bind only"), `PublicBaseUrl` for the pairing QR, LAN and Tailscale URLs, and pairing UI the SPA does not have yet).
- **Shared and heads (NA-05).** Everything platform-neutral is in `Otomo.App.Shared/EmbeddedServer` and unit-tested: `EmbeddedServerManager` over `IServerProcessLauncher`, `IEmbeddedServerClient` (`/health/ready`, `/api/me`, `/api/internal/shutdown`), `IEmbeddedServerFiles`, `ILoopbackPorts` and `TimeProvider`, with shared implementations. The process launcher (`ProcessServerLauncher`) is shared too: `System.Diagnostics.Process` behaves the same on Windows, macOS and Linux, so a copy per head would add nothing; it is marked unsupported on iOS and Android. A desktop head registers the manager with `AddOtomoEmbeddedServer<TAppData>()`, gives the app-data folder (`IAppDataFolder`; Linux: `LinuxAppDataFolder`, `$XDG_DATA_HOME/otomo` or `~/.local/share/otomo` when the variable is unset or relative, spec 00 §5) and calls `QuitAsync` when the app quits. `MainPage` starts the server only when the manager is registered, so the mobile heads, which never register it, never start one (D2).
- **Finding the server (NA-05).** `EmbeddedServerLocator` tries `server/<rid>/otomo-server` (`.exe` on Windows) next to the app first, where NA-06 puts it; the runtime ID is the portable one (`linux-x64`, `osx-arm64`, `win-x64`, …), not the distribution's. Debug builds then try the Debug output of `src/Otomo.Server.Host`, whose path `Otomo.App.Heads.props` writes into the head's assembly metadata (`OtomoDevServerDirectory`) in Debug builds only: no project reference (D2), and developers build `Otomo.Server.Host` first. Release builds have no fallback: until NA-06 they show the error screen ("The server program is missing from this installation."). The server starts in its own folder, so it finds its `appsettings.json`; its standard input is closed. Where the macOS bundle keeps the server (`AppContext.BaseDirectory` is `Contents/MonoBundle`) is NA-06's to settle.
- **Token and port (NA-05, the owner's choice).** "Regenerated per launch" (§4) means per launch of the app: each app run makes a new `ote_` token (32 bytes from `RandomNumberGenerator`, base64url) and picks a free loopback port. Crash restarts and "Restart" on the error screen within the same run reuse both (the port only while it is still free), so the SPA keeps its state and its SignalR connection reconnects by itself; when the port had to change, `MainPage` loads the SPA again. The token file is written to a new file created 0600 and moved over the old one; a new app-data folder is created 0700. The token file is deleted when the server is stopped or the manager gives up. The token is never logged, never on the command line, never in `embedded.json`, exceptions or `RecentOutput` (lines that look like `ote_`/`otd_`/`ots_` tokens are masked there).
- **Start and restarts (NA-05).** Arguments as in §5.4 (`--urls http://127.0.0.1:<port>`); `/health/ready` is polled every 250 ms. A server not ready within 60 s is killed and the manager stops with `NotReady`, without restarts (a server that hangs at startup would otherwise take 4 minutes to give up). An exit before ready counts as a crash. A crash is restarted while fewer than 3 restarts happened in the last 5 minutes; the 4th crash within 5 minutes ends in `Crashed` (`CrashedTooOften`). While the server restarts, the active connection stays (same port and token); it is cleared in `Stopped` and `Crashed`. The manager's own notes (`[otomo app] …`: started, exited with code, restarting) go into `RecentOutput` with the server's lines; the server's console lines are not copied to the app's log (the server keeps its own log files in `<appdata>/logs`).
- **Quit (NA-05).** `QuitAsync` (added to §5.4's contract) is the app's quit path: it leaves a server running only when the keep-running setting is on and the server runs without `--parent-pid`, and otherwise calls `StopAsync`: `POST /api/internal/shutdown` with the token, up to 30 s for the exit, then kill (also at once when the request cannot be delivered, e.g. to a server that is still starting). Linux: `Program.Main` runs the GTK application until its window is closed, then calls `QuitAsync` off the GTK thread before the process ends; `SIGTERM` and `SIGINT` (`PosixSignalRegistration`) quit the GTK main loop, so they take the same path (before the GTK application runs they keep their default, and `--parent-pid` stops the server within 2 s, as it does after a crash of the app).
- **Keep running (NA-05, the owner's choice).** The setting is stored in `<appdata>/desktop.json` (`{ "keepServerRunning": true }`); the SPA gets a place to change it with NA-11 (a spec 19 change: `getDesktopSettings`/`setDesktopSettings`), until then only by editing the file. The manager reads it at every start and at quit. With it on, the server starts without `--parent-pid` and `<appdata>/embedded.json` records `port`, `tokenFile` and `pid` (never the token). At the next start the manager reconnects instead of launching when that process is still an `otomo-server`, answers `/health/ready` on that port and accepts the token from the token file (`GET /api/me`); `tokenFile` must be the app's own `embedded.token`. A live server from `embedded.json` is reconnected to whatever the setting now says, so two servers never share the data folder; with the setting off, quitting then stops it. A recorded server that is gone, or does not accept the token, is never killed: `embedded.json` is removed and a new server starts. An attached server is not a child of the app: its exit is polled every second, and its output is not captured.
- **Native screens (NA-05, the owner's choice).** In `EmbeddedServerScreens.cs`, plain MAUI controls built in C#, English only (native code has no translations). The splash: "otomo", "Starting the server…" with an activity indicator, and the last 8 lines of `RecentOutput`, refreshed every 500 ms. After the SPA was shown once, a restart keeps the SPA on screen instead of the splash. The error screen: "The server stopped", one reason line per `EmbeddedServerFailure`, the last 500 lines in a read-only monospace box, and "Restart" and "Open data folder". On GTK4 the backend did not draw the activity indicator (its space is kept). The server writes its console log as compact JSON outside Development, which the screens show as they are.
- **Automated test on Linux (NA-05).** `scripts/test-native-linux.sh` (with `scripts/native-linux/app-test.mjs` and `inspector.mjs`, plain Node, no packages) builds the Debug server host and Linux head, starts a headless sway on a private D-Bus session without activatable services with private runtime and XDG folders (`docs/guides/native-testing.md` §4), sets `DOTNET_ROOT` for the framework-dependent launchers and `Otomo__Sandbox__Provider=None` (inherited by the server, so the test never touches the user's Docker), and drives the app from outside: the process table (`/proc`), `ss`, file modes, `swaymsg` to close the window, signals, and WebKit's remote inspector (the socket path is taken from the inspector's target list rather than assumed to be `/socket/1/1/WebPage`). The app has no test code. Four scenarios: start, contract page, kill → restart, close the window; a second launch (new token) quit with `SIGTERM`; four crashes → error screen; keep running → reconnect → stop. It ends with a scan of every app log and the server's log files for the tokens seen (kept in memory, never printed; console messages are masked before the test keeps them, because WebKit logs WebSocket URLs with `access_token`). `--keep` keeps logs and screenshots; `OTOMO_TEST_ONLY=start,sigterm,crashes,keep` runs some scenarios. CI: the native job's `linux` row can run it on `ubuntu-latest` after `apt-get install sway grim dbus libgtk-4-1 libwebkitgtk-6.0-4` and `npm ci` in `web/` (the script builds the SPA from source: with `OtomoSpaPrebuiltDir` the contract page is left out, D39), with a 15-minute timeout and the work folder uploaded on failure. Wiring it into `ci.yml` waits for the native job's first run (NA-02). Windows needs its own driver (WebView2's DevTools protocol, `taskkill`), which is not written.
- **Checked on Linux (NA-05).** `scripts/test-native-linux.sh`, 2026-12-15, GTK 4.24.2, WebKitGTK 2.54.3, debug builds, .NET 11.0.101 SDK: 29 checks passed in five consecutive full runs after the fix to the test described at the end. The SPA left `/connect` for the overview on `app://0.0.0.1` (a secure context) with SignalR connected to `http://127.0.0.1:<port>` and no CSP violation in the console (D38 admits the active connection); `getConnection` returned the embedded server's URL, the token from the token file and profile `local`. The bridge contract page passed with 26 checks and 4 skipped, and with `?sideEffects=1` all 30: with a connection, `pickAndUploadFiles` reaches the picker, which is still the stand-in (NA-08) and answers like a dismissed dialog, so the run covers the connection check and an empty `FileDto[]`, not an upload; notification, share and the external launcher are the stand-ins too. `kill -9` of `otomo-server`: a new process on the same port, the SPA connected again after 3.5 s without a reload, token unchanged. Closing the window (`swaymsg kill`) and `SIGTERM` stopped the server gracefully in 0.1 s. The token file was 0600 in a 0700 folder and differed between launches. Four kills within a minute showed the error screen, and no fifth server started. Keep running: the server outlived the app, the next launch reconnected to it, and with the setting off again closing the app stopped it (1.1 s). No token appeared in the app's logs, the server's log files or the compositor's log. In two early runs the test found no page through the fixed inspector socket `/socket/1/1/WebPage` on a later launch in the same session (the app had loaded the SPA); since the test reads the socket path from the inspector's target list, that has not happened again. Whether the page number had changed was not proven. NA-05 stays open until the automated test also runs on Windows and the manual checklist (`docs/guides/native-testing.md` §2.2) passes on Windows and macOS.
- **Scope (NA-06).** NA-06 builds what puts a self-contained `otomo-server` into a desktop app's publish folder and the self-contained publish of the head itself, so the published folder runs without .NET installed: the server's publish settings, the bundling target, `scripts/publish-desktop.sh` and the test of a published folder. Left to NA-10: the package formats of §6.7 (AppImage with the `.desktop` file of §6.5, MSIX and zip, `.app` in a zip or dmg), icons, signing and notarization; they take the publish folder as it is. Left to DP-06: `release.yml`, which publishes the server once per runtime ID with checksums, passes it to the heads as `OtomoServerPrebuiltDir` and hands the publish folders to NA-10's packaging (spec 22 §9.1). §5.4's "built by spec 22" means that: the release workflow builds the server; NA-06 defines the build and where it goes.
- **Server build (NA-06, D40).** A self-contained publish of `Otomo.Server.Host` (`dotnet publish -r <rid> --self-contained`) is single-file by the settings in its project: the executable `otomo-server` with `libxberg_ffi.so`, `libonnxruntime.so.1` (found through `libxberg_ffi`'s `$ORIGIN` run path), `libe_sqlite3.so`, `appsettings.json` (found because the manager starts the server in its own folder) and the web SDK's `otomo-server.staticwebassets.endpoints.json` beside it; not extracted, compressed or trimmed (D40 gives the reasons and the measurements). linux-x64: the executable 161 MB, the folder 297 MB. Checked with an empty environment (`env -i`, `DOTNET_ROOT` pointing at an empty folder, `PATH=/usr/bin:/bin`, whose `dotnet` is the system's .NET 10 only): `/health/ready` answers, `/api/meta` reports `knowledge: available` (xberg's native library loads), and nothing is written outside the data folder.
- **Bundling (NA-06, D40).** `src/Otomo.App.Shared/BundleServer.targets`, imported by every head through `Otomo.App.Heads.props`, runs `BundleOtomoServer` after `Publish` when a head is published with a runtime ID and is a desktop head (plain `net11.0`, `windows`, `macos`; `-p:OtomoBundleServer=true|false` overrides). It empties `<PublishDir>server/<rid>/` and fills it with `dotnet publish` of `Otomo.Server.Host` (an `Exec` with the `dotnet` that runs the build, `DOTNET_HOST_PATH`), passing the head's `Configuration`, `Version`, `SourceRevisionId` and `OtomoSandboxImageRepository`/`OtomoSandboxImageTag` (D36) and `OpenApiGenerateDocuments=false`, or copies `-p:OtomoServerPrebuiltDir=<folder>`. It stops with an error for a runtime ID otomo-server is not built for, a prebuilt folder without `otomo-server` (`otomo-server.exe` for `win-*`), or a missing server project. `-p:OtomoServerBundleDir=<folder>` puts it elsewhere (for the macOS bundle). The `Exec` assumes the build runs under the `dotnet` CLI (Visual Studio's MSBuild sets SDK paths in the environment that a nested `dotnet` would inherit). `ProjectReferenceRulesTests` needed no change for this, since the server is no reference; it now also checks that the MSBuild files of `Otomo.App.Shared` that the heads import contain no `ProjectReference`.
- **Head publish (NA-06, D40).** `Otomo.App.Linux` is self-contained whenever it is built or published with a runtime ID, and its publish leaves out symbols, XML docs and MAUI's resource languages other than English (the native UI is English only). The publish folder holds the launcher `Otomo.App.Linux`, the runtime, the GirCore and MAUI assemblies, `wwwroot/` (the SPA; Release: without `_dev/`) and `server/linux-x64/`. It is not single-file and not trimmed (D40). The Release build carries no `OtomoDevServerDirectory` metadata, so `EmbeddedServerLocator` tries only `server/<rid>/` (§9.1, NA-05).
- **Publishing (NA-06).** `scripts/publish-desktop.sh <rid> [dotnet publish arguments]` publishes the head for the runtime ID in Release into `artifacts/desktop/<rid>/` (emptied first) and checks that the server is there: `linux-x64`, `linux-arm64` (Linux head), `win-x64`, `win-arm64` (`Otomo.App` for `net11.0-windows10.0.19041.0`, unpackaged, with `WindowsAppSDKSelfContained=true` so the Windows App Runtime need not be installed), `osx-arm64`, `osx-x64` (`Otomo.App.MacOS`). Extra arguments go to `dotnet publish`, e.g. `-p:Version=…`, `-p:OtomoSpaPrebuiltDir=…`, `-p:OtomoServerPrebuiltDir=…`. Only `linux-x64` has run. linux-x64, Release, 2026-12-15: 410 MB in 228 entries at the top level (server 297 MB, of which xberg 126 MB and onnxruntime 22 MB; SPA 22 MB); 159 MB as `tar.gz`, 124 MB with zstd -19.
- **Test of a published folder (NA-06).** `scripts/test-native-linux.sh --published <folder>` (or `--publish`, which runs `publish-desktop.sh linux-x64` first) runs NA-05's scenarios against the Release publish instead of the debug build, in the same headless session, with `DOTNET_ROOT` set to an empty folder, `DOTNET_ROOT_X64` and `DOTNET_HOST_PATH` unset and a `PATH` that holds only links to `node`, `swaymsg`, `grim` and `ss`. Besides NA-05's checks: the folder has an executable `server/linux-x64/otomo-server`, no `wwwroot/_dev`, no `OtomoDevServerDirectory` in `Otomo.App.Linux.dll` and a runtime config without a shared framework; the app's server process runs `server/linux-x64/otomo-server` (`/proc/<pid>/exe`); the app maps `libcoreclr.so` from the publish folder, and neither process maps a file from a .NET installation (every real `dotnet` root on the original `PATH`, `/usr/share/dotnet`, `/usr/lib/dotnet`, `/usr/lib64/dotnet`, `~/.dotnet`; read from `/proc/<pid>/maps`); in place of the contract page, `/_dev/bridge-contract/index.html` answers 404; and a copy of the folder without `server/` looks only at its own `server/linux-x64/otomo-server` and shows the error screen ("The server program is missing from this installation.") with no server started. A copy is needed: links to the original files would not do, because the .NET host resolves them and the app's folder would be the original's. WebKit's remote inspector (`WEBKIT_INSPECTOR_HTTP_SERVER`) works in the Release build too: WebKitGTK serves it whenever the variable is set at launch, independent of the developer extras that only debug builds turn on; whoever can set the app's environment can also run code as the user, so this exposes nothing new.
- **Checked on Linux (NA-06).** 2026-12-15, GTK 4.24.2, WebKitGTK 2.54.3, runtime 11.0.1 in the publish folder (built with the .NET 11.0.101 SDK, which lives in a user folder managed by mise; the system has a .NET 10 in `/usr/share/dotnet`; the test hid both): `scripts/test-native-linux.sh --published artifacts/desktop/linux-x64` passed all 39 checks: the app started its bundled server from `server/linux-x64/`, reached the overview with SignalR connected and no CSP violation, a killed server restarted (connected again after 3.4 s), closing the window and `SIGTERM` stopped the server gracefully in 0.1 s, the crash budget, keep running and the missing server behaved as in the debug build, and no token appeared in a log. The debug run (`scripts/test-native-linux.sh`) still passes its 29 checks. Not done: a run on a machine or container that has never had .NET (the test hides the installations and proves from the process maps that none is loaded, but `/usr/share/dotnet` exists here; done 2026-12-17 in an Ubuntu 24.04 container, "Clean-system rehearsal on Linux" below); the packages (NA-10). NA-06 stays open until the published app has started without .NET on Windows (with the WebView2 runtime) and macOS.
- **Open for NA-06 on Windows and macOS.** Both are now built, packaged and started in CI (below, "macOS packaging" and "Windows packaging"); the place of the macOS server is D61. Still open: starting each package on a machine without .NET (and, on Windows, without the Windows App Runtime) by a person.
- **Scope (NA-07).**
  - **Built here:** everything platform-neutral, in `Otomo.App.Shared` with unit tests: the profile store, pairing over HTTP, the URL rule, switching, removing and the startup choice. Also the Linux storage in the Linux head, the SPA's `/connect` manager with its 401 path, the bridge contract changes, and a headless pairing scenario.
  - **Left to other tasks:**
    - The QR scanner on Android and iOS (ZXing.Net.Maui, `IQrCodeScanner`).
    - The first run of the Essentials storage on Android, iOS, Windows and macOS.
    - The acceptance run, which pairs the Android app with a dev server over the LAN.
    - `otomo://pair` deep links, which are NA-08's (see below).
  - NA-07 stays open until the Android run is done.
- **Decisions (NA-07, D41, the owner's choices).**
  - The private-`http://` confirmation is a fourth bridge argument, `{ allowPrivateHttp }`, with the new error codes `confirmation_required` and `pairing_failed`. This settles NA-04's open note on the private-`http://` confirmation above.
  - On Linux, tokens go through libsecret by P/Invoke and preferences into a 0600 file. `Microsoft.Maui.Platforms.Linux.Gtk4.Essentials` is not added; this settles "Essentials on Linux" above.
  - A remote profile releases the embedded server, and the next launch follows the last active profile.
  - A 401 in the SPA goes to `/connect?reason=unauthorized`, and the profile is kept.
- **Shared and heads (NA-07).**
  - **Storage interfaces.** `Platform/ILocalPreferences` (never secrets) and `Platform/ISecureTokenStore` (throws `SecureStorageUnavailableException` when no store can be used). `AddOtomoApp` registers the MAUI Essentials adapters for them (`EssentialsPreferences`, with the shared name `otomo`, and `EssentialsSecureStorage`) as defaults. `Otomo.App` therefore needs no code for Android, iOS and Windows, but these adapters have run only against fakes.
  - **Linux head.** `Otomo.App.Linux` replaces both:
    - `LinuxSecretStore` uses `libsecret-1.so.0` through `LibraryImport`. The calls are `secret_password_storev_sync`, `lookupv_sync` and `clearv_sync`, with the attributes in a `GHashTable`. The schema is `io.otomo.app.Secret` with one string attribute, `key`, stored in the default collection under the label `otomo: <key>`.
    - Every call runs on the thread pool. Any `GError`, or a missing libsecret, becomes `SecureStorageUnavailableException`; its message carries the error text and never a value.
    - `JsonFilePreferences` keeps `<appdata>/preferences.json`, a flat string map. It is written 0600 and atomically through `IEmbeddedServerFiles`, and a broken file reads as empty.
  - **Pairing client.** `Profiles/ServerPairingClient` (`IServerPairingClient`) has its own `HttpClient`: no redirects, no cookies, 30 s timeout.
    - It pairs with `POST {baseUrl}/api/devices/pair`, sending `{ code, deviceName, platform }` and `X-Otomo-Client`. A path prefix of the base URL is kept. `platform` is spec 03's enum name.
    - It reads at most 64 KiB of answer. It accepts only a GUID `deviceId` and a token matching `^otd_[A-Za-z0-9_-]{43}$`.
    - It revokes with `DELETE {baseUrl}/api/devices/{id}`, using the token as bearer, best effort, within 10 s.
    - Its errors and logs carry the HTTP status and the server's `errorCode` (at most 64 characters of `[a-z0-9_.]`), never the code, the token or the server's text.
    - `Http/ServerAnswers` holds what it shares with `ServerFileUploader`.
  - **Profile store.** `Profiles/ServerProfileStore` replaces `ServerProfilesStub`.
    - **Stored data.** Preferences key `otomo.profiles`, holding JSON `{ version: 1, active, profiles: [{ id, name, kind: "Remote", baseUrl, deviceId, createdAt, lastUsedAt }] }`. The token goes under `otomo.profile.<id>.token`.
    - **"local".** The desktop's embedded server is the profile `local`, named "This computer". It is not stored as a profile: only `active` can name it. `listProfiles` puts it first, then the remote profiles by last use.
    - **IDs and URLs.** IDs are version-7 GUIDs. Base URLs are normalized: path kept, trailing `/` removed.
    - **Loading.** Entries that break the rules (ID, name, kind, URL by D41's rule) are dropped.
    - **Order of `addProfileByPairing`.**
      1. Check the URL rule.
      2. Probe the secure storage (key `otomo.secure-storage.probe`); `unsupported` without it.
      3. Pair. The device name is the machine name.
      4. Store the token. If that fails, revoke the new device and answer `unsupported`.
      5. Revoke the profile's old device when the same URL is paired again.
      6. Save, activate and raise `ActiveProfileChanged`.
    - **Missing token.** `switchProfile` to a profile without a readable token answers `not_found` ("pair it again").
  - **Embedded server.** `Profiles/ILocalServerControl` is `EmbeddedServerManager.ReleaseAsync`.
    - It stops the server. A server kept under keep-running (no `--parent-pid`) is let go: the manager forgets its process, keeps `embedded.json` and the token file, and stops supervising it.
    - A later `QuitAsync` does nothing.
    - The manager clears the active connection only while it is `local`.
  - **`MainPage`.** It asks the store for the startup profile (`ActivateStartupProfileAsync`). It then shows the embedded server's splash and screens only while `local` is active, and reloads the SPA on every `ActiveProfileChanged`.
- **SPA (NA-07).** Spec 19 §9.1 describes `/connect` and the 401 path. `maui-bridge.ts` sends `allowPrivateHttp` as a boolean (`false` when absent). The contract page adds three checks:
  - `http://` to a host name or a public address answers `invalid_argument`.
  - `http://10.255.255.1:5280` without the flag answers `confirmation_required`.
  - `removeProfile('local')` answers `invalid_argument` on the desktop and `not_found` on mobile.
- **Automated test on Linux (NA-07).** Scenario 6 of `scripts/native-linux/app-test.mjs` (`OTOMO_TEST_ONLY=pairing`) works as follows. `docs/guides/native-testing.md` §4 item 11 describes the setup.
  - **Setup.** It starts `gnome-keyring-daemon` as the Secret Service on the private bus, and a second `otomo-server` in server mode on `127.0.0.1` with its own data folder. That server is the debug build, or the publish's bundled server with `--published`. The test creates the server's owner and pairing codes through its API.
  - **Pairing.**
    - A wrong code answers `pairing_failed (HTTP 400)`.
    - Pairing by manual URL and code switches the app to the server and stops the embedded server.
    - `getConnection` returns the server and an `otd_` token. The CSP's `connect-src` names only that server, the old embedded origin is refused, and SignalR connects.
    - The token is in the Secret Service, and `preferences.json` is 0600 without it.
  - **Switching and removing.**
    - The next launch opens the remote profile without an embedded server.
    - `switchProfile('local')` starts the embedded server.
    - `removeProfile` revokes the device, deletes the token and deletes the profile.
  - **Revocation.** Pairing again and then revoking on the server sends the app to `/connect?reason=unauthorized`, with the form filled in. Pairing again keeps the profile and replaces the token.
  - **Reset server (D58).** The second server is stopped, its data folder deleted, and it starts again on the same address without an owner (`needsSetup`). Opening `/agents` and `/setup` with a full page load goes to `/connect?reason=unauthorized` with the form filled in, never `/setup`; the profile and its token are kept. After the server is set up (by API, as a browser would), pairing again from `/connect` keeps the profile.
  - **No Secret Service.** With the keyring daemon stopped, the next launch falls back to `local`, and pairing answers `unsupported`.
  - **Token scan.** It checks every file under the work folder (except `embedded.token`) and every log for every token the test saw.
- **Checked on Linux (NA-07).** 2026-12-15, with GTK 4.24.2, WebKitGTK 2.54.3, libsecret 0.21.8, gnome-keyring 51.1 and the .NET 11.0.101 SDK:
  - `scripts/test-native-linux.sh` (debug builds): 60 checks passed. They include the 30 of the pairing scenario, the contract page (29 passed, 4 skipped; 33 passed with `?sideEffects=1`) and the token scan (9 tokens, 84 files).
  - `--publish` (Release, .NET hidden, the bundled server as the remote one): 70 checks passed.
  - `Otomo.App.Shared.Tests`: 341 passed.
  - The web unit, component and e2e tests passed.
  - Not checked: `https://` with a real certificate, a private `http://` address seen from another machine, the QR code, and Android and iOS.
- **Open for NA-07 on Android and iOS.**
  - **QR scanner.** Built (below, "QR scanner (NA-07)"); scanning with a camera has not run. On the Android emulator the camera permission was asked for.
  - **Storage.** A first run of `EssentialsSecureStorage` (iOS Keychain) and `EssentialsPreferences` on iOS. On Android both ran on the emulator (below, "Android (NA-08, D59)").
  - **Pairing code.** A code for the acceptance run comes from the server's Settings → Devices & pairing ("Pair a device", spec 03 API-13), which asks for the password first: creating a code needs a fresh authentication (D56). By API it is `POST /api/auth/confirm`, then `POST /api/devices/pairing`.
  - **Acceptance run.** Pair the Android app with a dev server over the LAN. With `http://<LAN address>:5280`, `/connect` asks for the private-`http://` confirmation. Cleartext traffic and mixed content are allowed since NA-11 (D50), not yet checked on a device.
- **A reset server (NA-07, D58, the owner's choice).** A remote server that was reset to an empty database answers `needsSetup`. The session guard checked that before anything native (spec 19 §5.2), so the app showed `/setup`, and setting the server up from there would not give the app a session. Now a native app whose active profile is remote treats `needsSetup` like a refused token: `/connect?reason=unauthorized`, the profile kept (spec 19 §9.1). The browser and the desktop app on `local` still go to `/setup`. `/connect`'s text already names a reset server. Tests: `session-guard.spec.ts` and the headless pairing scenario (above, "Reset server").
- **QR scanner (NA-07, the owner's choice of package).** `ZXing.Net.Maui` and `ZXing.Net.Maui.Controls` 0.10.4 (built for `net10.0-android36.0` and `-ios26.0`; they bring `ZXing.Net` 0.16.11 and AndroidX CameraX 1.4.2.3), referenced by `Otomo.App` for Android and iOS only.
  - **`ZxingQrCodeScanner`** (`src/Otomo.App/QrCodeScanning.cs`, registered with `UseBarcodeReader()` in `MauiProgram` under `#if ANDROID || IOS`; Windows keeps `NoQrCodeScanner`).
    - It asks for the camera permission (Essentials `Permissions.Camera`) when the user scans; denied gives `null`.
    - It shows `QrScanPage` modally on the window's page: the camera (`CameraBarcodeReaderView`, QR codes only), a hint and Cancel, plain MAUI controls in English like the other native screens.
    - The first QR code whose text passes `ScannedText` (1–4,096 characters, `Otomo.App.Shared/Platform`, the bridge's rule too) ends the scan; longer codes are skipped and scanning goes on.
    - Cancel, the back button, the page disappearing or the bridge call's cancellation close the page with `null`. One scan at a time: a second call while the page is open gives `null`.
    - It logs only whether a code was read, never the text (D16).
  - **Permissions.** Android: `CAMERA` and `android.hardware.camera` with `required="false"` (the app installs without a camera and pairs by URL and code). iOS: `NSCameraUsageDescription`.
  - **Checked on Linux (2026-12-16).** `scripts/test-native-linux.sh` (debug builds): 91 checks passed, among them the pairing scenario with the reset server (37 when run alone), and 36 in the sharing phase.
  - **Checked here.** The Android head builds with zero warnings (`dotnet build src/Otomo.App -f net11.0-android`). The debug APK has the `CAMERA` permission, the camera as an optional feature and CameraX. `ScannedTextTests` passes. Not run: a scan on a device (guide §2.3, §3.4, §3.5) and the iOS head, which does not build on Linux.
  - **While the app lock is on (D43).** The scanner page is a modal above `MainPage`, so the lock cover does not hide it. The page shows only the camera; the SPA is not visible behind it.
- **For NA-08 and NA-11 (NA-07).**
  - **NA-08: pairing links.** NA-08 makes `otomo://pair?url=…&code=…` open `/connect` with the link's URL and code filled in, never pairing without the user. `/connect` reads only `reason` today. `lib/native/pairing.ts` is the parser to reuse, and the native side keeps checking the URL and code.
  - **NA-11, "Allow other devices to connect".** It makes the desktop a server that phones pair with through the same `addProfileByPairing`. A LAN address over `http://` goes through D41's confirmation; a Tailscale `100.64/10` address is private too. NA-11 also needs:
    - The embedded server to accept device tokens from other machines (spec 03).
    - `PublicBaseUrl` for the QR payload.
    - A decision on what `ReleaseAsync` means for a desktop that serves other devices. Today, switching the desktop to a remote profile stops its embedded server unless keep-running is on.
- **Scope (NA-08).**
  - **Built here, in `Otomo.App.Shared` with unit tests:**
    - `WebHost/DeepLink` reads `otomo://open?route=…` and `otomo://pair?url=…&code=…` (spec 03 §5.6) and rebuilds a pairing link from its checked parts. `WebHost/DeepLinkRouter` keeps the latest link until the page has loaded and then sends its route through `onDeepLink`. `IOtomoWebHost` gains `PageState` and `PageStateChanged` for that.
    - `Files/ServerFileDownloader` and `Files/SafeFileNames` download the file of a `fileId` share; `NativeBridgeTarget.ShareAsync` downloads first and hands `IShareSheet` the file (`ShareContent.File`).
    - The MAUI Essentials adapters `EssentialsExternalLauncher`, `EssentialsShareSheet` and `EssentialsFilePicker`, registered as defaults by `AddOtomoApp`, and `ProcessFolderLauncher` (`explorer.exe`, `open`), registered by `AddOtomoEmbeddedServer`.
    - The stand-ins `ExternalLauncherStub`, `ShareSheetStub`, `NativeFilePickerStub` and `FolderLauncherStub` are removed. `LocalNotificationsStub` and `NoAppBadge` stay the defaults where a platform has no code yet.
  - **Built here, in the Linux head (checked headless, no unit tests: the head has no test project):** `LinuxDeepLinks` with `Program.Main` (the launcher and the actions `app.deep-link` and `app.show`), `GioLocalNotifications`, `GtkExternalLauncher`, `GtkFolderLauncher`, `LinuxShareSheet`, `GtkFilePicker`, `GtkThread` (GTK work on the GTK thread) and `Packaging/io.otomo.app.desktop`. `WebViewBridgeHost` reports the page state from WebKit's `load-changed`.
  - **Built here, in the SPA:** `lib/native/native-events.ts` (notifications while unfocused, deep links as navigation), `/connect?pair=`, the error code `download_failed`, and a contract check for a `fileId` share (spec 19 §9.1).
  - **Left to other tasks:** notifications, the badge and the registration and delivery of `otomo://` links on Windows, macOS, Android and iOS (see "Open for NA-08" below); installing the `.desktop` file and the URL types per package (NA-10); notifications that reach a suspended mobile app (NA-09, spec 15).
  - NA-08 stays open: its criterion is the manual checklist (`docs/guides/native-testing.md` §2.4, §2.5, §3) on every platform, and it has run headless on Linux only.
- **Decisions (NA-08, D42, the owner's choices).**
  - Deep links are routes. A pairing link becomes `/connect?pair=<link>` and pairs only when the user submits the form. A notification's click target is `otomo://open?route=<route>`, so a click is checked like any link.
  - A `fileId` share sends the file itself, downloaded from the active connection; a failed download is the new bridge error code `download_failed`. Linux has no share sheet: a file goes through a Save dialog, text, a URL or a title to the clipboard.
  - Linux uses GLib and GTK: `Gio.Notification`, a `Gio.Application` with `IsLauncher` to hand a link to the running instance, `Gtk.UriLauncher`, `Gtk.FileLauncher`, `Gtk.FileDialog`.
  - The other platforms get MAUI Essentials' `Launcher`, `Share` and `FilePicker` as defaults; their notifications and badge come with their own code.
- **Clarifications (NA-08).**
  - §6.4 "Clicking one deep-links to its route": a notification without a route only brings the window forward (`app.show` on Linux). A newer notification for the same route replaces the older one; on Linux its ID is a hash of the route.
  - §6.4 "when the app is not focused": the SPA's test is `document.hasFocus()`. On Linux that needs the web view to hold the window's keyboard focus, so `WebViewBridgeHost` gives it the focus whenever a page has loaded. Before, the page never had focus until a click: keys went nowhere and `hasFocus()` stayed false.
  - The SPA fits the event to the bridge's limits: the title on one line of at most 200 characters (`otomo` when empty), the body at most 2,000 characters, the route only when it is an app route. While there is no connection, it follows only `/connect` deep links.
  - `DeepLinkRouter` holds one link, the latest, until the page has loaded (WebKit's `load-changed` on Linux; the first bridge call with `HybridWebView`, which has not run yet), and logs only the kind of link, never its content.
  - Linux launcher: an `otomo:` argument that the app refuses is dropped. While an instance runs, nothing is sent and the process ends with exit code 2; otherwise the app starts without it. GirCore needs `Gio.Module.Initialize()` at the top of `Main`, since `Main` now uses GLib before the backend does. `GLib.SetApplicationName("otomo")` names the app in notifications.
  - Linux sharing: the Save dialog ("Save a copy") offers the file's name in the home folder. The file is copied there with the user's usual mode, and the downloaded copy is deleted whether or not the user saved. Dismissing the dialog resolves.
  - Linux file dialog: the accept list becomes one filter of suffixes and MIME types, offered first, plus "All files". The dialog starts in the folder of the last pick of the run, else in the home folder. One dialog at a time: a second call answers `cancelled`. Only regular local files can be attached; anything else answers `upload_failed` before an upload starts.
  - Downloads for sharing: at most 1 GiB, into a new `otomo-share-*` temporary folder with the file at 0600. The file name is the server's, made safe (`SafeFileNames`: the last path segment, no control or reserved characters, no leading dots, at most 200 bytes). Earlier folders are deleted at the next download and when the app quits.
  - Linux logs name the scheme and host of an opened URL (no host for `mailto`), never a notification's title, text or route.
- **Checked on Linux (NA-08).** Headless, 2026-12-15, GTK 4.24.2, WebKitGTK 2.54.3, GLib 2.90.2, .NET 11.0.101 SDK; stand-ins as below, wtype 0.4, PyGObject 3.58.1.
  - `scripts/test-native-linux.sh` (debug builds): 82 checks passed, 22 of them NA-08's (scenarios 8 and 9 and "Open data folder" in scenario 3). `--publish` (Release, .NET hidden): 92 passed.
  - The contract page: 30 passed and 4 skipped; with `?sideEffects=1` all 34. Its file dialog was dismissed with Escape, and its `openExternal` and notification went to the stand-ins.
  - **Notifications.** `notify` reached the notification server through GLib's freedesktop backend: app name `otomo`, hint `desktop-entry` `io.otomo.app`, a `default` action. A second notification for the same route replaced the first (`replaces_id`). A simulated click (`ActionInvoked`) opened the route in the SPA. `document.hasFocus()` was true with the window in front, false with it on another workspace, and true again after; before the web view took the focus, it was always false.
  - **Deep links.** A second launch with `otomo://open` handed the link to the running app and ended with exit code 0 in 0.1 s, starting no server. `gio open 'otomo://pair?…'` went through the installed `.desktop` file and opened `/connect` with the address, code and name filled in. `?pair=` was gone from the address, and nothing was paired. A refused link (`route=//evil.example`) ended with exit code 2 and changed nothing. Launched with `otomo://open` or `otomo://pair`, the app started its server and opened the route once the page had loaded.
  - **Opening outside the app.** `openExternal` with `https` and `mailto` and a `target="_blank"` link to another site (activated with Return) reached the default handler. A `file:` URL answered `invalid_argument`. "Open data folder" on the error screen opened the data folder.
  - **Files.** `pickAndUploadFiles` opened `Gtk.FileDialog`. A path typed into it was uploaded to the active server, and the server returned the same content. Dismissing the dialog resolved with `[]`.
  - **Sharing.** A `fileId` share downloaded the file and saved it where the Save dialog was told, and the downloaded copy was gone afterwards. An unknown `fileId` answered `not_found` with no token in the message.
  - No token appeared in any log, in the stand-ins' records or in any other file under the work folder.
  - Other checks: `Otomo.App.Shared.Tests`: 422 passed. The web unit, component, browser-service and e2e tests passed (269, 25, 47).
  - Not checked: a real notification daemon or desktop (GNOME, KDE) and the portal backends (OpenURI, FileChooser, Notification) in a sandbox; X11; a real `notification.created` from the server reaching `notify` (the SPA's rule is covered by unit tests, the native path headless); the clipboard's content after a text share; `HybridWebViewHost.PageState`; every other platform.
- **Test stand-ins (NA-08, test only, nothing ships).** The headless test (`docs/guides/native-testing.md` §4 items 5, 8, 12) uses a notification server on the private bus (`scripts/native-linux/notification-server.py`, Python with PyGObject) and a recorder that stands in for the browser, the mail program and the file manager (a private `.desktop` entry made the default by a private `mimeapps.list`; the test refuses to run unless `gio mime` picks it). It drives the file dialogs with `wtype`, keeping one idle virtual keyboard for the whole run. CI runners will need the `python3-gi` and `wtype` packages. The `.desktop` file is not a stand-in: it ships with NA-10.
- **Open for NA-08 on Windows, macOS and iOS** (Android: built and run on the emulator, below, "Android (NA-08, D59)"). Each platform needs the §2.4, §2.5 and §3 checklist run, and:
  - **Windows.**
    - Notifications: `ILocalNotifications` with the Windows App SDK's `AppNotificationManager` (it works unpackaged), its click argument handed to `DeepLinkRouter`.
    - Badge: no badge API without package identity, so the badge stays `NoAppBadge` until MSIX (NA-10).
    - `otomo://`: written (D62, "Windows packaging" below): the zip's HKCU registration, the MSIX's protocol, single instance with `RedirectActivationToAsync`. CI checks the registration and the hand-over of a second start; a link reaching the page needs a PC.
    - First runs of the Essentials `Launcher`, `Share` (needs the window handle) and `FilePicker` (extensions only), and of `ProcessFolderLauncher`.
  - **macOS.**
    - Notifications: `UNUserNotificationCenter` (needs a signed bundle and the user's permission), its response handed to `DeepLinkRouter`.
    - Badge: `NSApp.DockTile.BadgeLabel`.
    - `otomo://`: `CFBundleURLTypes` in the bundle (NA-10) and the URL Apple event in `MacOSMauiApplication`.
    - First runs of the Essentials adapters on the AppKit backend (maui-labs may not implement all three: check), and of `ProcessFolderLauncher` (`open`).
  - **iOS.**
    - Notifications: `UNUserNotificationCenter` with a permission request; its response is handed to `DeepLinkRouter`.
    - Badge: `UNUserNotificationCenter.SetBadgeCount` (iOS 16+).
    - `otomo://`: `CFBundleURLTypes` and `OpenUrl` in the app delegate.
  - **Windows and iOS.** `HybridWebViewHost.PageState` (Loaded at the first bridge call) has to deliver a link the app was started with; it works on Android.
- **For NA-09, NA-10 and NA-11 (NA-08).**
  - **NA-09.** A notification tap and a link that resume a suspended app go through the same `DeepLinkRouter`. The app lock (§6.6) must hold a link until the device is unlocked: the router already keeps the latest one while the page is not loaded, and an unlock state would need to hold it too. On resume the SPA resyncs and gets `notification.created` again only for new events, so missed ones stay in the inbox.
  - **NA-10.**
    - Linux: install `src/Otomo.App.Linux/Packaging/io.otomo.app.desktop` as `io.otomo.app.desktop` (its name must equal the application ID, which notifications send as `desktop-entry`), with `Exec` pointing at the installed app and an icon named `io.otomo.app`. In an AppImage, the AppImage's own desktop file is this one.
    - Elsewhere: register `otomo://` in each package (MSIX protocol extension, `CFBundleURLTypes`).
    - Confirm the application ID first (NA-02): links, notifications and the desktop entry depend on it.
  - **NA-11.** The pairing QR code a desktop shows is an `otomo://pair` link. Opened on another desktop (from a browser or `xdg-open`), it now reaches `/connect` filled in, and on a phone the scanner does the same. `PublicBaseUrl` decides the `url` inside it.
- **Scope (NA-09).**
  - **Built here, in `Otomo.App.Shared` with unit tests:**
    - `Platform/IDeviceAuthenticator` (`IsAvailableAsync`, `AuthenticateAsync(reason)` → `Succeeded`, `Cancelled`, `Failed`, `Unavailable`) with the default `NoDeviceAuthenticator` (never available), registered with `TryAdd` like the other platform interfaces.
    - `Lifecycle/AppLock`: the setting, the states `Background`, `Unlocked` and `Locked`, the 5-minute rule, single-flight prompts and the change of the setting behind a prompt. `Lifecycle/AppLifecycle` attaches to the window's `Stopped`, `Resumed` and `Activated`, tells `AppLock`, sends the page the `resumed` message and opens the prompt on activation. `Lifecycle/AppLockView` is the native lock screen and cover.
    - `MainPage` waits for `AppLock.InitializeAsync` before it starts anything else, and covers whatever it shows (splash, error screen, web view) with the lock view while the lock says so; the web view stays loaded underneath.
    - `DeepLinkRouter` holds the latest link until the page is loaded and the app is unlocked. `NativeBridgeDispatcher` refuses the calls of `RefusedWhileLocked` with `locked`. `NativeBridgeTarget` gains `getAppLock` and `setAppLock`.
    - The injected script gains `onResume(handler)` and accepts the native message `{"type":"resumed","backgroundMs":n}`, with `n` a whole number from 0 to 2,592,000,000 (30 days; `NativeHostScript.ResumedMessage` clamps to it).
  - **Built here, in `Otomo.App` (compiles for `net11.0-android` with zero warnings; not run):** `Platforms/Android/AndroidDeviceAuthenticator` with the platform `BiometricPrompt` (API 30+: `BIOMETRIC_WEAK | DEVICE_CREDENTIAL`; API 29: `setDeviceCredentialAllowed`; below 29 never available; available when `KeyguardManager.isDeviceSecure`), registered in `MauiProgram` for Android; the `USE_BIOMETRIC` permission in `AndroidManifest.xml`.
  - **Built here, in the SPA (spec 19 §9.1):** `RealtimeHub.resume` and `setVisible`, `lib/realtime/resume.ts`, the refetch on `resynced` in the app layout, the bridge methods `getAppLock`, `setAppLock` and `onResume` with the error code `locked`, the Settings section "This device", and contract checks for the three methods.
  - **Not written:** the iOS authenticator (`LAContext`, `NSFaceIDUsageDescription`): the iOS head does not build on Linux, and the CI's iOS job has never run, so it is left to its own task (see "Open for NA-09" below). Windows, macOS and Linux need nothing: they never lock (D43), and the SPA's resume path works there through `visibilitychange`.
  - NA-09 stays open: its criterion ("background 10 min → resume shows fresh data") needs a phone. Linux shows only SignalR's own reconnect and the refetch after the resync; the SPA's resume path does not run there (below).
- **Decisions (NA-09, D43, D44, the owner's choices).**
  - The app lock locks on every cold start while it is on, and after 5 minutes or more between `Window.Stopped` and `Window.Resumed`; losing focus is not background. The 5 minutes are fixed.
  - If the device credential was removed, the app unlocks and turns the setting off.
  - While not unlocked, the bridge answers `locked` to `addProfileByPairing`, `switchProfile`, `removeProfile`, `scanQrCode`, `pickAndUploadFiles`, `share`, `openExternal` and `setAppLock`; `getConnection`, `listProfiles`, `notify`, `setBadgeCount` and `getAppLock` stay allowed.
  - With the lock on, the app is covered while in the background (the app switcher shows the cover). No `FLAG_SECURE`, and notifications keep their content.
  - The setting is changed in a native-only Settings section "This device" (NA-11's desktop settings go there too), always behind the device prompt.
  - Resume is one SPA-wide path (browser and apps): a dead or waiting connection is replaced at once; after 30 s or more hidden a connected one is checked with `SetPresence` within 5 s. Presence is cleared while the page is hidden. Every `resynced` invalidates every query.
- **Clarifications (NA-09).**
  - §6.6 "on resume after 5 minutes in the background": "background" is MAUI's portable `Window.Stopped` (Android `OnStop`, iOS did-enter-background) until `Window.Resumed`, measured as the larger of the wall-clock and monotonic intervals (Android's monotonic clock stops in deep sleep); a wall clock that went backwards locks. The prompt opens on `Window.Activated` (the window can take input), not on `Resumed`.
  - A cancelled prompt leaves the lock screen with an Unlock button and does not reopen by itself until the app has been in the background again. A failed attempt (a wrong fingerprint the system gave up on) stays locked. Only one prompt runs at a time.
  - Turning the setting on or off needs the device prompt, with the reason "Turn on the app lock" or "Turn off the app lock"; setting the value it already has asks nothing and resolves. The unlock prompt's reason is "Unlock otomo". The lock screen's text is English, like the splash and error screens (§7).
  - `AppLock` logs only its state and the prompt's result, never the reason or anything the platform returned.
  - The `resumed` message goes to the page on every return from `Stopped` that the page is loaded for, also while locked: it carries only a duration, and it lets the SPA reconnect behind the cover so the data is fresh at unlock.
  - §6.4 "on resume the SPA reconnects and resyncs": the hub does not wait for SignalR's own retry (up to 30 s) and does not trust a connection that says it is up after a long absence; see D44.
  - The GTK4 backend raises only `Activated`, `Deactivated` and `Destroying` on the window, never `Stopped` or `Resumed`, so on Linux `AppLock` never sees the background and the app sends no `resumed` message. In the browser the SPA's `visibilitychange` starts the resume path; in the Linux app it does not (below), and SignalR's own reconnect is what brings the data back.
- **Checked on Linux (NA-09).** Headless, 2026-12-15, the same versions as NA-08 (GTK 4.24.2, WebKitGTK 2.54.3, sway 1.12, .NET 11.0.101 SDK).
  - `scripts/test-native-linux.sh` (debug builds): 86 checks passed, 4 of them NA-09's (scenario 10). `--publish` (Release, .NET hidden): 96 passed. The contract page: 34 passed and 4 skipped; with `?sideEffects=1` all 38 (desktop: `getAppLock` not available, `setAppLock(true)` `unsupported`).
  - **The page is never hidden.** WebKitGTK kept `document.visibilityState` `visible`, and fired no `visibilitychange`, with the window on another workspace, in sway's scratchpad and with the output disabled; only `document.hasFocus()` changed. So in the Linux app the SPA's resume path (D44) does not run, and presence is not cleared while the window is away. The scenario records this and would run the hidden-page checks if the page ever were hidden; the page is never made to look hidden. A real desktop's minimized window is not checked (guide §3.1).
  - **A stalled server** (`SIGSTOP` on the embedded server, a socket that stays open with nothing answering): SignalR's own server timeout dropped the connection 15 to 30 s into the stall; after `SIGCONT` the hub reconnected within a second, with a new WebSocket, no reload, and the same server process. The resync refetched every open query, the preferences and notifications included (none in the 5 s before the stall), which only the global invalidation does.
  - No token appeared in any log or other file under the work folder.
  - Other checks: `Otomo.App.Shared.Tests`: 458 passed (19 `AppLock`, the `AppLifecycle`, router, bridge and script tests new). `otomo.slnx`: 1,296 of 1,298 passed; the two failures are on the known-flaky list (`SandboxdTerminalTests` vim, not installed; `WebhookTests` redelivery, which passed alone). The web unit and component tests (292), browser-service tests (25) and e2e tests (47) passed. `Otomo.App` for `net11.0-android` (Debug) builds with zero warnings, with the Android SDK and JDK 21 that `InstallAndroidDependencies` installs; it has not run.
  - Not checked: anything on a phone; `AppLifecycle` against real `Stopped`/`Resumed`/`Activated` events (unit tests drive it); `AppLockView` on screen (the lock never engages on Linux); the SPA's resume path in the app (it ran only in unit tests).
- **Open for NA-09 on Android and iOS.** Run guide §2.6 on each, and:
  - **The acceptance run** (both): a phone paired with a server (NA-07's open Android pairing run comes first), the app in the background for 10 minutes while another device changes data, then back: the change is there without a reload. Record whether Android's WebView and WKWebView fire `visibilitychange` on background and return, and whether the old WebSocket was dead or alive on return.
  - **Android.** A first run of `AndroidDeviceAuthenticator` on API 29 and 30+, with a fingerprint and with no screen lock (with only a PIN it ran on the API 37 emulator: below, "Android (NA-08, D59)"); that MAUI raises `Stopped`, `Resumed` and `Activated` in that order on `OnStop`, `OnRestart`/`OnStart` and `OnResume`; that the recents screen shows the cover: the cover is set on `Stopped`, and if Android takes its thumbnail earlier (at `OnPause`) the content shows, and the cover has to move to `Deactivated` while the lock is on. NA-08's link delivery (intent filter, `OnNewIntent` → `DeepLinkRouter`) is needed for the "a link waits until unlocked" check on a device.
  - **iOS** (own task, needs a Mac): an `IDeviceAuthenticator` with `LAContext` and `LAPolicy.DeviceOwnerAuthentication` (`CanEvaluatePolicy` for availability; `LAError.UserCancel`/`SystemCancel`/`AppCancel` → `Cancelled`, `PasscodeNotSet` → `Unavailable`), registered in `MauiProgram` under `#if IOS`; `NSFaceIDUsageDescription` in `Platforms/iOS/Info.plist`; and the app switcher snapshot (taken after did-enter-background: check the cover is in it).
  - **HybridWebView** (Windows and iOS): `HybridWebViewHost.PageState` decides whether the `resumed` message is sent; it works on Android (NA-08).
- **For NA-10 and NA-11 (NA-09).**
  - **NA-10.** The Android manifest already has `USE_BIOMETRIC`. The iOS bundle needs `NSFaceIDUsageDescription` (with the iOS authenticator above). No other permission or entitlement.
  - **NA-11.** The desktop settings (`getDesktopSettings`/`setDesktopSettings`) go into Settings → "This device" (`components/settings/device-settings.svelte`), which is already native-only; on desktops the app lock there is shown off and disabled. The app lock is mobile only; a desktop that serves other devices does not lock.
- **Scope (NA-10).**
  - **Built and checked on Linux:**
    - The application ID `io.otomo.app`, now final, and a placeholder app icon (D45).
    - Version numbers computed from `Version` in `Otomo.App.Heads.props`, with `OtomoCheckAppVersion` (D46). This settles NA-02's "`ApplicationVersion` `1` until the release workflow sets it".
    - `scripts/package-linux.sh` (the AppImage, D45) with `--fetch-tools`.
    - `scripts/package-android.sh` (APK, and the AAB with the release keystore; signing from the environment only, D46).
    - `scripts/test-packaging.sh` and `scripts/test-native-linux.sh --appimage <file>`.
    - Android: the `MauiIcon` and the manifest's `android:icon`/`roundIcon`; Release builds for `android-arm64` and `android-x64`.
  - **Written only; they compile only in CI rows that have never run (iOS, macOS, Windows):**
    - iOS `Info.plist`: `XSAppIconAssets` (the `MauiIcon`), `CFBundleURLTypes` for `otomo`, `NSFaceIDUsageDescription` (for the authenticator NA-09 left to its own task).
    - macOS `Info.plist`: `CFBundleURLTypes` for `otomo`.
    - Windows `Platforms/Windows/Package.appxmanifest`: MAUI's template with the identity from `ApplicationId`, `MinVersion` 10.0.19041.0, and the `windows.protocol` extension for `otomo`. It is used only by an MSIX build (`-p:WindowsPackageType=MSIX`); the default build stays unpackaged.
    - The `MauiIcon` for iOS and Windows (the same item as Android's).
  - **Left to their own tasks:**
    - Windows packaging: the MSIX build and its signing with `WINDOWS_CERT_*`, the zip with `HKCU\Software\Classes\otomo` registration, single instance (NA-08).
    - macOS packaging: where the `.app` keeps `server/` (NA-06), the icon (whether Resizetizer serves the AppKit head is unknown), ad-hoc signing, Developer ID signing and notarization with `APPLE_*`, zip or dmg.
    - iOS packaging: the IPA to TestFlight, only with the Apple secrets.
    - Delivering `otomo://` links on Android, iOS, macOS and Windows: the handlers are NA-08's, and Android's intent filter goes with its `OnNewIntent`.
    - Flatpak (D45).
  - **Left to DP-06:** `release.yml`, which calls the two scripts with the tag's version and the release secrets, adds `SHA256SUMS`, and links `docs/guides/installing-apps.md` from the notes (spec 22 §9.1).
  - NA-10 stays open. Its criterion is a tagged release run of DP-06 that produces installable packages, and only Linux and Android have packaging so far.
- **Decisions (NA-10, D45, D46, the owner's choices).**
  - The application ID is `io.otomo.app`. The icon is a placeholder ring on `#3665E4`.
  - Linux ships an AppImage of the publish folder, without system libraries, made by a pinned `appimagetool` 1.9.1 and type 2 runtime 20251108. No AppStream, zsync or GPG signature; Flatpak later. Since spec 24 (D68) `vpk` makes the AppImage, with the app in `usr/bin` and its own runtime.
  - Android ships an APK always and an AAB only with the release keystore, for arm64 and x64. Without the keystore the APK is debug-key signed.
  - Version codes are `((M×100+m)×100+p)×100+s`.
  - Secrets come from a `release` GitHub environment, under the names D46 lists.
  - A new install guide, `docs/guides/installing-apps.md`, says what unsigned packages show.
- **Clarifications (NA-10).**
  - **§6.7 "unsigned by default".** Android cannot install an unsigned APK. Without the release keystore the APK is signed with the build machine's .NET Android debug key and named `-debugkey`. Linux is not signed. macOS "ad-hoc signed by default" stays as §6.7 says, for its own task.
  - **"APK (and AAB)".** The AAB is built only with the release keystore: it is for Google Play, and Play needs the upload key.
  - **Version codes.** `0.1.0` is 10099 (`Directory.Build.props`), `1.2.3-rc.4` is 1020304. The version shown on iOS and macOS, and in MSIX, is `M.m.p` without the prerelease. Android's `versionName` is the same.
  - **Desktop entry.** `Categories` is now `Development;` only: `desktop-file-validate` hints that two main categories show the app twice in menus.
  - **The AppImage's entry.** It keeps `Exec=otomo %u` and gains `X-AppImage-Version`; integration tools rewrite `Exec` to the file. The headless test installs it that way.
  - **File modes.** The AppImage keeps the publish folder's files and modes: compared on the mounted image, a 0750 folder and a 0600 file stay so. `--appimage-extract` creates every folder 0755, so a comparison on an extracted copy would be wrong.
  - **Where the mount goes.** Each start of the AppImage mounts it read-only under `TMPDIR` (`.mount_otomo-*`) and sets `APPDIR` and `APPIMAGE` for the app; the app's own paths (`AppContext.BaseDirectory`, `server/linux-x64/`) are inside the mount.
  - **Keep running (§5.4).** A kept server runs from the mount of the launch that started it. That mount stays until the server ends, and the next launch, from a new mount, reconnects to the server by process name (NA-05) and stops it when the setting is off.
  - **AppImageLauncher.** Where it is the binfmt handler (as on the machine that ran NA-10), every start of an AppImage goes through it, and without `APPIMAGELAUNCHER_DISABLE=1` it asks in a dialog on the user's desktop. Then the app is a child of the launched process, not that process: the headless test takes the descendant that runs `usr/lib/otomo/Otomo.App.Linux`. With a plain type 2 runtime this has not been seen.
  - **Signing secrets.** For a PKCS12 keystore, `ANDROID_KEY_PASSWORD` is the store password: keytool ignores a separate key password for PKCS12, and jarsigner (which signs the AAB) then fails.
  - **The MSIX manifest's publisher.** `CN=otomo` is a placeholder. A signed MSIX needs the certificate's subject there, which the Windows packaging task sets from `WINDOWS_CERT`. MAUI may also put `ApplicationVersion` into the version's fourth part, which allows at most 65535; that is to check there too (D46).
- **Checked on Linux (NA-10).** 2026-12-15. GTK 4.24.2, WebKitGTK 2.54.3, .NET 11.0.101 SDK, Microsoft.Android.Sdk.Linux 37.2.65, Android build-tools 37.0.0, JDK 21, appimagetool 1.9.1, type 2 runtime 20251108.
  - **Packages.** The publish folder is 409 MB. From it:
    - The AppImage, `otomo-0.1.0-x86_64.AppImage`: 152,869,368 bytes (146 MB). It is built in about 8 s.
    - The debug-key APK, `otomo-0.1.0-android-debugkey.apk`: 34,632,072 bytes. Package `io.otomo.app`, `versionCode` 10099, `versionName` 0.1.0, label "otomo", the adaptive icon, `arm64-v8a` and `x86_64`, APK signature schemes v2 and v3.
    - The release-signed APK and AAB: built by the packaging test with a throwaway key in its work folder, which it deletes (their sizes were not kept).
  - **`scripts/test-packaging.sh`.** 48 checks passed:
    - Version numbers: 6 values, the check passing `0.1.0` and refusing 6 bad forms.
    - The AppImage of a stand-in publish folder: its layout, files and modes on the mount, the desktop entry (valid, the source's plus `X-AppImage-Version`), the icons, a start through `AppRun` with a link argument, no mount left, and four refusals.
    - Android: a partial set of signing variables stops the build, as does bad base64, leaving no keystore behind. The debug-key APK. With a JKS keystore: an APK and an AAB signed with that key, the decoded keystore deleted, and no password in the build output, the packages, `obj/Release` or `bin/Release`.
  - **`scripts/test-native-linux.sh --appimage artifacts/packages/otomo-0.1.0-x86_64.AppImage`.** 100 checks passed, every `--published` scenario except the missing server:
    - Each app launch ran from its own mount under the test's `TMPDIR`, started the server from the image, and loaded `libcoreclr.so` from the image and nothing from a .NET installation.
    - The mount went away with the app and its server.
    - Keep running worked across two mounts.
    - The AppImage's desktop entry, installed with `Exec=<file> %u`, made `gio open otomo://pair…` reach the running app with `/connect` filled in.
    - No token was in any log or file.
  - **The other runs and builds.**
    - `scripts/test-native-linux.sh`: 86 checks passed (Debug).
    - `--publish`: 96 checks passed (a fresh Release publish with the new version numbers).
    - The Android head builds with zero warnings in Debug and in Release.
  - **Not checked:**
    - A real desktop: menus, icon, AppImageLauncher or Gear Lever integration, GNOME and KDE.
    - A system without FUSE (`--appimage-extract-and-run`). Rehearsed 2026-12-17 in a container, below.
    - An older distribution (the oldest GTK 4.12 and WebKitGTK 6.0 systems). Ubuntu 24.04 (GTK 4.14) rehearsed 2026-12-17 in a container, below.
    - The aarch64 AppImage, and the APK on a phone or emulator.
    - Every iOS, macOS and Windows change, none of which has been compiled.
- **Open for NA-10 per platform.**
  - **Linux:**
    - The manual items of `docs/guides/native-testing.md` §3.1 on a real desktop.
    - Start the aarch64 AppImage on an aarch64 machine (built and checked statically: below, "aarch64 AppImage (NA-10)").
    - A run on the release runner.
  - **Android:**
    - Install the APK on a phone (the debug APK for `android-x64` installs and runs on the emulator).
    - Check that a release-signed build updates over itself with its profiles kept (§3.4).
  - **Windows:** installing the MSIX (unsigned with `-AllowUnsigned`, and signed with a real `WINDOWS_CERT_*`), SmartScreen on the zip, and the app on a PC (below, "Windows packaging").
  - **macOS:** opening the ad-hoc zip on a Mac (Gatekeeper), and a Developer ID build with notarization once the `APPLE_*` secrets exist (below, "macOS packaging").
  - **iOS:** its packaging task with an Apple account. The `Info.plist` entries above await the first CI build.
  - **All:** DP-06's release run, which is NA-10's criterion.
- **macOS packaging (NA-03, NA-06, NA-10, D61).** 2026-12-17.
  - **Web host.** `Platforms/MacOS/WebViewBridgeHost.cs` with its own `WKWebView` (`BridgeWebView` and a `MacOSViewHandler`, since the backend's `WebViewHandler` makes its own): the SPA from the URL scheme `app` on host `0.0.0.1` (`WKURLSchemeHandler`, with the CSP on documents), JS → .NET through `WKScriptMessageHandlerWithReply` (main frame on an allowed origin only), the user script at document start in the main frame, links to other sites through `IExternalLauncher`. Written against the macOS 27.2 bindings and compiled in CI; it has not shown a page to a person.
  - **Embedded server.** `~/Library/Application Support/otomo`; closing the window quits the app, and Quit, `SIGTERM` and `SIGINT` go through `applicationShouldTerminate:`, which waits for `EmbeddedServerManager.QuitAsync`.
  - **Package.** `scripts/package-macos.sh` publishes (`publish-desktop.sh osx-arm64`), signs inside out (ad-hoc without secrets; Developer ID, hardened runtime and notarization with all six `APPLE_*`) and zips with `ditto`. `scripts/test-macos-app.sh` checks the zip and starts the app once in the native job's macOS row: the server answers `/health/ready`, `SIGTERM` stops both. The zip is uploaded as the artifact `macos-app` (7 days).
  - **Not checked:** a Mac with a person (the window, the SPA, Gatekeeper), Developer ID signing and notarization (no secrets), the x64 build, deep links and notifications (NA-08).
- **Windows packaging (NA-06, NA-08, NA-10, D62).** 2026-12-17.
  - **Start.** `Platforms/Windows/Program.cs` replaces the XAML entry point: single instance by `AppInstance` (a later start redirects its activation, with or without a link, and exits), the startup link to `DeepLinkRouter` after `OnLaunched`, and the embedded server quit after the XAML application has ended. `CommandLineLinks` and `WindowsProtocolRegistration` (shared, tested on Linux) split the redirected command line and give the HKCU values the zip writes at every start.
  - **Packages.** `scripts/package-windows.sh` (Git Bash): the zip from `publish-desktop.sh win-x64`, then the MSIX from the same server (`OtomoMsixServerDir`), self-contained, version `M.m.p.s`, publisher from `OtomoMsixPublisher` (the certificate's subject, or the unsigned OID), signed with `signtool` when both `WINDOWS_CERT_*` exist. `scripts/test-windows-app.sh` checks both in the native job's Windows row: the zip's app registers `otomo://` for the user, starts its server (`/health/ready`), hands a second start with a link over and exits it, and stops the server when its window is closed; the MSIX's manifest, contents and signature state are read, but it is not installed. Both are uploaded as the artifact `windows-app` (7 days).
  - **Not checked:** installing the MSIX, its protocol activation and the redirected-data folder; SmartScreen; WebView2 showing the SPA (`HybridWebViewHost`); notifications and the badge (NA-08); win-arm64.
- **For DP-06 and NA-11 (NA-10).**
  - **DP-06.** It runs the scripts (spec 22 §9.1): `publish-desktop.sh` and `package-linux.sh` on Linux, and `package-android.sh` with the release environment's secrets. It also writes `SHA256SUMS` and links the install guide.
  - **NA-11.** A desktop that serves other devices from an AppImage serves them from the mount of the launch that started the server. With keep-running, that mount outlives the app, as checked.
- **Scope (NA-11).** The owner chose every recommendation of the scope proposal. In this task:
  - the server change of spec 03 (D47);
  - the desktop settings and sharing in the embedded server manager (D48);
  - address detection;
  - the bridge methods (D49);
  - the SPA's section in Settings → This device, with a password form and the pairing dialog;
  - Android's cleartext config (D50);
  - the headless Linux check.

  Left to other tasks:
  - a full Settings → "Devices & pairing" page (spec 20 §6.1: listing and revoking devices, pairing from a browser);
  - iOS App Transport Security for `http://` servers (the iOS head's own task);
  - a QR code from the server's own UI in server mode.
- **Decisions (NA-11).** D47 (the embedded token only from loopback clients; no forwarded headers in embedded mode),
  D48 (sharing), D49 (the bridge methods and the UI), D50 (Android cleartext). New glossary terms: desktop settings,
  sharing, network address.
- **Where it lives (NA-11).**
  - Server:
    - `Auth/EmbeddedTokenHandler.IsLoopbackClient` (an IPv4-mapped address counts as its IPv4 form; no address counts
      as not loopback);
    - `OtomoServer` (`UseForwardedHeaders` in server mode only);
    - `Hosting/CommandLine` (`--public-base-url`);
    - `StartupService` (the warning).
  - App:
    - `EmbeddedServer/EmbeddedServerJson.cs` (`DesktopSettings`, and `EmbeddedServerInfo` with `allowOtherDevices` and
      `publicBaseUrl`);
    - `EmbeddedServerManager` (`Sharing`, `GetSettingsAsync`, `ApplySettingsAsync`, `OwnerHasPasswordAsync`);
    - `LoopbackPorts.IsFreeOnAllInterfaces`;
    - `EmbeddedServerClient.OwnerHasPasswordAsync`;
    - `DesktopSettingsService.cs` (`IDesktopSettings`: `EmbeddedDesktopSettings` on desktops, `NoDesktopSettings`
      elsewhere; `CheckPublicBaseUrl`);
    - `Platform/INetworkAddresses.cs` and `NetworkAddressRule.cs` (`SystemNetworkAddresses` from the BCL's
      `NetworkInterface`);
    - `NativeBridgeTarget.GetDesktopSettingsAsync` and `SetDesktopSettingsAsync`.
  - Android: `Platforms/Android/Resources/xml/network_security_config.xml` and the `MixedContentMode` mapping in
    `MauiProgram`.
  - SPA: spec 19 §9.1.
- **Clarifications (NA-11).**
  - **What "fixed port" means.** The port is a setting (default 5280, 1024–65535), used only while sharing; without
    sharing the server keeps a loopback port as before.
  - **Turning sharing on needs the local server running.** The password check asks the running embedded server. If
    "This computer" is not the active profile, `setDesktopSettings` answers `not_connected`. Turning it off, and every
    other change, works without it and is saved for the next start.
  - **`publicBaseUrl` is required while sharing.** It must be `https://`, or `http://` to a private IPv4 address on the
    same port with no path (D41's private ranges, Tailscale's `100.64/10` included). It need not be one of the detected
    addresses, because a VPN or a second network can have others. The SPA preselects the first detected address and
    warns when the saved one is no longer this computer's.
  - **Restart rules.** A restart keeps the token and does not count toward the crash budget. A kept server is
    reconnected only if its `embedded.json` matches the settings (sharing, port, address); otherwise it is shut down
    with its token and started again.
  - **`ReleaseAsync` is unchanged** (NA-07's open point). A desktop that switches to a remote profile stops serving
    other devices unless keep-running is on.
  - **The app reloads.** When sharing moves the server to the fixed port, `MainPage` loads the SPA again (its URL
    changed). The settings form remembers its route, and the root layout returns there (spec 19 §9.1). Turning sharing
    off keeps the port, if it is free, so the page does not reload.
  - **Interface names** shown in the SPA are cut to letters, digits and `-_.:@ ` (32 characters), because they come
    from the OS (D16).
- **Checked on Linux (NA-11).** 2026-12-15, same versions as NA-10.
  - **.NET tests.**
    - `Otomo.Server.Tests` `EmbeddedModeTests`: the embedded token over 9 client addresses (only the loopback forms
      accepted), shutdown from another machine refused, a device paired from another address, `X-Forwarded-For`
      ignored in embedded mode, `--public-base-url`, and the pairing link's URL.
    - `Otomo.App.Shared.Tests`: sharing and restarts, settings and the password check, address rules, the bridge
      methods with their argument checks and the JSON shape, and the client's `hasPassword`.
  - **vitest:** the bridges, the server settings section, the pairing dialog, the QR code, the return route and the
    contract checks.
  - **The headless sharing phase** (`scripts/test-native-linux.sh`, scenario 8, in a private network namespace with
    10.77.0.1 on `lan0` and 100.100.77.1 on `ts-test0`, docs/guides/native-testing.md §4 item 15):
    - Sharing off: loopback only. The SPA asks for a password first, then the server moves to `0.0.0.0:5280` with
      `--public-base-url` and the same token, and the page comes back to the settings.
    - The embedded token is refused over both addresses (also with `X-Forwarded-For: 127.0.0.1`), and so is
      shutdown.
    - The pairing dialog's code, address, link and QR code (read back with `zbarimg`).
    - A client pairs over 10.77.0.1. Its device token works over both addresses for REST and SignalR.
    - Keep running: the shared server outlives the app and is reconnected.
    - Both turned off: loopback only again, and the client is refused.
    - Port 5280 taken: `portInUse` on loopback, and sharing starts once the port is free.
    - No token, password or code in any file or log.
  - **Runs:** every run had both phases, the main one and sharing.
    - `scripts/test-native-linux.sh` (Debug): 86 and 36 checks passed.
    - `--publish`: 96 and 36 passed.
    - `--appimage` on a fresh `scripts/package-linux.sh linux-x64` build (152,893,944 bytes): 100 and 36 passed.
    - `dotnet test --solution otomo.slnx`: 1,307 of 1,312 passed and 3 were skipped. The 2 failures are on the known
      list: the vim terminal test (vim is not installed) and the webhook redelivery test, which passed when run alone.
    - `Otomo.App.Shared.Tests`: 524 passed.
    - Web: vitest 310 and the node tests 25; Playwright e2e 47 (the root layout changed).
  - **Android:** the head builds with zero warnings. The generated resources hold `network_security_config.xml`, and
    the merged manifest points to it.
- **Open (NA-11), the criterion.**
  - Pair the Android app with a desktop over a real LAN (docs/guides/native-testing.md §2.3a). That covers:
    - the firewall prompts of Windows and macOS and a Linux host firewall;
    - Wi-Fi client isolation;
    - D50's cleartext and mixed-content settings on a device;
    - the camera scanner (ZXing.Net.Maui, NA-07).
  - Both settings changed from the SPA on Windows and macOS. Neither has been built. The address rule uses the BCL
    there; whether Windows reports a Wi-Fi adapter's gateway as expected is unchecked.
  - iOS needs its own App Transport Security exception for `http://` servers before it can pair with a desktop.
- **Passkeys and pairing in the apps (spec 03 API-11, API-13).** The bridge's `passkeysSupported` is `false` in the MAUI
  bridge and `createPasskey`/`getPasskey` reject with `unsupported` without calling the host (D57); the contract page
  checks that. Settings → Sign-in & passkeys lists, renames and removes passkeys in the apps and points to a browser for
  adding one. Settings → Devices & pairing works in the apps too; creating a pairing code asks for the password first
  (D56) on a remote server. The desktop app's embedded token always counts as fresh (D35), so on its own server the
  pairing dialog, also in Settings → This device, shows the code at once.
- **Android (NA-08, D59, the owner's choices).** 2026-12-17.
  - **Shared, with unit tests** (`Otomo.App.Shared`):
    - `Platform/LocalNotificationIds`: the notification tag per route, moved from the Linux head, which now uses it too.
    - `Platform/INotificationPermission` and `Platform/NotificationPermissionGate`: the notification permission gate (D59).
    - `WebHost/DeepLinkIntent`: which intent carries a link to open.
    - Tests: `NotificationPermissionGateTests` and `DeepLinkIntentTests`.
  - **Android head** (`Otomo.App`):
    - `Platforms/Android/AndroidLocalNotifications.cs`: `AndroidLocalNotifications` and `AndroidNotificationPermission`, the latter over Essentials' `Permissions.PostNotifications`.
    - `Resources/drawable/otomo_notification.xml`: the small icon, a ring.
    - `POST_NOTIFICATIONS` in the manifest.
    - `MainActivity` is `singleTask` and has the `otomo` intent filter.
    - The registrations in `MauiProgram`. The badge stays `NoAppBadge`.
    - No new package: `NotificationCompat` comes with `Xamarin.AndroidX.Core`, which was already a transitive dependency.
  - **Fixed after the first runs** (`Otomo.App.Shared`):
    - `HybridWebViewHost` sends `text/html` without a charset on Android. MAUI passes the header's value on as the MIME type and also sends the header, so the page showed as text.
    - `HybridWebViewHost.LoadAsync` sends the page to `/` when a profile becomes active after the first load. Before, pairing and switching profiles kept the old page and its CSP.
    - `MainPage` shows an empty view, not the web view, until the startup profile is decided, so the first `index.html` gets the active connection's CSP. Before, a link that started the app was lost: the first page had `connect-src 'self'`, its `/api/meta` failed, and it was replaced.
  - **Images and files (D60, the owner's choice).**
    - `web/src/lib/components/common/server-image.svelte` shows chat attachments and tool-call screenshots: `blob:` URLs and an in-app preview with a token, the old `<img>` and link in the browser.
    - In native apps, a non-image attachment in `user-message.svelte` is a button that calls `share({ fileId })`.
    - Tests: `server-image.svelte.spec.ts` (5).
  - **Checked on the emulator.** D37 lists the versions. Scripts outside the repository drove the WebView over the DevTools protocol through `adb forward`; there is no test code in the app.
    - **Start.** The origin is `https://0.0.0.1`, a secure context, and `__OTOMO_NATIVE__` reports platform `android`. Without a profile the app opens `/connect`.
    - **Contract page (NA-04, guide §2.7).** 40 passed and 4 skipped; with `?sideEffects=1`, 44 passed. `scanQrCode` asked for the camera permission.
    - **Pairing (NA-07).** Through `/connect` with a code from the server: the overview opened with realtime connected. Pairing again renewed the profile (the old device was revoked) and reloaded the page.
    - **CSP.** `connect-src` was `'self' http://127.0.0.1:<port> ws://127.0.0.1:<port>`. Another origin was refused, and a server image by URL was blocked by `img-src`.
    - **Storage (NA-07).** The token is in `EssentialsSecureStorage`. No file of the app holds it in plain text. `EssentialsPreferences` hold only the profile and the gate's flag. No token appeared in the server log or in logcat.
    - **Notifications.** They show on the channel `otomo`. One for the same route replaces the previous one. A tap from the background opens the route. The permission was asked on the return to the foreground after the first `notify`.
    - **Links.** `otomo://open` opens the route warm and from a cold start. `//example.com`, `javascript:` and an unknown host are refused. A pairing link fills in `/connect` and pairs nothing. With the app lock on (a device PIN), a link that started the app waited behind the `BiometricPrompt` and opened after unlock.
    - **File picker.** `accept: ['image/*', '.pdf']` greys out a text file, and `['.pdf']` greys out the image too. A pick uploads the file and returns its `FileDto`; Back returns `[]`.
    - **Share.** A text and a `{ fileId }` (the file is downloaded first) open the system share sheet. `openExternal` opens the browser.
    - **Images (D60).** A server image fetched with the token loads as a `blob:` URL, the revoked URL no longer loads, and the server URL itself is blocked by `img-src`.
    - **Lifecycle (NA-09).** In the background the page reports `visibilityState` `hidden` and no focus.
  - **Not checked:**
    - a phone;
    - NA-09's 10-minute resume;
    - `https://`;
    - Android 12 and older (no runtime permission; `BiometricPrompt` on API 29);
    - a real LAN: emulator 37's network stack (netsim) does not reach the host through `10.0.2.2`, so `adb reverse` was used;
    - a scan with a camera;
    - the share targets themselves;
    - a server's `notification.created` reaching `notify` in the app (the native path was called through the bridge).
  - **NA-07, NA-08, NA-09 and NA-11 stay open.** They need a phone, a LAN and the other platforms.
  - **Other checks:**
    - `dotnet test --solution otomo.slnx`: 1,337 of 1,344 passed and 3 were skipped. The 4 failures are on the known list: the vim terminal test (vim is not installed), and `HarnessTests` signals, `SandboxReaperTests` idle and `JobRunTaskTests` queued-run timeout, which passed when run alone.
    - `Otomo.App.Shared.Tests`: 548 passed.
    - The Android head builds with zero warnings.
    - Web: vitest 351 and the node tests 25; Playwright e2e 54.
    - `scripts/test-native-linux.sh`: 91 and 36 passed.
- **aarch64 AppImage (NA-10, D46).** 2026-12-17, on an x86_64 host.
  - `scripts/package-linux.sh --fetch-tools` fetched the type 2 runtime `runtime-aarch64` 20251108 (936,456 bytes) into `artifacts/tools`. The script checks its pinned SHA-256; the x86_64 `appimagetool` packs for both architectures.
  - `scripts/publish-desktop.sh linux-arm64` exited 0; the only warning was Vite's known chunk-size notice. `scripts/package-linux.sh linux-arm64` wrote `otomo-0.1.0-aarch64.AppImage` (144,091,656 bytes).
  - Static checks:
    - every ELF file in it is aarch64;
    - the squashfs starts right after the runtime;
    - extracted with the x86_64 runtime, `usr/lib/otomo` matches the publish folder in content and modes;
    - `AppRun` points to `usr/lib/otomo/Otomo.App.Linux`;
    - the desktop entry validates and has `X-AppImage-Version=0.1.0`, and the icons are there.
  - Not started: there is no aarch64 machine here.
- **Clean-system rehearsal on Linux (NA-06, NA-10).** 2026-12-17, in a Docker container from `ubuntu:24.04` that never had .NET: no `dotnet`, no `/usr/share/dotnet`, no .NET package.
  - **The system.** Ubuntu 24.04.5 with GTK 4.14.5, WebKitGTK 2.52.6, GLib 2.80.0, PyGObject 3.48.2, sway 1.9 and fuse3 3.14. Ubuntu 24.04 is the oldest release this has run on; no GTK 4.12 system was tried.
  - **The setup.** Only installing-apps.md's runtime packages and the test's tools were installed: 155 MB from the Ubuntu archive. `node` came from the host, read-only. The test ran as a normal user.
  - **The container's rights.** It had `/dev/fuse` and `CAP_SYS_ADMIN`, with AppArmor, seccomp and the masked `/proc` paths turned off for the container, never `--privileged`. WebKit's bubblewrap needs `pivot_root` and a new `/proc` inside the container.
  - **The artifacts.** From `release.sh dry-run --skip-android` built from `5f42ea2` plus the server fixes of spec 22's DP-02/DP-07 rehearsal.
  - **Results.**
    - `--published`: 101 and 36 checks passed. `--appimage`: 105 and 36 passed.
    - Without `/dev/fuse` the AppImage stops with the runtime's FUSE message (exit code 13). `--appimage-extract-and-run` starts the app, and its server reports ready.
    - The host's AppImageLauncher binfmt handler is kernel-wide, so the container's starts of the AppImage also went through its bypass (see "AppImageLauncher" above).
  - **What the test needed for older systems** (the app needed nothing):
    - sway before 1.10 refuses to start when the proprietary Nvidia module is loaded, even headless with pixman, so the test passes `--unsupported-gpu`.
    - PyGObject 3.48 has `GLibUnix` but not its `signal_add`, so the notification stand-in falls back to `GLib.unix_signal_add`.
    - GTK 4.14's file dialog prefills its location entry with the selected item, and Ctrl+A does not select it, so the test selects with Home and Shift+End. It also waits longer after Ctrl+L, because without a GPU the dialog renders in software.
    - The QR code is read back from up to 10 screenshots a second apart, because WebKit without a GPU took longer than half a second to paint the dialog.
  - **Not covered:** a real desktop, X11, the release runner and the other platforms. NA-06 stays open for Windows and macOS, NA-10 for DP-06's release run.

## 10. Tests

- A manual test checklist per platform in `docs/guides/native-testing.md` (written in NA-01).
- Automated: unit tests for `EmbeddedServerManager` (process launcher abstracted), profile store, bridge serialization.

## 11. Open questions / later

- Tray/menu-bar presence and global hotkey on desktop (depends on backend support).
- Remote push notifications through a relay (APNs/FCM).
- Auto-update for desktop apps: spec 24 (Velopack, D68).
- The bundled SPA's Content-Security-Policy: decided in D38 (NA-03), checked on WebKitGTK and on Android's WebView; still to check on WebView2 and WKWebView when their hosts run. Images, media and frames from the server: settled by D60 (`blob:` URLs with the token, no change to the policy).
