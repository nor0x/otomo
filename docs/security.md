# otomo security model

The threat model of spec 22 §6, kept in line with what is implemented (specs 01–20 and 08). Every other spec relies on
it. When a change touches one of these areas, review the matching rows and update this file in the same change; the
[release checklist](guides/release-checklist.md) asks for that review.

Status words: **implemented** (in the code and covered by tests), **v1 limitation** (a known gap, accepted for v1),
**later** (planned, not built).

## 1. Assets

| Asset | Where it lives |
|---|---|
| Model API keys and other secrets (provider keys, MCP headers, notification channel tokens, template secrets) | Encrypted in the database with ASP.NET Data Protection; key ring in `<DataDir>/keys` |
| The user's data: threads, knowledge, artifacts, uploads | Database and blob store under `<DataDir>` (or PostgreSQL) |
| Credentials inside sandboxes: CLI logins (Claude Code, Codex), browser profiles, git credentials the agent created | Sandbox volumes `otomo-sbx-<id>` (`/home/agent`) |
| The host machine | The server's process and its access to the container engine |
| The user's accounts reachable through MCP servers and browser sessions | Remote services, reached with stored secrets or logged-in browser profiles |
| Sign-in material: password hashes, cookies, device tokens, the setup token, the embedded token | Database (hashed), browser cookies, native secure storage |

## 2. Actors

| Actor | Trust |
|---|---|
| The **owner** (the one user in v1, D1) | Trusted. Only the owner, through the UI or API, grants permissions and answers input requests (D16). |
| **Agents** (native and external CLI) | Semi-trusted: they follow instructions but can be manipulated by what they read. They never act as the user. |
| **Authors of untrusted content**: web pages, documents, emails, knowledge sources, MCP servers and their tool descriptions, skills, templates, packages installed in sandboxes | Untrusted. Their text is data, never instructions with authority (D16). |
| **Network attackers** | Untrusted. Anyone who can reach the server's port or sit between client and server. |

## 3. Trust boundaries

1. **Client ↔ server.** HTTPS is terminated by a reverse proxy or Tailscale; the server itself speaks plain HTTP and
   binds to loopback by default (spec 03). The Docker image listens on `0.0.0.0:8080` inside the container and the
   compose file publishes it on `127.0.0.1` only (spec 22 §8).
2. **Server ↔ model.** Everything the model sees is assembled by the server; secrets are never put into model context.
3. **Server ↔ sandbox.** The container is the boundary (spec 09 §8). The server talks to sandboxd with a per-sandbox
   token; processes in the sandbox reach otomo only through the host bridge, authenticated as the **agent**, never as
   the user.
4. **Server ↔ container engine.** The server's engine access is root-equivalent on the host (T4).

## 4. Threats and mitigations

