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
    public Uri? BaseUrl { get; }
    public Task StartAsync(CancellationToken ct);   // idempotent
    public Task StopAsync(CancellationToken ct);
    public event EventHandler<EmbeddedServerState> StateChanged;
    public IReadOnlyList<string> RecentOutput { get; } // last 500 lines for the error screen
}
```

- The app package contains a self-contained, single-file `otomo-server` for its runtime ID under `server/<rid>/` (built by spec 22).
- Start: pick a free loopback port; generate token; write the token file; launch `otomo-server --mode embedded --data-dir <appdata> --urls http://127.0.0.1:<port> --embedded-token-file <file> --parent-pid <appPid>`; capture stdout/stderr; poll `/health/ready` (timeout 60 s, splash shows progress and the last log lines).
- Crash: restart up to 3 times within 5 minutes, then show the error screen with logs and "Restart" / "Open data folder".
- Quit: `POST /api/internal/shutdown` with the embedded token (server-mode returns 404 for this route), then wait up to 30 s, then kill.
- Setting "Keep the server running when the app is closed" (desktop): the server is started without `--parent-pid` and keeps running; the app reconnects on next launch by reading `<appdata>/embedded.json` (`port`, token file, pid).
- Setting "Allow other devices to connect": restarts the server bound to `0.0.0.0:<fixed port>` after the owner has set a password (spec 03); shows the LAN/Tailscale URL and pairing QR.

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
| NA-05 | `EmbeddedServerManager` (start, health wait, crash restart, quit, keep-running mode, allow-remote mode) | Manual + automated (Windows/Linux) test: kill the server process → it restarts; quitting the app stops it |
| NA-06 | Bundle self-contained `otomo-server` per RID into desktop packages | App starts on a machine without .NET installed |
| NA-07 | Server profiles, secure storage, pairing via QR (ZXing.Net.Maui on mobile) and manual entry | Pair the Android app with a dev server over LAN |
| NA-08 | Local notifications, badge, deep links, open external, share, file pick + upload | Manual checklist per platform |
| NA-09 | Mobile lifecycle (resume resync), app lock | Background 10 min → resume shows fresh data |
| NA-10 | Packaging per §6.7 (unsigned by default, signed when secrets exist) | Release workflow (spec 22) produces installable artifacts |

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
- **App identity (NA-02).** `Otomo.App.Shared/Otomo.App.Heads.props`, imported by every head, sets `ApplicationId`, `ApplicationTitle` (`otomo`), `ApplicationDisplayVersion` (the `Version` of `Directory.Build.props`) and `ApplicationVersion` (`1` until the release workflow sets it, NA-10). The application ID `io.otomo.app` is provisional: it becomes the GTK application ID and D-Bus name, the Android package name and the Apple bundle IDs, which cannot change once a build is published, so it is to be confirmed before NA-10. The GTK4 backend reads it from the assembly metadata `MauiApplicationId` that its build targets write.
- **Heads (NA-02).** The Linux head is marked `[SupportedOSPlatform("linux")]` (the GTK4 backend's APIs are, CA1416) and turns off the backend's desktop entry. The macOS head starts `NSApplication` with an `[Register]`ed `MacOSMauiApplication` delegate, as the maui-labs README shows. The Windows target is unpackaged (`WindowsPackageType=None`) until MSIX comes with NA-10; its `App.xaml` only declares the WinUI application object MAUI needs. Android: `allowBackup="false"` (the app keeps device tokens), `INTERNET` and `ACCESS_NETWORK_STATE`. No icons or splash images yet: the splash (§6.2) comes with NA-03/NA-05, icons with NA-10. The placeholder page shows "otomo" and the platform name; the GTK4 backend places it top left, ignoring its centering options.
- **`IOtomoWebHost` (NA-03).** `SendToJsAsync` takes a `CancellationToken`, as every I/O method does (AGENTS.md); §5.2 had none. The interface also gives the control `MainPage` shows (`View`). `WebHostSource` is a closed record: `WebHostSource.BundledSpa` or `WebHostSource.ServerUrl(baseUrl)`, which keeps only the server's origin. A head registers its host with `AddOtomoWebHost<THost>()` after `AddOtomoApp<TPlatform>()`. `MainPage` shows the host and loads `BundledSpa` when the page is loaded; the splash of §6.2 comes with NA-05, when there is a server to wait for. A head without a host (macOS, until its `WebViewBridgeHost` exists) keeps the placeholder.
- **Shared and heads (NA-03).** What every host needs is platform-neutral and lives in `Otomo.App.Shared` (`WebHost/`, `Bridge/`, `Profiles/`), with unit tests in `tests/Otomo.App.Shared.Tests` (in `otomo.apps.slnx`; the native job's `linux` row runs them): `NativeHostScript` (the injected script), `WebNavigationPolicy` (§8), `BundledSpaContentSecurityPolicy` (D38), `BundledSpaFiles` (a custom scheme's requests → bundle files), `NativeBridgeDispatcher` and `NativeBridgeTarget`, `ActiveConnection` (glossary) and `ExternalLauncherStub`. What touches a platform web view is in the head (Linux: `Platforms/Linux/WebViewBridgeHost.cs`).
- **Injected script (NA-03).** It returns at once unless it runs in the top frame on an allowed origin (the bundled origin; with the `ServerUrl` source also that server). It defines `window.__OTOMO_NATIVE__` (frozen, not writable) and the receiver `window.__otomoNativeReceive` for native → JS messages. `invoke(method, args)` sends `{"key", "method", "args"}` and resolves with the reply's `result`, or rejects with an `Error` named `NativeBridgeError` that carries `code` (`bad_request`, `forbidden`, `unknown_method`, `invalid_argument`, `cancelled`, `internal_error`). The only native → JS message so far is `{"type": "deepLink", "route"}`; a route must start with a single `/`, and up to 16 routes are kept until the SPA registers its first `onDeepLink` handler. `version` is the informational version of `Otomo.App.Shared` (the `Version` of `Directory.Build.props` and the commit), which every head builds from the same props.
- **Bridge key (NA-03).** WebKitGTK offers the script-message handler to every frame of the page, sandboxed frames with an opaque origin included (checked: an `<iframe sandbox="allow-scripts">` sees `window.webkit.messageHandlers.otomo`), and its signal does not say which frame sent a message. So `NativeBridgeDispatcher` makes a random key per app run, the injected script keeps it in its closure and sends it with every request, and requests without it get `forbidden`: an artifact or port preview cannot ask for the connection's token. The check is in the dispatcher, so it holds for every host.
- **Round trip (NA-03).** NA-03 implements `getConnection` and `openExternal` (the owner's choice; NA-04 keeps both and adds the other methods). `getConnection` returns the active connection, which stays empty until NA-05 and NA-07 set it: `{ baseUrl: "", token: null, profileId: null }`, so the SPA's start (`routes/+layout.ts`) opens `/connect`, as §6.2 step 3 says for "no profile". `openExternal` takes only absolute `http`, `https` and `mailto` URLs and calls `IExternalLauncher`, which until NA-08 is a stub that opens nothing and logs the scheme and host.
- **Navigation rule (NA-03).** `WebNavigationPolicy`: the bundled origin and the active server's origin stay in the web view, also as `blob:` URLs, and so do `about:blank` and `about:srcdoc` frames. Other `http`, `https` and `mailto` URLs go to the external launcher only when the user started the navigation (a click or key press: WebKit's `is_user_gesture`); a page or frame that navigates by script stays where it is (D16). Other schemes (`file:`, `data:`, other apps' schemes) and new windows on the allowed origins (the app has one window) are ignored. WebKitGTK's navigation action does not say whether the main frame or a subframe navigates, so the rule is the same for both.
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
  | `pickAndUploadFiles` | Checks `multiple`, `accept`; needs the active connection; streams each file to its `/api/files` (`ServerFileUploader`, final) and returns the `FileDto`s | The dialog (`INativeFilePicker`): NA-08 on every platform (Linux: `Gtk.FileDialog`); until then `NativeFilePickerStub`, which answers like a dismissed dialog |
  | `share` | Checks `title`, `text`, `url`, `fileId`; `IShareSheet` | NA-08, which also decides what a `fileId` share sends; until then `ShareSheetStub` |
  | `openExternal` | Unchanged from NA-03 | NA-08 (`IExternalLauncher`); until then `ExternalLauncherStub` |

  `pushState`, `subscribePush` and `unsubscribePush` stay in `maui-bridge.ts` (`unsupported`, `null`, `null`; spec 15 §11), and `onDeepLink` in the injected script (NA-08 adds the sources of deep links). The stand-ins do nothing and log that they did nothing, never the content; a head replaces one by registering its own service (`AddSingleton`, before or after `AddOtomoApp`). The platform interfaces are in `Otomo.App.Shared/Platform` (MAUI's implicit usings bring Essentials' `IFilePicker` into scope, hence `INativeFilePicker`); `IServerProfiles` is in `Profiles/`, because the store is shared code over platform storage. `NativeBridgeTarget`'s methods carry the `Async` suffix (`GetConnectionAsync`, …).
- **Contract (NA-04).** Arguments and results are records of `NativeBridgeJsonContext` (source-generated, camelCase); arguments are one object, and unknown fields are ignored. Limits, all checked in `NativeBridgeTarget` before a platform service sees a value (D16), with messages that name the rule and never the value: `url` of `addProfileByPairing` an absolute `http` or `https` URL with a host, without user info, query or fragment, at most 2,048 characters; `code` 4–32 letters, digits or `-`; `name` one line of 1–100 characters (trimmed); `profileId` 1–64 letters, digits, `.`, `_` or `-`; `notify`: `title` one line of 1–200 characters, `body` up to 2,000 characters (line breaks and tabs allowed), `route` a SPA route (below) or absent; `count` an integer ≥ 0 (a fraction or a string does not parse); `multiple` a boolean, `accept` up to 50 entries, each an extension (`.pdf`) or a MIME type with an optional `*` subtype (a hint for the dialog, as in a browser); `share` needs at least one of `title` (one line, ≤ 200), `text` (≤ 10,000), `url` (absolute `http`/`https`, ≤ 2,048) and `fileId` (a GUID; needs the active connection); scanned text longer than 4,096 characters counts as nothing scanned. Void methods answer `{"result": null}`, which `maui-bridge.ts` turns into `undefined`. Error codes (`NativeBridgeErrorCodes`, the same list in `bridge.ts`): NA-03's `bad_request`, `forbidden`, `unknown_method`, `invalid_argument`, `cancelled`, `internal_error`, plus `not_found` (unknown profile), `not_connected` (the call needs an active connection), `unsupported` (this platform or build cannot do it) and `upload_failed`.
- **Routes (NA-04).** `SpaRoute.IsValid`: a single leading `/`, at most 2,048 characters, no backslash, whitespace or control character. `//host` and `/\host` are refused, because a browser resolves both to another site on an `https` origin (`https://0.0.0.1` on Windows and Android). The injected script's `isRoute` (deep links) now applies the same rule; NA-08 checks native deep links and notification routes with `SpaRoute` before it sends them.
- **Uploads (NA-04).** `ServerFileUploader` posts `multipart/form-data` (`file`, `origin=ChatUpload`) to `{baseUrl}/api/files` (a path prefix of the base URL is kept) with `Authorization: Bearer <token>` when the connection has one and `X-Otomo-Client: <platform>`, streaming from the picked file. Its `HttpClient` uses `HttpClientHandler` (the native handler on Android and iOS) with redirects and cookies off, so a file goes to the active server and nowhere else, and a timeout of one hour for large uploads on slow networks. The connection is checked before the dialog opens (`not_connected`). Files are uploaded one after the other; the first failure answers `upload_failed` (already uploaded files stay on the server, as in the browser). Its message carries the HTTP status and the server's `errorCode` (Problem Details), never other server text; answers over 64 KiB are not read. A picker that gives no MIME type gets one from the extension (`FileContentTypes`). Without `multiple`, only the first picked file is uploaded.
- **`maui-bridge.ts` (NA-04).** It sends each method's arguments as one object with exactly the fields above (absent optional fields as `null`), and rejects with `NativeBridgeError` (`bridge.ts`, exported from `#lib/native`), an `Error` subclass with `code`; an unknown code becomes `internal_error`. `NativeHost` gains `version`, and `invoke` takes the native method names (`NativeMethod`). The TypeScript `NativeBridge` interface is unchanged.
- **Contract page (NA-04, D39).** `web/src/dev/bridge-contract/` (`checks.ts`, with a unit test that runs the checks against a stand-in host), built by `npm run build:bridge-contract` and bundled by debug builds of every head as `/_dev/bridge-contract/index.html`; `?sideEffects=1` adds the calls that show something outside the page. Every HTML document the hosts serve from the bundle gets the D38 policy. How to run it: `docs/guides/native-testing.md` §2.7.
- **Open for NA-07.** Spec 21 §6.3 lets the user confirm an `http://` URL to a private address, but `addProfileByPairing(url, code, name)` has no argument that says the user confirmed. NA-07 either asks in a native dialog or proposes a spec 19 change; until then NA-04 checks only the URL's shape.
- **Checked on Linux (NA-04).** Headless as `docs/guides/native-testing.md` §4 describes (private D-Bus without activatable services, headless sway, private runtime and XDG folders, the remote inspector; no test code in the app), 2026-12-15, GTK 4.24.2, WebKitGTK 2.54.3, debug build of the Linux head: the contract page passed 27 checks with 3 skipped (the side-effect calls), and with `?sideEffects=1` all 30; the console stayed empty; on the page the CSP refused a string timer and an inserted inline script; the app's log had only the stand-ins' lines, no token. A release build answers 404 for the page. Not exercised: uploads against a server (no active connection before NA-05; covered by unit tests with a fake server) and the real platform services (NA-07, NA-08). NA-04 stays open until the contract page passes on Windows, macOS, Android and iOS.

## 10. Tests

- A manual test checklist per platform in `docs/guides/native-testing.md` (written in NA-01).
- Automated: unit tests for `EmbeddedServerManager` (process launcher abstracted), profile store, bridge serialization.

## 11. Open questions / later

- Tray/menu-bar presence and global hotkey on desktop (depends on backend support).
- Remote push notifications through a relay (APNs/FCM).
- Auto-update for desktop apps (e.g. Velopack).
- The bundled SPA's Content-Security-Policy: decided in D38 (NA-03) and checked on WebKitGTK; still to check on the other web views when their hosts run. Open: `img-src`, `media-src` and `frame-src` admit only the bundled origin, so images, media and frames the SPA loads from the server by URL need `blob:` URLs or a new decision when those loads get authentication in the native apps (D38).
