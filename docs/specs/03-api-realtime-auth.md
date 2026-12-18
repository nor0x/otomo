# 03 — Server API, realtime & auth

## 1. Goal & scope

Build the HTTP surface of `otomo-server`: hosting as a library, API conventions, authentication (owner login, device tokens, embedded token, pairing), the SignalR event hub, WebSocket stream endpoints, OpenAPI, static SPA hosting, and the generic endpoints (meta, setup, auth, me, devices, files).

**In scope:** everything above, plus the route map that tells other specs where their endpoints go.

**Out of scope:** resource endpoints of other areas (each spec defines its own, following the conventions here). The terminal and screen stream protocols (specs 09, 10).

## 2. Depends on

- 01 (`RD-01`–`RD-05`), 02 (`DM-01`–`DM-08`).

## 3. Concepts

- **Server mode / embedded mode** (glossary). In embedded mode the desktop app passes an embedded token, and the server trusts requests that carry it as the owner.
- **Device token**: long-lived bearer token for a paired client.
- **OtomoEvent**: realtime message envelope pushed over SignalR.

## 4. Data model

Uses `User`, `WorkspaceMember`, `Device`, `FileObject`, `Notification` from spec 02. Pairing codes are kept in `IMemoryCache` (not persisted; they expire in 5 minutes).

## 5. Contracts

### 5.1 Hosting as a library

```csharp
// Otomo.Server
public static class OtomoServer
{
    public static WebApplicationBuilder CreateBuilder(string[] args, Action<OtomoHostOptions>? configure = null);
    public static WebApplication Build(WebApplicationBuilder builder);   // registers everything, maps endpoints
}
public sealed class OtomoHostOptions
{
    public string? DataDir { get; set; }
    public string? Urls { get; set; }
    public OtomoHostMode Mode { get; set; } = OtomoHostMode.Server;   // Server | Embedded
    public string? EmbeddedToken { get; set; }
    public string? SpaRoot { get; set; }                               // path to built SPA, null = don't serve
}
```

`Otomo.Server.Host/Program.cs` is three lines: create builder, build, `RunAsync`. Each area registers its services through an extension (`services.AddOtomoRuntime()`, `app.MapAgentEndpoints()`, ...), called from `OtomoServer.Build`.

Command-line flags of `otomo-server` (all optional, map to config): `--data-dir`, `--urls`, `--mode embedded`, `--embedded-token-file <path>` (reads the token from a file so it does not show in process listings), `--parent-pid <pid>` (embedded mode: exit when the parent process dies), `--public-base-url <url>` (`Otomo:PublicBaseUrl`, the server URL in pairing links; spec 21 NA-11).

Subcommands: `otomo-server restore <archive> [--passphrase-file f] --data-dir <dir> [--force]` (offline restore, spec 20 §6.4) and `otomo-server install-service` (writes a systemd unit, spec 22 §5.3).

In embedded mode only, `POST /api/internal/shutdown` (embedded token required) stops the server gracefully; in server mode the route returns 404 (spec 21 §5.4).

### 5.2 API conventions

- Base path `/api`. JSON only, camelCase, enums as strings, GUIDs lowercase.
- **Lists** use cursor pagination: `GET /api/agents?limit=50&cursor=<opaque>` → `{ "items": [...], "nextCursor": "..." | null }`. Default limit 50, max 200. Cursors are base64 of `(sortKey, id)`.
- **Concurrency**: `GET` of an editable entity returns `ETag: "<concurrencyStamp>"`. `PUT`/`PATCH` require `If-Match`; mismatch → `412 Precondition Failed` with `errorCode = concurrency_conflict`.
- **Errors**: Problem Details (`application/problem+json`) with `errorCode` and, for validation, `errors: { field: [messages] }`. Status codes: 400 validation, 401 unauthenticated, 403 forbidden, 404 not found, 409 conflict (`in_use`, `already_exists`), 412 concurrency, 422 domain rule violated, 429 rate limited, 503 dependency unavailable (`sandbox_unavailable`, `provider_unavailable`).
- **Commands** that start work return `202 Accepted` with the created resource ID (`runId`, `taskId`), never wait for an agent.
- **Idempotency**: create-style commands that clients may retry accept a client-generated `requestId` (UUID) in the body. The same `requestId` returns the original result.
- **Versioning**: no version in the path. `GET /api/meta` returns `apiVersion` (integer, bumped on breaking changes) and `minClientApiVersion`. Clients compare and show "update required" if incompatible. The SPA does this since spec 25 (§6.4, D69).