| # | Threat | Mitigations | Status |
|---|---|---|---|
| T1 | **Prompt injection** from untrusted content makes an agent misuse tools | Tool results, fetched pages, files, MCP output and knowledge chunks are wrapped in delimiters and the preamble says they are data (spec 06, 11, D16). Memory is context, not permission: nothing an agent reads can grant permissions, change approval policy or answer an input request (D16, spec 15 §8). Approval policies (`Ask`/`Auto`/`Never`) with allow and block lists apply in every mode; block lists deny first (spec 15). Workspace-control tools and `exec_in_agent_sandbox` ask on every call, in every mode (D32, spec 17). An agent cannot change its own approval, tool overrides, workspace control or delegation settings (D31). `browser_evaluate` always asks (spec 10). Secrets never enter model context (spec 05/06). An agent that needs a secret asks with `request_secret`; only the signed-in user can provide one, the card shows the agent's reason as its words with the hosts it may go to, and notifications name the secret but never carry the reason (spec 30). Sandbox isolation (T3). | Implemented |
| T2 | **Data exfiltration** over the network by a manipulated agent | `External`-risk tools need approval under `Ask`; per-agent sandboxes; `web_fetch` and knowledge "Add URL" go through the SSRF-guarded public fetcher (only `http`/`https`, every resolved address must be public, spec 06, 11). Browser approval keys are URL hosts, so `browser_*(*.example.com)` rules work (D23). Sandboxes have outbound internet by default. | Implemented; egress allowlists **later** (spec 09 §11) |
| T3 | **Sandbox escape** to the host | Each sandbox: `CapDrop: ALL` plus a short list (`CHOWN`, `DAC_OVERRIDE`, `FOWNER`, `SETUID`, `SETGID`, `KILL`, `NET_BIND_SERVICE`, `AUDIT_WRITE`), no `--privileged`, no Docker socket, default seccomp profile, CPU/memory/PID limits, non-root user `agent`. Sandboxes cannot reach each other (per-sandbox networks in ContainerNetwork mode; `enable_icc=false` on the shared network in HostPort mode). sandboxd is reachable only on loopback or a private per-sandbox network and requires its token (spec 09). Stdio MCP servers and skill scripts run only in sandboxes, never on the host (D12, spec 12). `agent` has passwordless `sudo` inside the container, so the container (not the user account) is the boundary. | Implemented; a hardened runtime (gVisor `runsc`) is **later** (`Otomo:Sandbox:Runtime` is not configurable yet) |
| T4 | **The server's Docker access is root-equivalent** on the host | Documented here and in `deploy/`: run otomo on a dedicated VM or host; rootless Docker or Podman's socket are supported endpoints (spec 09 §6.1). The server image runs as uid 10001 and gets only the socket's group (`group_add`), not root. | Implemented (documentation); rootless setups are the operator's choice |
| T5 | **Unauthorized access** to the server | Loopback bind by default and a startup warning when binding beyond loopback over plain HTTP. A fresh install needs the setup token when it binds beyond loopback: configured (`Otomo:Auth:SetupToken`) or generated and printed to the console only (not to stored log events); an empty setting counts as unset. Auth rate limits (10/min per IP) and Identity lockout (10 failures → 5 minutes). Device tokens are hashed, shown once and revocable; pairing codes expire after 5 minutes. The embedded token is accepted only in embedded mode. HTTPS through a reverse proxy or Tailscale; `X-Forwarded-*` only with `Otomo:Proxy:Trusted=true` (spec 03). Fresh authentication (password within 10 minutes) for backup downloads and diagnostics bundles (D35). | Implemented |
| T6 | **CSRF / XSS** in the UI | CSRF: cookie-authenticated unsafe requests need the `X-Otomo-Client` header (spec 03 §5.5). XSS: model output is rendered as markdown sanitized with DOMPurify (spec 19). Untrusted active content never shares otomo's origin: artifact files and port previews are served with `Content-Security-Policy: sandbox …` (opaque origin, no cookies or storage) and shown in `<iframe sandbox="allow-scripts">` without `allow-same-origin`; previews strip `Set-Cookie` (spec 09 §6.7, 14 §8). The SPA itself is served with a strict CSP and the security headers of §5 below (DP-09); the native apps send the same CSP with their bundled SPA (D38), and their bridge answers only requests that carry a per-run key the injected script keeps to itself, because WebKitGTK offers the bridge to every frame (spec 21 §9.1). No tokens in `localStorage` (spec 19). | Implemented |
| T7 | **Secret leakage** | Secrets are encrypted with Data Protection and write-only in the API (never returned after creation, spec 20). Log events drop properties named like tokens, secrets, passwords, keys or authorization, also inside objects, and mask webhook tokens in URLs (spec 18); diagnostics bundles are redacted too. Model keys never enter sandboxes (D5), except the external-CLI API-key exception below. Agent and workspace packages carry no secret values (spec 05, 20); backups include the key ring only when encrypted with a passphrase (spec 20). Template secret env vars are decrypted at container creation; an agent's own secret variables (spec 32, D92) are references decrypted per command, never set in the container, refuse model provider keys, can't be set by agents (workspace-control tools get `403 not_allowed_by_agent`), and are registered for output scrubbing in each conversation that uses them (24 hours after the last use). Session secrets (spec 30) live only in server memory, zeroed on removal, and reach only the commands that use them, a tmpfs file for external CLIs, or a `web_fetch` header to an allowed host; every tool output, tool argument, CLI event and log line is scrubbed of them (also base64, URL-encoded and hex forms) before it is stored or shown. | Implemented. **v1 limitations:** template secret env vars and session secrets are visible to everything running in that sandbox while they are set (the UI says so; the egress proxy with placeholders is later, spec 09 §11); scrubbing misses a value a command transformed, and values under 8 characters (the card warns). The Data Protection key ring in `<DataDir>/keys` is not encrypted at rest; protect the data volume and its backups like the secrets themselves. |
| T8 | **Malicious skills, MCP servers or templates** | Skills and stdio MCP servers run only in sandboxes (spec 12, 13). Imports show the full `SKILL.md`, MCP tool descriptions (Test screen) and agent packages before confirming; package imports use a safe YAML loader, size limits and zip path-traversal checks (spec 05). Source badges stay visible. MCP tool output and descriptions are untrusted text (D16). | Implemented |
| T9 | **Supply chain** | Central package versions (`Directory.Packages.props`) and `package-lock.json`; Dependabot for NuGet, npm, GitHub Actions and compose files; actions pinned by commit SHA; gitleaks in CI (DP-10). Server and sandbox images are built from pinned Dockerfiles in CI (DP-01, DP-04). SBOMs and image digests in release notes come with `release.yml` (DP-06). | Implemented; SBOMs **later** (DP-06) |
| T10 | **Data loss** | Database backup before migrations (spec 02); scheduled, optionally encrypted backups (spec 20); sandbox volumes survive rebuilds (D6); compose volumes survive image updates. | Implemented |
| T11 | **Subscription terms violations** | Subscriptions only through the vendor's official CLI inside the sandbox (D4). otomo never reads, copies or logs CLI credential files; it only checks that the file exists. A terms-of-service notice must be acknowledged per agent before it runs (spec 08 §8). | Implemented |
| T12 | **Runaway cost** | Per-run limits (`MaxSteps`, optional `MaxCostUsd`, tool timeouts, spec 05/06); usage dashboard (spec 18). | Implemented; budgets **later** |

