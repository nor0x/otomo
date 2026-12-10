# 10 — Browser

## 1. Goal & scope

Give agents a real browser inside their sandbox, headless or headful, with a persistent profile, browser tools for the model, and a live view in the UI where the user can watch and take over (D17).

**In scope:** browser modes, the browser service inside the sandbox (Chromium + Playwright), sandboxd browser endpoints, browser tools, accessibility snapshots with element refs, screenshots, the driver lease and human takeover, screen streaming and remote input for the live view, UI.

**Out of scope:** browsing from the server without a sandbox (`web_fetch` in spec 06 covers simple fetches).

## 2. Depends on

- 06 (tool registry), 09 (sandbox, `full` image, sandboxd), 15 (`ask_user` for handing control back).

## 3. Concepts

- **Browser mode** (`BrowserSettings.Mode`): `Off`, `Headless` (no display; screenshots only), `Headful` (Chromium on a virtual display `:99`, visible in the live view).
- **Element ref**: short ID (`e12`) assigned to interactive elements in an accessibility snapshot; tools act on refs instead of CSS selectors, so the model does not guess selectors.
- **Driver lease** (D17): exactly one holder at a time — `agent`, `user`, or none.

## 4. Data model

No new tables. The profile lives on the sandbox volume at `/home/agent/.otomo/browser/profile`. The lease is in-memory in the server (`IBrowserLeaseService`), keyed by agent; it is reset to none on server restart.

## 5. Contracts

### 5.1 Browser service in the sandbox

