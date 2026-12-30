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
| `POST /v1/browser/act` | `{ action: click\|type\|fill\|press\|select\|hover\|scroll\|check\|upload, ref?, text?, key?, value?, tabId?, direction?, amount?, paths? }` | `{ ok, note?, url }` |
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
| `browser_upload` | `{ ref, paths }` | External | Interrupted |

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
Downloads land in `workspace/downloads/`. File uploads into pages use `browser_upload` (`/v1/browser/act` with `action = upload` and sandbox paths, `setInputFiles`).

## 7. UI

- **Live view panel** (agent page and as a chat side panel): the streamed screen scaled to fit, connection state, lease indicator ("Agent is driving" / "You are driving"), buttons Take control / Give back, tab strip, URL bar (read-only unless driving), "Open full screen". Keyboard and mouse input forwarded when driving. Mobile: touch → mouse, a keyboard button.
- Tool cards for browser tools show the URL and a thumbnail of screenshots.
- Headless agents: no live view; a "Show last screenshot" action instead.
- **Screenshot** (BR-08): a camera button (in the toolbar next to "Open full screen", also in full screen; for headless agents next to "Show last screenshot") saves a screenshot of the active tab into the sandbox's `workspace/screenshots/`. A menu beside it chooses the visible area (default) or the full page. The toast that follows offers Open in Files, Copy path and Add to message (the path goes into the message box of the agent's current conversation, unsent).

## 8. Configuration & security