### 5.3 Route map

Each area owns its routes. All are under `/api` unless noted.

| Routes | Owner |
|---|---|
| `/meta`, `/setup/*`, `/auth/*`, `/me`, `/devices/*`, `/files/*`, `/internal/shutdown` (embedded only) | 03 |
| `/providers/*`, `/models` | 04 |
| `/agents/*` (CRUD, versions, import/export), `/agent-templates` | 05 |
| `/threads/*`, `/threads/{id}/entries`, `/threads/{id}/submissions`, `/runs/*` | 06 |
| `/sandbox/engine`, `/sandboxes/*`, `/sandbox-templates/*`; WebSocket `/ws/sandboxes/{id}/terminal` | 09 |
| `/agents/{id}/browser/*`; WebSocket `/ws/sandboxes/{id}/screen` | 10 |
| `/knowledge-bases/*` | 11 |
| `/skills/*` | 12 |
| `/mcp-servers/*` (incl. `/mcp-servers/oauth/callback`); MCP endpoint `/mcp` (not under `/api`) | 13 |
| `/output-types/*`, `/artifacts/*` | 14 |
| `/input-requests/*`, `/notifications/*`, `/notification-settings/*`, `/push/*`, `/push-subscriptions/*`, `/agents/{id}/approval-test` | 15 |
| `/jobs/*`; webhook `/api/hooks/{jobId}/{token}` | 16 |
| `/workspace/status` | 17 |
| `/logs`, `/runs/{id}/trace`, `/usage/*`, `/diagnostics/*` (task list: 07) | 18 |
| `/workspace` (settings), `/workspace/export`, `/workspace/import`, `/preferences/*`, `/slash-commands/*`, `/secrets/*`, `/backup/*`, `/about` | 20 |

### 5.4 Generic endpoints (this spec)

| Method & path | Auth | Request | Response |
|---|---|---|---|
| `GET /api/meta` | none | | `{ serverVersion, apiVersion, minClientApiVersion, mode, needsSetup, setupTokenRequired, features: { sandbox: "available" \| "disabled" \| "unavailable", browser, knowledge, skills, mcp, outputTypes, externalCli, approvals, delegation }, publicBaseUrl }` |
| `POST /api/setup` | none, only while no user exists | `{ displayName, email, password }` | `201` + sign-in cookie; `409 already_set_up` otherwise |
| `POST /api/auth/login` | none | `{ email, password, rememberMe }` | `204` + cookie; `401 invalid_credentials`; rate limited |
| `POST /api/auth/logout` | any | | `204` |
| `POST /api/auth/token` | none | `{ email, password, deviceName, platform }` | `{ deviceId, token }` — password-based device login for native apps |
| `GET /api/me` | any | | `{ userId, displayName, email, workspaceId, authKind: "cookie" \| "device" \| "embedded", hasPassword }` |
| `PUT /api/me/password` | cookie/embedded | `{ currentPassword?, newPassword }` | `204` (`currentPassword` not required if the owner has none yet, embedded mode) |
| `POST /api/devices/pairing` | any, with a fresh authentication (D35, D56) | `{}` | `{ code, expiresAt, qrPayload }`; `403 reauthentication_required` without one |
| `POST /api/devices/pair` | none | `{ code, deviceName, platform }` | `{ deviceId, token }`; `400 invalid_code`; rate limited |
| `GET /api/devices` | any | `?revoked=true\|false&limit&cursor` | page of `{ id, name, platform, createdAt, lastSeenAt, revokedAt, isCurrent }`, newest first; without `revoked` all devices |
| `DELETE /api/devices/{id}` | any | | `204` (sets `RevokedAt`) |
| `POST /api/files` | any | `multipart/form-data` (`file`, `origin`) | `FileObject` DTO; max size `Otomo:Files:MaxUploadMb` (default 100) |
| `GET /api/files/{id}` | any | `?download=true` | file stream with `Content-Type`, `Content-Disposition`; supports `Range` |
| `GET /health/live`, `GET /health/ready` | none | | ASP.NET health checks (ready = DB reachable, migrations applied, scheduler running) |

### 5.5 Authentication schemes

One policy scheme `Otomo` forwards to the right handler:

| Scheme | When selected | How it authenticates |
|---|---|---|
| `Identity.Application` (cookie) | No `Authorization` header | ASP.NET Identity cookie `otomo.auth`: HttpOnly, `SameSite=Lax`, `Secure` when the request is HTTPS, 14-day sliding expiry with "remember me", session cookie otherwise |
| `DeviceToken` | `Authorization: Bearer otd_...` or `access_token=otd_...` on `/hubs/*` and `/ws/*` | Hash with SHA-256, look up a non-revoked `Device`, update `LastSeenAt` (debounced 1 min). Principal = the device's user, claim `otomo:device_id` |
| `Embedded` | `Authorization: Bearer ote_...` (or `access_token`) and `Mode == Embedded`, from a loopback client (D47) | Constant-time compare with the configured embedded token. Principal = the owner. From any other client address the token is refused (`401`) |

Token formats: device tokens `otd_` + 32 random bytes base64url; embedded tokens `ote_` + 32 random bytes base64url. Tokens are generated with `RandomNumberGenerator`.

**Embedded mode first run.** If no user exists and the mode is `Embedded`, the server creates the owner automatically (`DisplayName = OS user name`, no email, no password) and `GET /api/meta` returns `needsSetup: false`. The owner can set an email and password later in Settings to allow remote clients.

**Server mode first run.** `needsSetup: true` until `POST /api/setup` succeeds. Until then, every other `/api` route except `/meta` and `/setup` returns `403 setup_required`. If `Otomo:Auth:SetupToken` is configured, `POST /api/setup` additionally requires the header `X-Otomo-Setup-Token` (protects fresh internet-facing installs); the token is printed in the server log at startup when unset and the server binds to a non-loopback address.

**Passkeys.** Use ASP.NET Core Identity's built-in passkey support (.NET 10+) for optional passwordless login in the browser: `POST /api/auth/passkey/register/options`, `.../register`, `.../login/options`, `.../login`, and `GET /api/auth/passkeys`, `PATCH`/`DELETE /api/auth/passkeys/{id}` to list, rename and remove them. Registering needs a cookie session (`403 passkey_browser_only` otherwise) and a fresh authentication, as does removing; a passkey sign-in is a sign-in like the password one, not a fresh authentication (D57). Optional task `API-11`.

**CSRF.** Requests to `/api` with unsafe methods that carry no bearer token (cookie-authenticated or anonymous, such as login, setup, token and pair) must carry the header `X-Otomo-Client` (any value; the SPA sends `web`, native apps their platform). `/api/hooks/*` is exempt (webhooks authenticate with their own secret). Browsers cannot add custom headers cross-site without a CORS preflight, which is denied for unknown origins. Bearer-authenticated requests are exempt.

**CORS.** Allowed origins: `Otomo:Cors:AllowedOrigins` (config list) plus the web view origins of the native apps (`https://0.0.0.1`, `app://0.0.0.1`, and any origin the spec 21 spike finds for the AppKit and GTK backends). Credentials are not allowed for CORS (native apps use bearer tokens).

**Rate limits** (`Microsoft.AspNetCore.RateLimiting`): `auth` policy — 10 requests/minute per IP for `/auth/login`, `/auth/passkey/login/options`, `/auth/passkey/login`, `/auth/token`, `/setup`, `/devices/pair`; `webhooks` — 60/minute per job.

### 5.6 Pairing flow

1. A signed-in client with a fresh authentication (D56) calls `POST /api/devices/pairing`. The server creates an 8-character code (alphabet without ambiguous characters, e.g. `K7QP-M3XD`), stores it in memory for 5 minutes, and returns `qrPayload = "otomo://pair?url=<base64url(PublicBaseUrl or request origin)>&code=<code>"`.
2. The UI shows the code and a QR code.
3. The new device scans or types the URL and code, then calls `POST /api/devices/pair`. The code is single-use. The response contains the device token (shown once). The device stores it in secure storage (spec 21).

### 5.7 Realtime: SignalR hub

- Endpoint: `/hubs/events`, WebSockets only (no long polling), MessagePack not used (JSON for easy debugging).
- **Client → server** methods:
  - `Subscribe(string[] topics)` → `SubscribeResult { accepted: string[], rejected: string[] }`
  - `Unsubscribe(string[] topics)`
- **Topics** (SignalR groups): `workspace` (implicit on connect: agent status, inbox, notifications, jobs, sandboxes), `thread:<threadId>` (entries and run events of that thread), `run:<runId>`, `agent:<agentId>`, `knowledge:<knowledgeBaseId>`. The server checks the topic's resource belongs to the caller's workspace.
- **Server → client**: one method, `event`, with the envelope:

```ts
interface OtomoEvent<T = unknown> {
  id: string;          // UUIDv7
  type: string;        // see catalog
  ts: string;          // ISO 8601
  topic: string;       // group it was sent to
  data: T;
}
```

**Event catalog.** Each spec emits the events of its area; the payload shapes are defined here so the web client has one place to look.

| Type | Topic | Data | Emitted by |
|---|---|---|---|
| `agent.status` | workspace | `{ agentId, status, activeRunCount, pendingInputCount, currentActivity }` | 06, 17 |
| `agent.updated` | workspace | `{ agentId, currentVersionId }` | 05 |
| `thread.updated` | workspace, `agent:<id>` | `{ threadId, agentId, title, lastEntryAt, archived }` | 06 |
| `entry.appended` | `thread:<id>` | `{ threadId, seq, entry: EntryDto }` | 06/07 |
| `entry.delta` | `thread:<id>` | `{ threadId, seq, text?, reasoning?, toolCall?: { index, id?, name?, argumentsDelta? } }` | 06 |
| `entry.updated` | `thread:<id>` | `{ threadId, seq, entry: EntryDto }` (replaces a streaming entry) | 06/07 |
| `run.status` | `thread:<id>`, `run:<id>`, workspace | `{ runId, threadId, agentId, status, errorCode?, errorMessage? }` | 06 |
| `toolCall.status` | `thread:<id>` | `{ toolCallId, runId, status }` | 06 |
| `toolCall.progress` | `thread:<id>` | `{ toolCallId, runId, message }` (ephemeral, not from the outbox) | 06 |
| `inputRequest.created` | workspace, `thread:<id>` | `InputRequestDto` | 15 |
| `inputRequest.resolved` | workspace, `thread:<id>` | `{ inputRequestId, status }` | 15 |
| `artifact.published` | workspace, `thread:<id>` | `{ artifactId, versionId, title, kind, agentId }` | 14 |
| `sandbox.status` | workspace | `{ sandboxId, agentId, status, errorCode? }` | 09 |
| `browser.lease` | `agent:<id>` | `{ agentId, holder: "agent" \| "user" \| null }` | 10 |
| `job.run` | workspace | `{ jobId, jobRunId, status }` | 16 |
| `knowledge.document` | `knowledge:<id>` | `{ knowledgeBaseId, documentId, status, errorMessage? }` | 11 |
| `notification.created` | workspace | `NotificationDto` | 06, 15 |
| `preferences.updated` | workspace | `{ key }` | 20 |

**Delivery semantics.** Events are best-effort and can be missed (disconnects). They are hints for the UI, not the source of truth. On (re)connect the client refetches what it shows: e.g. `GET /api/threads/{id}/entries?afterSeq=<last seen>`. `entry.delta` and `toolCall.progress` events are ephemeral (never persisted). All others are produced from the durable outbox (spec 07 §5.7) and are therefore emitted after the state they describe is committed.

```csharp
public interface IEventPublisher   // Otomo.Core
{
    ValueTask PublishAsync(string topic, string type, object data, CancellationToken ct);           // ephemeral
}
// Durable events are added inside a harness commit: tx.Emit(topic, type, data)
```

### 5.8 WebSocket stream endpoints

Raw byte streams that do not fit SignalR. Authenticated the same way (cookie, or `access_token` query parameter).

| Path | Spec |
|---|---|
| `/ws/sandboxes/{sandboxId}/terminal?session=<id>&cols=&rows=` | 09 |
| `/ws/sandboxes/{sandboxId}/screen` | 10 |

### 5.9 OpenAPI

- `builder.Services.AddOpenApi()`; document at `/openapi/v1.json`; Scalar UI at `/api/docs` (Development, or when `Otomo:Api:ExposeDocs=true`).
- Every endpoint has `.WithName("<Area>_<Action>")` (becomes the operation ID), `.WithTags("<Area>")`, typed results (`Results<Ok<T>, NotFound<ProblemDetails>>`) so the schema is complete.
- DTOs are `record`s in `Otomo.Server/<Area>/Dtos.cs`. Entities are never returned directly.

## 6. Behavior