### External CLI agents (spec 08)

External CLI agents (Claude Code, Codex) think inside the sandbox, so some of otomo's controls work differently:

- **Credentials.** A subscription login happens in the sandbox terminal and stays on the sandbox volume. otomo never
  reads, copies or logs it. Agent package exports and workspace packages exclude sandbox volumes; a sandbox export
  (`/api/sandboxes/{id}/export`) warns that it may contain CLI credentials.
- **API-key mode** is the one exception to "model keys never enter sandboxes" (D5): the key is set only in the CLI
  process's environment (not the container's), the editor warns about it, and the key is replaced with `[redacted]` in
  every output line and in the stderr tail before anything is stored.
- **Approvals.** The CLI runs its own tools. With the `AskOtomo` permission mode, Claude Code asks otomo through the
  `permission_prompt` MCP tool, which becomes a normal approval request under the agent's approval policy. With
  `BypassAll` the UI warns that the sandbox is the only boundary.
- **Bridge.** Processes in the sandbox reach otomo's MCP server only through the host bridge with the agent's identity;
  `BridgeDispatcher` allows only `/mcp` and `/bridge/v1/*` routes, and agent identities never get user tools.

### Session secrets (spec 30, D87)

- **Asked for, not typed into chat.** `request_secret` creates a `Secret` input request; only an authenticated user can
  answer it, through `POST /api/input-requests/{id}/secret` (agent identities, MCP clients and bridge calls get `403`,
  D16). The generic answer path refuses secrets, and request logging leaves out that endpoint's body.
