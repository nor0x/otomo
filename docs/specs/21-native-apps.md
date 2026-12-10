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
    Task LoadAsync(WebHostSource source, CancellationToken ct);     // BundledSpa | ServerUrl(baseUrl)
    Task SendToJsAsync(string json);                                 // native → JS events (deep links, notifications clicked)
    event EventHandler<string> MessageFromJs;                        // fallback channel when InvokeDotNet is unavailable
}
```

Implementations: `HybridWebViewHost` (default where HybridWebView works; uses `InvokeJavaScriptAsync` / JS `window.HybridWebView.InvokeDotNet`), `WebViewBridgeHost` (fallback: plain web view + injected user script + platform script-message handler: WKWebView `WKScriptMessageHandler`, WebKitGTK `UserContentManager` `script-message-received`).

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
Build a minimal app on each head that: loads the bundled SPA, calls .NET from JS and back, connects to `http://127.0.0.1:<port>` (embedded server) **and** to an `https://` remote server from the SPA's origin (fetch + WebSocket/SignalR), opens a file picker, shows a notification, handles a deep link. Record per platform: which host works (HybridWebView or fallback), the page origin, mixed-content behavior for loopback HTTP, WebSocket support, and gaps. Write the result as decision **D18** in `docs/decisions.md` and adjust this spec. Decision rules:
- If HybridWebView is unavailable on AppKit or GTK4 → use `WebViewBridgeHost` there.
- If the bundled-SPA origin cannot call the loopback server (mixed content) on a platform → for **embedded** profiles, load the SPA from the embedded server itself (`ServerUrl` source; same origin, bridge injected by user script).
- If the AppKit backend is not usable at all → fall back to a **Mac Catalyst** head in `Otomo.App` and note it in D18.

### 6.2 Startup flow
1. Show a native splash.
2. Desktop: start the embedded server (unless an active remote profile was last used). Mobile: load the last used remote profile.
3. No profile (mobile first run) → load the SPA at `/connect`.
4. Load the SPA (bundled, or from the server per D18) with `__OTOMO_NATIVE__`.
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
| NA-01 | **Spike** per §6.1 on Windows, macOS (AppKit), Linux (GTK4), Android, iOS; write D18 | D18 recorded with a per-platform table; this spec updated |
| NA-02 | Project structure: `Otomo.App.Shared`, `Otomo.App`, `Otomo.App.MacOS`, `Otomo.App.Linux`; `BuildSpa` target | All heads build in CI (iOS/macOS on macOS runners) |
| NA-03 | `IOtomoWebHost` with the implementations D18 requires; `__OTOMO_NATIVE__` injection | SPA loads and round-trips a bridge call on every platform |
| NA-04 | `NativeBridgeTarget` methods + `maui-bridge.ts` | Bridge contract test page (dev only) passes on each platform |
| NA-05 | `EmbeddedServerManager` (start, health wait, crash restart, quit, keep-running mode, allow-remote mode) | Manual + automated (Windows/Linux) test: kill the server process → it restarts; quitting the app stops it |
| NA-06 | Bundle self-contained `otomo-server` per RID into desktop packages | App starts on a machine without .NET installed |
| NA-07 | Server profiles, secure storage, pairing via QR (ZXing.Net.Maui on mobile) and manual entry | Pair the Android app with a dev server over LAN |
| NA-08 | Local notifications, badge, deep links, open external, share, file pick + upload | Manual checklist per platform |
| NA-09 | Mobile lifecycle (resume resync), app lock | Background 10 min → resume shows fresh data |
| NA-10 | Packaging per §6.7 (unsigned by default, signed when secrets exist) | Release workflow (spec 22) produces installable artifacts |

## 10. Tests

- A manual test checklist per platform in `docs/guides/native-testing.md` (written in NA-01).
- Automated: unit tests for `EmbeddedServerManager` (process launcher abstracted), profile store, bridge serialization.

## 11. Open questions / later

- Tray/menu-bar presence and global hotkey on desktop (depends on backend support).
- Remote push notifications through a relay (APNs/FCM).
- Auto-update for desktop apps (e.g. Velopack).