A small Node.js service `otomo-browser` (in the `full` image at `/opt/otomo/browser/`) wraps Playwright. sandboxd starts it on demand as a managed process and forwards `/v1/browser/*` to it over a Unix socket. It launches Chromium with `launchPersistentContext(profileDir, { headless, viewport: 1280x800, args: [...] })`; in headful mode on `DISPLAY=:99` (Xvfb started by sandboxd on first use, with a minimal window manager). The DevTools endpoint is never exposed outside the container (D17, Rakazo's loopback rule).

sandboxd endpoints (JSON):

| Method & path | Request | Response |
|---|---|---|
| `POST /v1/browser/start` | `{ mode: headless\|headful }` | `{ status }` (restarts if the mode differs) |
| `POST /v1/browser/stop` | | `204` |
| `GET /v1/browser/state` | | `{ running, mode, tabs: [{ id, url, title, active }] }` |
| `POST /v1/browser/navigate` | `{ url, tabId?, waitUntil? }` | `{ url, title, status }` |
| `POST /v1/browser/snapshot` | `{ tabId?, maxChars? }` | `{ url, title, snapshot }` — YAML-like accessibility tree with `[ref=eN]` on interactive nodes |
| `POST /v1/browser/act` | `{ action: click\|type\|fill\|press\|select\|hover\|scroll\|check, ref?, text?, key?, value?, tabId? }` | `{ ok, note?, url }` |
| `POST /v1/browser/screenshot` | `{ tabId?, fullPage?, ref? }` | `image/png` |
| `POST /v1/browser/tabs` | `{ op: new\|close\|activate, tabId?, url? }` | tab list |
| `POST /v1/browser/evaluate` | `{ expression, tabId? }` | `{ result }` (JSON-serialized, max 100 KB) |
| `POST /v1/browser/download` | `{ ref?, url? }` | `{ path }` saved under `workspace/downloads/` |
| `GET /v1/screen` (WebSocket) | | screen stream + input (§5.3) |

### 5.2 Browser tools

Registered by `BrowserToolProvider` when `Browser.Mode != Off` and the sandbox has the `browser` capability. All need `Sandbox | Browser`, check the lease, and call `browser/start` lazily.

| Tool | Args | Risk | Replay |
|---|---|---|---|
| `browser_navigate` | `{ url, tabId? }` | External | Safe |
| `browser_snapshot` | `{ tabId? }` | ReadOnly | Safe |
| `browser_click` | `{ ref, tabId? }` | External | Interrupted |
| `browser_type` | `{ ref, text, submit? }` | External | Interrupted |
| `browser_press` | `{ key }` | External | Interrupted |
| `browser_select` | `{ ref, value }` | External | Interrupted |
| `browser_scroll` | `{ direction, amount? }` | ReadOnly | Safe |
| `browser_screenshot` | `{ fullPage?, ref? }` | ReadOnly | Safe |
| `browser_tabs` | `{ op, tabId?, url? }` | External | Safe |
| `browser_evaluate` | `{ expression }` | External | Interrupted |
| `browser_download` | `{ ref?, url? }` | External | Safe |

- Action tools return a fresh compact snapshot of the page after the action (so the model sees the result without another call), truncated to 15,000 characters.
- `browser_screenshot` returns an image `ToolContent` (stored as a `FileObject`, origin `ToolOutput`); if the model lacks vision, it returns "screenshot saved as <file>" text instead.
- `ApprovalKey` for `browser_navigate` is the URL's host, so allow/block patterns like `browser_navigate(*.github.com)` work (spec 15).

### 5.3 Live view (screen streaming)

- sandboxd `GET /v1/screen` (WebSocket): captures the Xvfb display and sends frames; receives input events.
- v1 encoding: JPEG frames (quality 70) captured on change at up to 10 fps by a small capture loop (`ffmpeg -f x11grab` piped as MJPEG, or `xwd` + encoder — choose the simplest that meets 10 fps at 1280×800 on 1 vCPU; record the choice). Frame message: binary `[1 byte type=1][jpeg bytes]`.
- Input messages (text JSON): `{ "type": "mouse", "x", "y", "button", "action": down|up|move|wheel, "deltaY"? }`, `{ "type": "key", "key", "action": down|up }`, `{ "type": "text", "text" }`; injected with `xdotool`.
- The server relays `/ws/sandboxes/{id}/screen` to sandboxd. Input from the client is dropped unless the client's user holds the lease (§6.1).

## 6. Behavior

### 6.1 Driver lease and takeover (D17)
- `IBrowserLeaseService.Acquire(agentId, holder)` / `Release`. Agent tools acquire `agent` for the duration of one tool call, unless the user holds it.
- **Take over**: the user clicks "Take control" in the live view → lease = `user`, emit `browser.lease`. While the user holds it, agent browser tools fail immediately with `browser_taken_over` ("The user has taken control of the browser. Use ask_user if you need to wait for them to hand it back.").
- **Hand back**: "Give control back" → lease = none; the next agent call acquires it.
- If the user is idle in the live view for 10 minutes while holding the lease, it is released automatically with a notice.
- Typical flow for logins/CAPTCHAs: the agent calls `ask_user("Please log in to X in the live view, then press Done")`; the user takes over, logs in, hands back, answers.

### 6.2 Lifecycle
The browser starts on the first browser tool call (or when the user opens the live view of a headful agent) and stops when the sandbox suspends. The profile persists on the volume (cookies, logins survive). "Reset browser profile" in the UI deletes the profile folder.

### 6.3 Downloads and uploads
Downloads land in `workspace/downloads/`. File uploads into pages use `browser_act` with `action = upload` and a sandbox path (`setInputFiles`).

## 7. UI

- **Live view panel** (agent page and as a chat side panel): the streamed screen scaled to fit, connection state, lease indicator ("Agent is driving" / "You are driving"), buttons Take control / Give back, tab strip, URL bar (read-only unless driving), "Open full screen". Keyboard and mouse input forwarded when driving. Mobile: touch → mouse, a keyboard button.
- Tool cards for browser tools show the URL and a thumbnail of screenshots.
- Headless agents: no live view; a "Show last screenshot" action instead.

## 8. Configuration & security

- DevTools port bound to loopback in the container only; never published.
- The profile can hold the user's logins for sites; the UI warns when enabling a browser on an agent that has `WorkspaceControl` or delegation enabled.
- Visiting pages is untrusted input (D16); snapshots are wrapped as tool output.
- `browser_evaluate` defaults to approval `Ask` even in `Auto` mode (`ToolApprovalOverride.AlwaysAsk`).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| BR-01 | `otomo-browser` Node service: persistent context, navigate, snapshot with refs, act, screenshot, tabs, evaluate, download | Unit tests with Playwright against local fixture pages |
| BR-02 | sandboxd: Xvfb/window manager management, start/stop of the browser service, `/v1/browser/*` forwarding | Endpoints work in the `full` image |
| BR-03 | Browser tools + `BrowserToolProvider` with post-action snapshots and screenshot handling | Tool tests with a fake sandbox session returning fixture snapshots |
| BR-04 | Lease service + takeover rules + `browser.lease` events | Tests: agent call during user lease fails with `browser_taken_over`; idle auto-release |
| BR-05 | Screen capture + input injection in sandboxd, server relay with lease-gated input | Manual: watch and click a page at ≥ 5 fps on a 2-vCPU sandbox |
| BR-06 | Live view UI + tool card rendering | Playwright with a fake screen stream |
| BR-07 | Reset profile action, docs for login hand-off pattern | Profile folder removed; doc added |

## 10. Tests

- Fixture web pages under `tests/fixtures/web/` served by a local HTTP server inside the test sandbox.
- Snapshot golden files for representative pages (form, table, SPA).

## 11. Open questions / later

- WebRTC streaming for lower latency/bandwidth.
- Using the user's own Chrome via an extension instead of the sandbox browser (out of scope; different trust model).
- Recording browser sessions as video artifacts.