1. **Startup order** (spec 00 §4) is implemented in `OtomoServer.Build`.
2. **Embedded parent watch.** With `--parent-pid`, a background service checks every 2 s whether the parent process exists, and stops the host if it does not.
3. **Bind safety.** If the server binds to a non-loopback address over plain HTTP, log a warning at startup recommending HTTPS or a private network such as Tailscale.
4. **Forwarded headers.** `UseForwardedHeaders` is enabled when `Otomo:Proxy:Trusted=true` (behind a reverse proxy), in server mode only: embedded mode ignores the setting with a warning, since the embedded token depends on the real client address (D47).
5. **Exception mapping.** `OtomoException` → Problem Details with its `errorCode` and status; validation exceptions → 400; everything else → 500 `internal_error` with a trace ID.
6. **Workspace context.** Middleware sets `IWorkspaceContext` from the authenticated principal (v1: the default workspace and the owner's user ID).
7. **SPA hosting.** When `SpaRoot` is set: `UseDefaultFiles`, `UseStaticFiles` (immutable cache headers for hashed assets under `_app/immutable`), and `MapFallbackToFile("index.html")` for any GET that does not start with `/api`, `/hubs`, `/ws`, `/mcp`, `/openapi`, `/health`.
8. **Graceful shutdown.** `HostOptions.ShutdownTimeout = 30s`; SignalR connections are closed with a reconnect hint.

## 7. UI

- Setup page (`/setup`): display name, email, password ×2. Shown when `needsSetup`.
- Login page (`/login`): email + password, "remember me", "Sign in with a passkey" where the browser can (API-11, D57).
- Settings → Sign-in & passkeys (`/settings/sign-in`): the passkeys with name and date added; add (browser only), rename, remove (API-11, D57).
- Settings → Devices & pairing (`/settings/devices`): list, revoke, "Pair a device" dialog with code + QR (API-13, D56; spec 20).
- Global connection indicator: SignalR state (connected / reconnecting / offline), spec 19.

## 8. Configuration & security

| Key | Default | Meaning |
|---|---|---|
| `Otomo:Auth:SetupToken` | (unset) | Required header value for `POST /api/setup` |
| `Otomo:Auth:EmbeddedToken` | (unset) | Embedded mode only |
| `Otomo:Cors:AllowedOrigins` | `[]` | Extra CORS origins |
| `Otomo:Files:MaxUploadMb` | `100` | Upload limit |
| `Otomo:Api:ExposeDocs` | `false` | Serve Scalar outside Development |
| `Otomo:Proxy:Trusted` | `false` | Honor `X-Forwarded-*` |
| `Otomo:Updates:Check` / `Repository` / `ReleasesUrl` | `true` / the build's / (unset) | The server update notice (spec 25 §5.1) |

Threats handled here: credential stuffing (rate limits, Identity lockout after 10 failures for 5 minutes), token theft (hashed storage, revocation, tokens shown once), CSRF (§5.5), unauthenticated fresh installs (setup token), embedded token leakage (passed by file, accepted only from loopback clients also when the server listens on other interfaces (D47), rejected in server mode).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| API-01 ✅ | `OtomoServer` builder/host split, `OtomoHostOptions`, CLI flags, startup order, parent-pid watch | `otomo-server --data-dir /tmp/x --urls http://127.0.0.1:5999` starts; killing the parent with `--parent-pid` stops the server within 3 s |
| API-02 ✅ | Conventions: Problem Details mapping, `OtomoException`, pagination helper (`CursorPage<T>`), ETag/If-Match helpers, validation endpoint filter | Integration tests for 400/404/409/412 shapes |
| API-03 ✅ | Identity setup (`User`, roles off), cookie scheme, `/api/setup`, `/api/auth/login|logout`, `/api/me`, `setup_required` gate | Tests: setup once only; login sets cookie; routes blocked before setup |
| API-04 ✅ | Device token handler, `/api/auth/token`, devices endpoints, revocation | Test: revoked token → 401; `LastSeenAt` updates |
| API-05 ✅ | Embedded mode: auto-owner, embedded token handler, rejection in server mode | Test: embedded token works only when `Mode=Embedded` |
| API-06 ✅ | Pairing (`/devices/pairing`, `/devices/pair`), rate limiting | Test: code is single-use and expires after 5 minutes (FakeTimeProvider) |
| API-07 ✅ | CSRF header check, CORS policy, forwarded headers option | Test: cookie POST without `X-Otomo-Client` → 400 `csrf_header_missing` |
| API-08 ✅ (outbox part with 07 `DH-06`) | SignalR hub, topics, authorization of `Subscribe`, `IEventPublisher` (ephemeral), `EventBroadcaster` reading the durable outbox (after 07 `DH-06`) | Test client receives an event published to its topic and not one for another workspace's resource |
| API-09 ✅ | Files endpoints with Range support and size limit | Upload → download round trip; 413 when too large |
| API-10 ✅ | OpenAPI document + Scalar, operation naming convention, SPA static hosting with fallback | Generated TS client compiles; deep link `/agents/x` returns `index.html` |
| API-11 ✅ | (optional) Passkey registration and login | Passkey login works in Chromium via Playwright virtual authenticator |
| API-12 ✅ | Health checks, graceful shutdown, bind-safety warning | `/health/ready` is 503 until migrations and scheduler are up |
| API-13 ✅ | Settings → Devices & pairing (§7, D56): list devices (`GET /api/devices`, paged), revoke with confirmation, the "Pair a device" dialog; in the browser and the native apps | Playwright pairs a device with the dialog's code over `POST /api/devices/pair`, sees it listed, revokes it, and its token then gets `401`; axe shows no serious violations with the dialog open; vitest checks that the QR code decodes to the pairing link |

### 9.1 Implementation notes

- **Devices & pairing (API-13, D56).** `components/settings/devices-settings.svelte` at `/settings/devices`, after Secrets. `GET /api/devices` takes `revoked=true|false` (the page loads the active list, and the revoked one only when "Show revoked devices" is opened). The pair dialog (`pair-device-dialog.svelte`) asks for the password inline (`confirm-password-form.svelte`, the form of the fresh-authentication dialog) when `POST /api/devices/pairing` answers `reauthentication_required`, then shows the code; a pairing link whose server is a loopback address (`isLoopbackUrl` in `lib/native/pairing.ts`) gets a warning naming `PublicBaseUrl`. In a desktop app on its own server that does not share (`getDesktopSettings`), the page links to Settings → This device instead of offering a code. Revoking the device this app uses is allowed after a warning; the next request then answers `401` and the app signs out. A device token is a fresh authentication only for its own device's stamp (D35), so native apps confirm the password like the browser. The QR test decodes the SVG with `lib/testing/qr-decode.ts`, a small decoder for versions 1–10 written for the tests (no package).
- **Passkeys (API-11, D57).** `Endpoints/PasskeyEndpoints.cs`. The server runs Identity's schema version 3 (`Stores.SchemaVersion`); `IdentityTables` states that model itself (the `user_passkeys` table with its data as one JSON column, and version 2's key lengths: 128 for external-login and token keys, 256 for the phone number), because Identity reads the version from the application's options, which design-time and test contexts do not have. Migration `Passkeys` for both providers. Identity keeps the ceremony state in its short-lived two-factor cookie and checks the client data's origin against the request's `Origin` header, which browsers send; the relying party ID is the request's host name, so a proxy that rewrites `Host` needs `Otomo:Proxy:Trusted` (`X-Forwarded-Host`). A ceremony without options (or after their cookie expired) is a refused passkey (`400 passkey_invalid` when adding, `401 invalid_credentials` when signing in). At most 20 passkeys (`409 passkey_limit`); names up to 100 characters, by default "Passkey <date>". Passkey IDs are the credential IDs as base64url; responses carry the name, date added and whether it is synced (`isBackedUp`), never key material, and the log says only that a passkey was added, removed or refused. A passkey sign-in is refused while the account is locked out (`429 locked_out`), resets the failure count when it succeeds and stores the new signature counter. Identity keeps no time of last use, so the list shows the date added only. In the SPA, WebAuthn goes through `NativeBridge` (`passkeysSupported`, `createPasskey`, `getPasskey`): the web bridge needs a secure context, `PublicKeyCredential.parseCreationOptionsFromJSON`/`parseRequestOptionsFromJSON` and a host name (WebAuthn takes no IP address); the MAUI bridge reports them unsupported. The "Add" dialog asks for the password and fetches the options first, so the click on "Add passkey" calls the browser directly (some browsers want a user gesture). The e2e test (`28-passkeys`) uses Chromium's virtual authenticator over CDP at `http://localhost`, since the other tests' `127.0.0.1` cannot be a relying party.

## 10. Tests

- `Otomo.Server.Tests` uses `WebApplicationFactory<Program>` with a temp `DataDir` and SQLite. A test helper `AuthenticatedClient()` performs setup and returns a client with the cookie and `X-Otomo-Client` header; `DeviceClient()` returns one with a bearer token.
- SignalR tests use `Microsoft.AspNetCore.SignalR.Client` against the test server.
- Web: a Playwright e2e test for setup → login → see the placeholder home.

## 11. Open questions / later

- OIDC login (for teams) — fits as another scheme behind the policy scheme.
- Per-device scopes (e.g. a read-only mobile device).