- DevTools port bound to loopback in the container only; never published.
- The profile can hold the user's logins for sites; the UI warns when enabling a browser on an agent that has `WorkspaceControl` or delegation enabled.
- Visiting pages is untrusted input (D16); snapshots are wrapped as tool output.
- `browser_evaluate` defaults to approval `Ask` even in `Auto` mode (`ToolApprovalOverride.AlwaysAsk`).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| BR-01 ✅ | `otomo-browser` Node service: persistent context, navigate, snapshot with refs, act, screenshot, tabs, evaluate, download | Unit tests with Playwright against local fixture pages |
| BR-02 ✅ | sandboxd: Xvfb/window manager management, start/stop of the browser service, `/v1/browser/*` forwarding | Endpoints work in the `full` image |
| BR-03 ✅ | Browser tools + `BrowserToolProvider` with post-action snapshots and screenshot handling | Tool tests with a fake sandbox session returning fixture snapshots |
| BR-04 ✅ | Lease service + takeover rules + `browser.lease` events | Tests: agent call during user lease fails with `browser_taken_over`; idle auto-release |
| BR-05 ✅ | Screen capture + input injection in sandboxd, server relay with lease-gated input | Manual: watch and click a page at ≥ 5 fps on a 2-vCPU sandbox |
| BR-06 ✅ | Live view UI + tool card rendering | Playwright with a fake screen stream |
| BR-07 ✅ | Reset profile action, docs for login hand-off pattern | Profile folder removed; doc added |
| BR-08 ✅ | "Screenshot" in the live view: save a screenshot of the running browser into the sandbox (issue #63) | `BrowserEndpointTests`, unit tests for the button and its toast, Playwright in `18-browser.e2e.ts` |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above unless a decision says so.

- **Decisions** made with the owner during M6: [D22](../decisions.md) (`browser_upload`), [D23](../decisions.md) (URL hosts as approval keys of navigate, tabs and download), [D24](../decisions.md) (a fresh screenshot for "Show last screenshot"), [D25](../decisions.md) (the §8 warning now). The user guide is [`docs/guides/browser.md`](../guides/browser.md).

- **Service (BR-01)**: `sandbox/browser/` (`server.mjs`, `browser.mjs`), copied to `/opt/otomo/browser/` in the full image. Plain ES modules for Node 20+ with no dependencies of their own: `playwright` is the image's global install (Playwright 1.66.0, found through `NODE_PATH`). It listens only on the Unix socket `~/.otomo/browser/browser.sock` (mode 0600 in a 0700 folder); it never opens a TCP port.
  - Chromium is launched with Playwright's default `--remote-debugging-pipe`: the DevTools protocol runs over a pipe and no debugging port exists at all, which is stricter than binding it to loopback (§8). Chromium flags are fixed in `chromiumArgs`; requests cannot add any.
  - Snapshots are Playwright's `ariaSnapshot({ mode: "ai" })`; actions resolve refs with `page.getByRef`. Refs belong to the latest snapshot. After a navigation they carry a frame prefix (`f2e5`); both forms are accepted. A ref that is not on the page fails at once (`ok: false` with a note), not after the 10 s action timeout.
  - Only `http:`, `https:`, `file:` and `about:blank` URLs can be opened (`400 invalid_url`). `javascript:` and `data:` URLs would run scripts past `browser_evaluate`'s approval, and they have no host for approval patterns.
  - Tabs have short IDs (`t1`, `t2`, …). A click that opens a tab (`target=_blank`, `window.open`) makes it the active tab, and the act result says so in `note`.
  - `act` also takes `direction` and `amount` (`scroll` without a ref; 600 px by default) and `paths` (`upload`, see the next point). `tabs` also has `op: list`. `check` with `value: false` unchecks.
  - **Uploads** (owner decision, M6): `act` gains `action: upload` with `paths` (`setInputFiles`; for a button that opens the file dialog, the dialog is answered). Paths are absolute, `~/…` or relative to the workspace, and must resolve (after links) to files under `/home/agent` (`400 path_outside_home`). The `browser_upload` tool uses it (§5.2 list below).
  - `evaluate` returns `{ ok, result, truncated, totalBytes }`: `result` is the value as JSON text, cut at 100 KB; a page error is `{ ok: false, error }`.
  - `download` saves into `~/workspace/downloads/`, which must resolve inside the workspace (`400 invalid_downloads_folder`). File names are the base name only, without control characters, at most 200 characters, and never overwrite: `report (1).csv`. URL downloads use the browser's cookies (`context.request`) and are capped at 200 MB (`413 download_too_large`). Navigating to a URL that starts a download answers `409 navigation_is_download`.
  - Headless contexts use the 1280×800 viewport. Headful ones use the window size instead (`viewport: null`, the window maximized on the 1280×800 display), so the live view shows the whole browser window with its own tab strip and address bar.
  - Errors are `{ errorCode, message }` like sandboxd's. Requests run one at a time.
  - Tests: `sandbox/browser/test/browser.test.mjs` (node's built-in test runner) against `tests/fixtures/web/`, with golden snapshots of the form, table and SPA pages in `tests/fixtures/web/snapshots/` (`UPDATE_GOLDEN=1` rewrites them). `npm --prefix web test` runs them with the web package's Playwright and Chromium (`web/tests/browser-service/run.mjs`), and `BrowserServiceImageTests` runs them inside the full image.
- **sandboxd (BR-02)**: `BrowserHost` starts the display and the service on the first `POST /v1/browser/start`, as managed processes named `xvfb`, `openbox` and `otomo-browser` (they show in the process list). Xvfb runs on `:99` (`OTOMO_DISPLAY`) at 1280×800×24 with `-nolisten tcp`; a stale lock from an earlier container start is removed first. Headless mode needs no display.
  - `/v1/browser/*` needs the `browser` capability (`409 browser_unavailable`), headful mode also `desktop` (`409 display_unavailable`). Routes other than `start`, `state` and `stop` answer `409 browser_not_running` before a start. `state` without a running service is `{ running: false, mode: null, tabs: [] }`. `stop` stops the service, the window manager and the display and waits for them (SIGKILL after 5 s).
  - The service location is `OTOMO_BROWSER_SERVICE` (default `/opt/otomo/browser/server.mjs`); sandboxd passes it `OTOMO_BROWSER_SOCKET`, `DISPLAY` and `NODE_PATH`. Request bodies are capped at 1 MB.
  - The full image is now built from the repository root (`docker build -f sandbox/images/full/Dockerfile … .`, with `Dockerfile.dockerignore` letting only the three service files in), so it can copy `sandbox/browser/`. `dev.sh`/`dev.ps1` changed accordingly. Playwright is pinned (`playwright@1.66.0`); `NODE_PATH=/usr/local/lib/node_modules` is set in the image. Added packages: `xdotool` 1:3.20160805.1-5.1 and `ffmpeg` 7:7.1.6-0+deb13u1 (Debian 13); Xvfb, openbox and Chromium (156) were there.
  - `ISandboxSession.Browser` (`ISandboxBrowser`) is the typed client; `FakeSandboxSession.Browser` (`FakeSandboxBrowser`) scripts pages, snapshots, act/evaluate/download results and a fake screen stream for tests.
  - Tests: `SandboxdBrowserTests` (real sandboxd with the repository's service and the web package's Playwright: capability errors, state before start, token, headless start/navigate/snapshot/act/evaluate/screenshot/stop, owner-only socket) and the Docker test `SandboxImageTests.Full_image_runs_the_browser_headful_and_headless_without_a_debugging_port` (headful and headless in the full image; no TCP listener besides sandboxd's, no `--remote-debugging-port`, socket mode 600).
- **Tools (BR-03)**: `BrowserToolProvider` (`Otomo.Runtime.Tools.Browser`) offers the 12 tools of §5.2; the registry keeps them when `Browser.Mode != Off` and a sandbox provider is available. Whether the image has the `browser` capability is only known once the sandbox runs, so a sandbox without it answers each call with `browser_unavailable` ("use a template based on the full image") instead of hiding the tools.
  - Every call holds the agent's lease for its duration (`browser_taken_over` when the user holds it, §6.1) and calls `browser/start` in the agent's mode first; that is cheap when the browser runs and also covers a restarted sandbox.
  - Results: action tools (`navigate`, `click`, `type`, `press`, `select`, `scroll`, `upload`) and `snapshot` return text: a headline ("Clicked e5." plus the service's note, e.g. a new tab), `Page: <title> — <url> (tab t1)`, a note that page content is untrusted, and the snapshot cut at 15,000 characters. The context builder wraps it in `<tool_output>` like every tool result. An action the page refused (stale ref, element not visible) is the error `action_failed` with the service's note. `browser_type` replaces the field's text (`fill`); `submit: true` then presses Enter on the same element.
  - `browser_screenshot` stores the PNG as a `FileObject` (origin `ToolOutput`, `screenshot-<UTC time>.png`; `MemoAsync`, so a rerun stores no second file) and returns `[text "Screenshot of <url> saved as <file>.", image]`. The context builder sends the latest 3 tool-result images as images (a user message right after the results) when the run's model supports vision; otherwise the model sees only the text line. So the tool needs no knowledge of the model, and a fallback model without vision still gets the text.
  - `browser_evaluate` has `DefaultApproval = AlwaysAsk`: it asks in every approval mode (Ask, Auto, Never) and allow rules do not skip it (spec 15 §6.1 rule 3 comes before rules 4–5); only a per-tool override in the agent's tool settings changes it, and block rules still apply. Its approval key is the expression. The value is cut at 100 KB with a note.
  - **Approval keys** (owner decision, M6): `browser_navigate`, `browser_tabs` and `browser_download` use the URL's host (lower case, without port), so `browser_*(*.evil.com)` blocks all three and `browser_navigate(*.github.com)` allows GitHub subdomains. `browser_upload` uses its first path. Limitation: block rules match the URLs the agent asks for; links the agent clicks and redirects a page makes are not checked against them.
  - `browser_download` returns `{ path, sizeBytes, note }` with the path relative to the workspace (`downloads/report.csv`).
  - The editor warning of §8 is the validator warning `browser_with_powerful_tools` on `browser.mode` (owner decision, M6: warn now), shown when the browser is on and `WorkspaceControl.Enabled` or `Delegation.Enabled` is set.
  - Tests: `BrowserToolTests` (fake sandbox browser serving the golden snapshots: catalog, declaration rules, lazy start per mode, post-action snapshots and the 15,000 cap, errors, screenshots for vision and non-vision models, tabs/evaluate/download/upload, approval rules in every mode), `BrowserToolCrashTests` (server killed mid-call: `browser_click` is interrupted and not replayed, `browser_navigate` runs again) and the validator tests.
- **Lease (BR-04)**: `IBrowserLeaseService` (`BrowserLeaseService`, a singleton in memory keyed by agent, so a server restart starts with no lease). Agent calls take it per call (several parallel calls share it) and get none while a user drives. "Take control" works whether or not an agent call is running: the running call finishes, later ones fail with `browser_taken_over`. Another user can take control from the one who drives; only the driver gives it back (`409 lease_not_held`).
  - Endpoints (tag `Browser`): `GET /api/sandboxes/{id}/browser` (mode, `available` — null until the sandbox runs, false for an image without a browser —, `running`, tabs, lease with the driver's display name and the idle timeout; it never starts the sandbox), `POST …/browser/takeover` (`409 browser_disabled` when the agent's browser is off) and `POST …/browser/giveback`. They are synchronous and answer the new lease (`200`). The sandbox is looked up through the workspace filter (`404 sandbox_not_found` for another workspace's).
  - `browser.lease` events on `agent:<id>` carry `{ agentId, driver: None|Agent|User, userId, since, reason }` and are sent on every change of driver (also when an agent call starts and ends, so the live view can show "Agent is driving").
  - **Idle release**: a timer from the injected `TimeProvider` checks 10 minutes after the last input of the driving user (screen input and taking control count) and releases the lease. The notice is the `browser.lease` event with `reason: "idle"`; the live view shows it as a banner ("Control went back to the agent after 10 minutes without input"). There is no thread entry, because the lease belongs to the agent, not to a thread.
  - `features.browser` follows `features.sandbox` (an image without a browser shows per sandbox, see `available`).
  - Tests: `BrowserLeaseTests` (holding per call, takeover/give back rules and events, idle release with `FakeTimeProvider`, input postpones it, restart, agent tools fail with `browser_taken_over` and reach nothing) and `BrowserEndpointTests` (the same through the API, events on the agent topic, `browser_disabled`, state of a running browser and of an image without one).
- **Screen (BR-05)**: capture is `ffmpeg -f x11grab -framerate 10 -video_size 1280x800 -i :99 -vf mpdecimate -fps_mode vfr -c:v mjpeg -q:v 6 -f mpjpeg -` (`ScreenHost` in sandboxd). Chosen over `xwd` + an encoder: one process, no per-frame process start, and `mpdecimate` gives "on change" for free (a static page sends one frame, then nothing until it changes). `-q:v 6` is about JPEG quality 70.
  - Measured in the full image (Chromium 156 headful on an animated page, 1280×800): 10.2 fps with ffmpeg at ≈ 6 % of one core and ≈ 17 KB per frame at both `--cpus=1` and `--cpus=2` (manual measurement); the Docker test `Full_image_streams_the_screen_at_5_fps_or_more_on_2_cpus_and_injects_input` measured 10.1 fps at `--cpus=2`, the whole container at 44 % of one core (mostly Chromium animating), ffmpeg 14 %.
  - One capture serves all open streams and runs only while at least one is open; a new stream gets the latest frame at once; a slow viewer drops old frames (bounded queue of 2), never the newest. `GET /v1/screen` answers `409 display_unavailable` for an image without a desktop and `409 display_not_running` before the browser runs headful.
  - Input: mouse and keys go to one long-running `xdotool -`; script lines are built only from integers and key names out of a fixed table (`ScreenInputCommands`, shared with tests), so no input can add an xdotool command such as `exec`. Coordinates are clamped to the screen; buttons 0/1/2 → X buttons 1/2/3; wheel → button 4/5 clicked `ceil(|deltaY| / 100)` times (1–10); unknown keys and malformed input are dropped. Text (≤ 1,000 characters, control characters removed) is typed by its own `xdotool type -- <text>` process with the text as an argument.
  - Server: `/ws/sandboxes/{id}/screen` (same origin and sign-in rules as the terminal) looks the sandbox up through the workspace filter (`404` for another workspace's), answers `409 browser_disabled` when the browser is off and `409 browser_headless` for a headless agent, starts the browser headful if it is not running, and relays. Client messages are forwarded only when they are text and the connection's user holds the lease at that moment (checked per message on the server); each forwarded message counts as the driver's activity for the idle release. Binary messages from clients are never forwarded.
  - **Still manual**: watching and clicking a real page by a person at ≥ 5 fps on a 2-vCPU sandbox (the Docker test automates frame rate and input injection, not how it feels in the live view).
- **Live view (BR-06)**: `BrowserView` is the "Browser" tab of the agent's computer page (`/agents/{id}/computer/browser`) and of the right panel beside the chat (opened from the chat header's globe button). It shows the lease ("Nobody is driving", "Agent is driving", "You are driving", "{name} is driving"), Take control / Give control back, the tab strip, the URL bar and "Open full screen" (an overlay inside the app, no platform API). It listens to `browser.lease` on `agent:<id>` and reads the state every 5 s, because tab changes by the agent have no event.
  - More endpoints (tag `Browser`): `GET …/browser/screenshot` (a fresh PNG of the active tab, `Cache-Control: no-store`, no lease needed; `409 browser_not_running` when the browser does not run, and it never starts the sandbox), `POST …/browser/navigate` `{ url }` (http/https only, `400 invalid_url`) and `POST …/browser/tabs` `{ op: new|activate|close, tabId?, url? }` (`400 invalid_tab_op`). Navigate and tabs need the caller to hold the lease (`409 lease_not_held`) and count as activity for the idle release. They are the user's own actions, so the agent's approval rules and block lists do not apply to them (they apply to every agent tool call, §5.2).
  - Input (`screen-input.ts`): pointer events become mouse input (touch and pen as the left button, so a tap clicks and a drag drags), the wheel becomes `wheel`, printable characters without Ctrl/Alt/Meta are sent as `text` (typed in the sandbox whatever its keyboard layout), named keys, F-keys and Ctrl/Alt/Meta shortcuts as key down/up. A hidden text field takes the keyboard focus; on touch screens a keyboard button focuses it and its input events (text, backspace, enter) are sent. Moves are sent at most about 30 times a second. Nothing is sent unless this user drives; the server checks again.
  - Frames are decoded with `createImageBitmap` and drawn on a canvas the size of the frame, scaled with `object-fit: contain`; only the newest frame waits while one decodes. The connection reconnects with the hub's backoff.
  - Headless agents: no live view; "Show last screenshot" loads the fresh screenshot (as an object URL, so native apps send their token).
  - Tool cards of browser tools show the page URL (from the result's `Page: … — <url>` line, else the `url` argument); expanded, they show thumbnails of image results (spec 19 §6.3).
  - The browser mode is set in the agent editor's "Sandbox & browser" section (Off, Headless, With live view) and shows the `browser_with_powerful_tools` warning there.
  - Tests: Playwright `18-browser.e2e.ts` with the fake screen stream (tool cards, live view in the panel and on the computer page, take control, URL bar, new tab, full screen, give back, headless screenshot, the warning); unit tests for input mapping, the screen URL and the card helpers; `BrowserEndpointTests` for the new endpoints. Not covered by an automated test: the idle banner (it needs the 10-minute timeout; the release and its event are tested on the server) and real touch input.
- **Profile reset and login hand-off (BR-07)**: `POST /api/sandboxes/{id}/browser/reset-profile` (`204`) stops the browser and deletes `/home/agent/.otomo/browser/profile` — only that folder — through the sandbox session (it starts the sandbox if needed; it also works when the browser is off or the image has none, since a profile can be left from before). It is refused with `409 browser_busy` while an agent call holds the lease. The button is in the agent editor's "Sandbox & browser" section, with a confirmation. Tests: `BrowserEndpointTests` (only the profile goes; downloads, other state files and the home stay; busy; repeat; 404), the full-image Docker test (the real folder is deleted and recreated empty on the next start) and the e2e test. The login hand-off pattern and the profile are documented for users in [`docs/guides/browser.md`](../guides/browser.md).
- **Saved screenshots (BR-08)**, from [issue #63](https://github.com/nor0x/otomo/issues/63): `POST /api/sandboxes/{id}/browser/screenshots` (tag `Browser`, `Browser_SaveScreenshot`) with an optional body `{ fullPage?, tabId? }` takes a fresh PNG through `ISandboxBrowser.ScreenshotAsync` and writes it with `WriteFileAsync` (mode `0644`, as the sandbox user) to `/home/agent/workspace/screenshots/screenshot-<yyyyMMdd-HHmmss>.png`, the time in UTC from the injected `TimeProvider`. A taken name gets `-2`, `-3`, … (checked with `stat`). It answers `201` with `Location` set to the file's content URL and `{ path, sizeBytes, url, title, takenAt }`, where `path` is relative to the workspace (`screenshots/screenshot-….png`, like `browser_download`'s) and `url`/`title` are the tab's at that moment.
  - Like `GET …/browser/screenshot` it needs no lease (it only reads the page, so it works while the agent or another user drives), never starts the sandbox or the browser (`409 browser_not_running`), answers `409 browser_disabled` when the browser is off and `404 sandbox_not_found` for another workspace's sandbox; sandbox write errors pass through as usual. It counts as sandbox activity for the idle suspend (`SandboxManager.Touch`), not as driver activity for the lease. It is the user's own action, so the agent's approval rules do not apply (as for navigate and tabs above). There is no sandbox files event to send; the browser view refreshes the file lists it has loaded instead.
  - The issue's open questions follow its proposals (to be confirmed by the owner): nothing enters the thread unasked (no `user.note`; only "Add to message", which the user still has to send); no retention, like `downloads/`; no chat attachment as a second action.
  - UI: `ScreenshotButton` (`web/src/lib/components/browser/`) is the camera button with a menu "Visible area" / "Full page". While saving it spins and is disabled; an error shows as a toast and in the button's title. On success a custom toast (`ScreenshotToast`) says "Saved to screenshots/…png" with **Open in Files** (`/agents/{id}/computer/files?path=<absolute path>`: the Files tab opens the folder and selects the file, `FileBrowser`'s `reveal`), **Copy path** and **Add to message**. "Add to message" puts `` `<absolute path>` `` into the message draft (`messageDraft(...).compose`): the thread beside the side panel, else the agent's latest thread (a new chat when there is none), which it then opens. The absolute path is used so it cannot be misread whatever the agent's working folder. The button is disabled while the browser does not run.
  - Tests: `BrowserEndpointTests` (writes the PNG through the fake sandbox and returns its path; without the lease, while an agent call holds it and while the user drives; `fullPage` and `tabId` passed through; unique names in the same second; `browser_not_running` without starting the sandbox; headless; `browser_disabled`; `404` across workspaces), `screenshot-button.svelte.spec.ts` (idle/saving/error, the menu, the toast and its actions) and `18-browser.e2e.ts` (save in the side panel and add the path to the message; full page on the computer page, open in Files, both files listed and the image previewed).

## 10. Tests

- Fixture web pages under `tests/fixtures/web/` served by a local HTTP server inside the test sandbox.
- Snapshot golden files for representative pages (form, table, SPA).

## 11. Open questions / later

- WebRTC streaming for lower latency/bandwidth.
- Using the user's own Chrome via an extension instead of the sandbox browser (out of scope; different trust model).
- Recording browser sessions as video artifacts.