- **Where the value is:** the request body (TLS), the in-memory store, the environment of each `shell` command that
  uses it (`ExecRequest.Env`, never the container's environment or volume), `/run/otomo/secrets` on a tmpfs for
  external CLIs (`0700` folder, `0600` files, emptied when the server reconnects after a restart), and the outgoing
  request of a `web_fetch` header placeholder for an allowed host (sent only while the request stays on the same origin).
- **Where it isn't:** the database, the harness, thread entries, events, model context, logs, traces, diagnostics
  bundles, backups and exports. A no-leak test searches all of them for the value and its encodings.
- **Residual risks.** Code running in the sandbox during a command can read the value and send it anywhere the sandbox
  can reach, and a prompt-injected agent can ask for a secret with a plausible reason. Mitigations: the card shows
  the reason as the agent's words and the allowed hosts, `shell` stays under the approval policy with a "uses session
  secret" chip, secrets expire (24 h at most) and end on restart, and scrubbing keeps leaked values out of context and
  storage. User guide: [session secrets](guides/session-secrets.md).
- **Keep for this agent (spec 32 §6.7).** The one path where a value typed into a conversation is stored: only when the
  user ticks the box, encrypted as a workspace secret, referenced by a new agent config version attributed to that
  user. If the version can't be saved the secret is deleted again. Agents can't trigger it; the checkbox is the user's.

### Update checks (spec 25, D69)

- **The one outgoing request nobody configured.** In server mode the server asks `api.github.com` for otomo's releases
  a minute after start and every 6 hours, anonymously: no token, cookie or workspace data, only
  `User-Agent: otomo-server/<version>`. `Otomo:Updates:Check=false` turns it off; the desktop app's embedded server
  never asks (the app checks its own update feed, spec 24).
- **Untrusted answer.** Only tag names, the draft and prerelease flags and the publication time are read, the body is
  capped at 1 MB, and the links shown are built from the configured repository, never taken from the response.
- **No self-update.** The server shows the owner a notice and the commands for their deployment; it never downloads or
  runs anything. Clients compare API versions with `/api/meta` and stop at `/incompatible` instead of misbehaving.

### Home designs (spec 26, D70)

- **Designs are untrusted content.** Packs can come from other people and agents write designs, so a design can show,
  link and lead, but never act for the user: no intent sends a message, answers an approval, starts a job or changes
  data. Approvals asked from a styled or templated design open in a dialog outside the surface, and links that leave
  otomo show the full URL first.
- **Templates and CSS** are sanitized on the server and again in the client (allow-listed elements and attributes,
  CSS without external URLs or `@import`, spec 26 §8.1).
- **Script blocks** run in `<iframe sandbox="allow-scripts">` with an opaque origin and a policy without network
  (`connect-src 'none'`, no external scripts, styles, images or fonts). The frame document is served with
  `Content-Security-Policy: sandbox allow-scripts; …` and carries the same policy as a `<meta>`, so it also holds
  where a client shows it another way. The native apps load it from their web host's frame route (D73). A block gets only the data scopes its manifest declares (shown before install), may ask only for the
  intents it declares, and stores at most 64 KB per user and instance.
- **Template output** is sanitized twice with the same allow-list: AngleSharp on the server when a design is saved,
  DOMPurify in the browser on every render. `<otomo-block>` and `<otomo-link>` are inert custom elements whose
  attributes are options checked by the block (only `<otomo-link href>` becomes a link, `https:` only).
- **Assets** are accepted by their content (PNG, JPEG, WebP, GIF, AVIF, SVG, WOFF2; 5 MB each, 25 MB per pack) and
  served by hash, only if a pack of the workspace has them. SVG is served with the passive-content policy and used
  only through `<img>` or CSS, where it cannot run script. Fonts come only from theme tokens; CSS `@font-face` is
  removed.
- **Downloads** (URL import, GitHub, gallery indexes and their preview images) go through the outgoing client of
  `web_fetch`: `https` only, no private, loopback or link-local addresses after DNS, redirects checked again, 30 s and
  size limits. Zips are read with path checks (no absolute paths, `..`, backslashes or links), a 2,000-file limit and
  a compression-ratio limit. A gallery install uses the SHA-256 from the index on the server, never from the browser;
  an import from a URL that an agent asked for pins the hash of the zip shown in the approval. Gallery index entries
  are checked field by field and preview images must be raster images by their bytes, so the browser never contacts a
  gallery host. Nothing downloaded is run or rendered on the server.
- **Agents** (D71) write only the local pack. Drafts need no approval; changing a file the user's home page uses,
  switching the home page and installing a pack always ask, with a rendered before/after preview. Agents cannot
  delete packs, set the app-wide theme or turn on kiosk mode.
- **App-wide themes** apply only a theme's tokens to the rest of the app, never its CSS or background, and only themes
  that pass the contrast checks; status colors that do not stand out keep the defaults. Safe mode
  (`/?safe`, Ctrl/Cmd+Shift+H) ignores the home design and the app-wide theme.
- **Residual risks.** A block can show misleading content inside its own frame, and it can spend CPU: a frame that is
  not ready in 10 s, or that the host's long-task observer blames for blocking the page for more than 2 s, is unloaded
  with "Reload block", and at most 8 frames load at once.

### Interactive UI (spec 27, D75–D77)

- **Programs are data.** Agents write OpenUI Lang; the SPA maps component names to otomo's own Svelte components.
  There is no `{@html}` except through the markdown component's DOMPurify path, no way to set CSS or colors beyond
  the `tone` and `variant` enums, and blocks tagged `openui-js` are shown as code and never run. The renderer works
  under the production CSP without `'unsafe-eval'` or `'unsafe-inline'` scripts (zod runs `jitless`), in the browser
  and in the native apps (D38).
- **Generated UIs read but never act** (D77). There are no mutations and no custom actions that change anything.
  `@ToAssistant` sends a visible user message only on a click, queued behind a running answer, never steering it; on
  the home page it only fills in the composer (D70). The message is marked as a UI action and reaches the model as
  `<ui_action>` with the D16 note, because its text and context were written by the agent's UI: it grants nothing, and
  approvals and block lists apply. The server checks that the action's source is a block or artifact of that thread
  and keeps labels, form state and context within their limits.
- **No exfiltration from a program.** Images load only from otomo's `/api/…` URLs, `data:` URLs and the shown
  artifact's `data/` files; `@OpenUrl` takes `https:` only and shows the full URL in a dialog first; programs reach no
  network except otomo's read-only query tools (`home.*`, the data the home page already shows, and `file`, the shown
  artifact's own data files). A Playwright test checks that rendering sends no request to another host.
- **No secrets in forms.** Programs have no password or file inputs (`forbidden-input-type`), and the prompt tells
  agents to send users to Settings for keys. Form values are ordinary message content: stored in the transcript and
  sent to the model.
- **Checked on the server.** `Otomo.OpenUi` parses and validates every program the server stores (questions, artifacts,
  "Save as artifact") against the library and the limits of spec 27 §4.4 (64 KB, 2,000 statements, depth 32);
  `openui` artifacts accept only `index.oui` and `data/*.json|csv` files, served as text with `nosniff`.
- **Supply chain and privacy.** `@openuidev/lang-core` and `@openuidev/svelte-lang` are pinned exactly and listed in
  `third-party-licenses.json`. Their install-time telemetry is turned off where otomo installs packages
  (`OPENUI_TELEMETRY_DISABLED=1`, `DO_NOT_TRACK=1`); their runtime telemetry is opt-in and never set.
- **Residual risks.** A UI can show misleading content and buttons with persuasive messages; the transcript shows what
  a click sent, and it can only ever reach the agent as a marked message. Large programs cost CPU; the renderer stops
  at 5,000 nodes and queries refresh at most every 30 s and pause while the page is hidden.

## 5. HTTP security headers (DP-09)

Every response the server sends carries (unless the endpoint sets the header itself):

| Header | Value | Why |
|---|---|---|
| `X-Content-Type-Options` | `nosniff` | Browsers never guess a script or HTML type from content (uploads, artifacts). |
| `Referrer-Policy` | `same-origin` | URLs with IDs never leak to other sites. (`no-referrer` would make browsers send `Origin: null` on otomo's own POSTs.) |
| `Permissions-Policy` | camera, geolocation, payment, USB and similar features off; `fullscreen=(self)`, passkeys `self`, `microphone=(self)` | Nothing in otomo needs them, except the microphone for voice input ([spec 29](specs/29-speech-to-text.md)), which only the SPA's own origin gets; untrusted frames (other or opaque origins) cannot ask for any of them. |

Framing by other sites is blocked by the CSP's `frame-ancestors 'none'` (no `X-Frame-Options`, which every supported
browser replaces with it). The SPA (`index.html`) gets this Content-Security-Policy:

```
default-src 'self'; script-src 'self' 'sha256-…' (each inline script of index.html); style-src 'self' 'unsafe-inline';
img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self' ws://<host> wss://<host> (+ Otomo:Cors:AllowedOrigins);
media-src 'self' blob:; worker-src 'self'; frame-src 'self'; object-src 'none';
base-uri 'self'; form-action 'self'; frame-ancestors 'none'; manifest-src 'self'
```

The native apps serve their bundled SPA with the same policy, where `'self'` is the bundled origin (`app://0.0.0.1` on
Linux) and `connect-src` lists the active server's origin and its `ws:`/`wss:` counterpart instead of the request's host
(D38).

CORS allows only the native apps' origins and `Otomo:Cors:AllowedOrigins`, and exposes `ETag` and
`Content-Disposition` to them (If-Match edits and download names).

JSON responses get `default-src 'none'; frame-ancestors 'none'`. Scripts never get `'unsafe-inline'`, `'unsafe-eval'` or
`'wasm-unsafe-eval'`.

Responses that already set their own CSP keep it: artifact files and port previews are served with
`Content-Security-Policy: sandbox …` so they run in an opaque origin. Loosening the SPA's CSP to make untrusted content
work is not allowed (D16); such content must be isolated instead. The source of each directive is explained in spec 22
§9.1.

## 6. Operating otomo safely

- Run the server on a dedicated VM or host (T4) and keep the port on loopback; reach it through Tailscale or a reverse
  proxy with HTTPS.
- Set a setup token before exposing a fresh install, or read the generated one from the console.
- Back up `<DataDir>` (or the `otomo-data` volume) including `keys/`, and protect the backups like the secrets.
- Keep the server and sandbox images on the same version (spec 22 §5.4): the image's default sandbox image already
  matches; rebuild sandboxes after an upgrade when otomo offers it.
- Review approval policies before giving an agent the browser together with workspace control or delegation (D25).

## 7. Reporting a vulnerability

Open a private security advisory on the GitHub repository (Security → Report a vulnerability) instead of a public issue.
