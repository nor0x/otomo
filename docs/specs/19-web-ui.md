# 19 — Web UI

## 1. Goal & scope

Build the SvelteKit SPA (D9) that is the whole user interface in the browser and inside the native apps: app shell and navigation, workspace overview, agent list with live status, the chat (markdown, attachments, slash commands, streaming, tool/approval/question cards, artifacts, terminal fallback), and the pages other specs describe. This spec owns the **frameworks, structure and shared components**; feature pages are specified in their own specs' UI sections and built on what is defined here.

**In scope:** project structure, routing, API client, realtime client, state management, design system and theming, layout (desktop and mobile), the chat experience, command palette, onboarding, PWA basics, the `NativeBridge` abstraction, i18n scaffolding, accessibility, testing setup.

**Out of scope:** page content owned by other specs (agent editor 05, knowledge 11, jobs 16, ...).

## 2. Depends on

- 01 (`RD-05` scaffold), 03 (auth, events, OpenAPI client). Chat features depend on 06; cards on 14/15.

## 3. Concepts

- **Server connection**: base URL + auth mode (same-origin cookie in the browser; bearer token in native apps), provided by the `NativeBridge` or by the page origin.
- **Live data**: REST for loading, SignalR events for updates, refetch on reconnect (spec 03 §5.7).

## 4. Data model

Client-side only. Persistent UI state lives on the server as `UserPreference` (spec 20) — not in `localStorage` — except the native server-profile selection (owned by the native app). Until spec 20 adds `UserPreference` (M7), the appearance preference (theme, accent, density, right-panel width) is kept in `localStorage` (`otomo.appearance`, theme by mode-watcher) and moves to the server then.

## 5. Contracts

### 5.1 Project structure (`web/src`)

```
lib/
  api/            client.ts (openapi-fetch + middleware), schema.d.ts (generated), errors.ts
  realtime/       hub.svelte.ts (SignalR connection, topics, event dispatch)
  state/          session.svelte.ts, agents.svelte.ts, inbox.svelte.ts, notifications.svelte.ts,
                  thread.svelte.ts (ThreadStore), preferences.svelte.ts
  native/         bridge.ts (NativeBridge interface), web-bridge.ts, maui-bridge.ts
  components/
    ui/           shadcn-svelte components (button, dialog, sheet, tabs, dropdown, toast, ...)
    chat/         MessageList, EntryView, AssistantMessage, ToolCallCard, ApprovalCard, QuestionCard,
                  ArtifactCard, DelegationCard, NoticeView, Composer, SlashMenu, AttachmentChip, PlanChecklist
    markdown/     Markdown.svelte (streaming-safe), CodeBlock (Shiki), Mermaid (lazy), Math (KaTeX, lazy)
    artifacts/    renderers (spec 14)
    terminal/     Terminal.svelte (xterm.js)
    common/       ModelPicker, AgentAvatar, StatusDot, JsonView, JsonSchemaForm, EmptyState, ...
  i18n/           en.json, t.ts
routes/           (see §5.2)
```

### 5.2 Routes

| Route | Page | Spec |
|---|---|---|
| `/setup`, `/login`, `/connect` | first-run setup, login, native server profiles | 03, 21 |
| `/` | workspace overview (dashboard widgets) | 17, 20 |
| `/inbox` | pending input requests | 15 |
| `/agents` · `/agents/new` | agent list · template gallery | 05 |
| `/agents/[agentId]` | redirects to the latest thread or an empty new chat | 06 |
| `/agents/[agentId]/threads/[threadId]` | chat | 06, this spec |
| `/agents/[agentId]/settings/[[section]]` | agent editor | 05 |
| `/agents/[agentId]/computer/[[tab]]` | terminal · files · ports · browser live view | 09, 10 |
| `/agents/[agentId]/runs` · `/agents/[agentId]/logs` | run history · logs | 06, 18 |
| `/runs/[runId]` | run trace | 18 |
| `/artifacts` · `/artifacts/[artifactId]` | gallery · viewer | 14 |
| `/jobs` · `/jobs/[jobId]` | jobs | 16 |
| `/knowledge` · `/knowledge/[kbId]/[[tab]]` | knowledge | 11 |
| `/skills` · `/skills/[skillId]` | skills | 12 |
| `/usage` · `/logs` | usage · global logs | 18 |
| `/settings/[[section]]` | settings | 20 |

Spec 23 (agents first) changes this table: `/` is the room (§7.2), each agent has a space at `/agents/[agentId]/…` with the tabs Chat, Profile (`/agents/[agentId]/profile`), Activity and Settings (§7.3, §7.4), and `/library` lists artifacts, knowledge and skills (§7.7).

All routes except `/setup`, `/login`, `/connect` require a session; a root `+layout.ts` loads `/api/meta` and `/api/me` and redirects (`/setup` while the server needs setup, except for a native app on a remote profile, which goes to `/connect`, D58; `/login?next=<path>`; `next` must be a same-app path). The load reads the URL untracked, so it runs on startup and when login, logout or setup navigate with `invalidateAll`, not on every navigation. Pages are grouped as `routes/(auth)/` (setup, login, connect) and `routes/(app)/` (everything inside the app shell).

### 5.3 API client
- `openapi-fetch` typed by the generated `schema.d.ts`.
- Middleware: base URL from the active server connection; `Authorization: Bearer` (native) or cookies (`credentials: 'include'` same-origin); `X-Otomo-Client: web`; parses Problem Details into `ApiError { status, errorCode, title, detail, errors }`; 401 → redirect to `/login` (or `/connect` in native).
- **TanStack Query** (`@tanstack/svelte-query`) for REST data: query keys per resource (`['agents']`, `['agent', id]`, ...). Realtime events patch or invalidate queries (e.g. `agent.status` patches the agent in `['agents']`).

### 5.4 Realtime client
`hub.svelte.ts` wraps `@microsoft/signalr`: connects with the token factory (native) or cookies, automatic reconnect with backoff, exposes `$state` `status: 'connected' | 'reconnecting' | 'offline'`, `subscribe(topics)` returning an unsubscribe function (ref-counted per topic), and `on(type, handler)`. On reconnect it resubscribes and emits a `resynced` signal that stores use to refetch.

### 5.5 `ThreadStore`
One instance per open thread:
- Loads the last 100 entries; `loadOlder()` pages with `beforeSeq`.
- Applies `entry.appended`, `entry.delta` (append text/reasoning/tool-call deltas to the streaming entry by `seq`, creating a placeholder if the delta arrives first), `entry.updated` (replace), `run.status`, `toolCall.status`.
- Ignores events with `seq` ≤ the last sealed seq it has; on `resynced`, fetches `afterSeq = lastSeq`.
- Exposes `entries`, `activeRun`, `plan`, `pendingInputs` as runes.
- Streaming text is rendered at most every 50 ms (requestAnimationFrame batching).

### 5.6 `NativeBridge`

```ts
export interface NativeBridge {
  readonly platform: 'web' | 'windows' | 'macos' | 'linux' | 'ios' | 'android';
  readonly isNative: boolean;
  getConnection(): Promise<{ baseUrl: string; token: string | null; profileId: string | null }>;
  listProfiles(): Promise<ServerProfile[]>;
  addProfileByPairing(url: string, code: string, name: string,
                      options?: { allowPrivateHttp?: boolean }): Promise<ServerProfile>; // switches to it (reloads)
  switchProfile(profileId: string): Promise<void>;     // reloads the app
  removeProfile(profileId: string): Promise<void>;
  scanQrCode(): Promise<string | null>;                 // mobile only; null if unsupported
  notify(n: { title: string; body: string; route?: string }): Promise<void>;
  setBadgeCount(count: number): Promise<void>;
  setThemeColor(theme: { color: string; dark: boolean }): Promise<void>; // `#rrggbb` behind the system bars (spec 26 §6.7)
  pushState(): Promise<'unsupported' | 'denied' | 'subscribed' | 'unsubscribed'>; // Web Push (spec 15 HL-09)
  subscribePush(vapidPublicKey: string): Promise<PushSubscriptionJSON | null>;     // null if unsupported or refused
  unsubscribePush(): Promise<string | null>;                                       // the removed endpoint
  pickAndUploadFiles(opts: { multiple: boolean; accept?: string[] }): Promise<FileDto[]>; // native uploads directly
  share(data: { title?: string; text?: string; url?: string; fileId?: string }): Promise<void>;
  openExternal(url: string): Promise<void>;
  onDeepLink(handler: (route: string) => void): () => void;
  getAppLock(): Promise<{ available: boolean; enabled: boolean }>; // mobile app lock (spec 21 NA-09, D43)
  setAppLock(enabled: boolean): Promise<void>;                      // asks for the device credential first
  onResume(handler: (info: { backgroundMs: number }) => void): () => void; // the app came back from the background
  getDesktopSettings(): Promise<DesktopSettingsState>;   // desktop apps (spec 21 NA-11, D48, D49); available: false elsewhere
  setDesktopSettings(s: DesktopSettings): Promise<DesktopSettingsState>; // restarts the embedded server when it must
  passkeysSupported(): Promise<boolean>;            // WebAuthn for this server (spec 03 API-11, D57); false in the native apps
  createPasskey(options: PasskeyOptionsJson): Promise<PasskeyCredentialJson | null>; // null if cancelled
  getPasskey(options: PasskeyOptionsJson): Promise<PasskeyCredentialJson | null>;    // null if cancelled
}
```

Native apps share a `fileId` as the file itself and report a failed download as `download_failed`; deep links (also clicked notifications) arrive through `onDeepLink`, a pairing link as `/connect?pair=…` (spec 21 NA-08, D42, §9.1). `web-bridge.ts` implements it with browser APIs (same-origin connection, `Notification` API, `<input type=file>` + upload, Web Share where available). `maui-bridge.ts` calls the native side (spec 21). The bridge is chosen at startup by `window.__OTOMO_NATIVE__`. Web Push uses the push-only service worker `static/sw.js` (registered by `subscribePush`; UI-14 adds the manifest); the MAUI bridge reports `unsupported` until native push exists (spec 15 §11).

## 6. Behavior

### 6.1 Design system
- Tailwind CSS v4 + shadcn-svelte (bits-ui) components, `lucide-svelte` icons, `svelte-sonner` toasts.
- Theme tokens as CSS variables (background, foreground, muted, accent, border, status colors for each `AgentStatus`, risk colors for approvals). Light, dark, system. Accent color and density (comfortable/compact) from the `appearance` preference (spec 20).
- Typography: system UI font stack; monospace for code/terminal; base size adjustable.
- Motion: short transitions only; respect `prefers-reduced-motion`.

### 6.2 Layout
- **Desktop (≥ 1024 px)**: left sidebar (collapsible) with nav (Overview, Inbox with badge, Agents with pinned agents and status dots, Artifacts, Jobs, Knowledge, Skills, Usage, Settings) and connection indicator; main area; optional **right panel** (resizable, remembers width) for artifacts, plan, live view, files, terminal, trace.
- **Tablet (640–1023 px)**: sidebar as an overlay; right panel as a sheet.
- **Mobile (< 640 px)**: bottom tab bar (Overview, Inbox, Agents, More); chat full-screen; panels as full-height sheets; composer sticks above the keyboard (`visualViewport` handling); safe-area insets.
- **Command palette** (`Ctrl/Cmd+K`): jump to agents, threads (title search), pages, and run actions (new thread, open terminal, toggle theme).
- Keyboard shortcuts: `Ctrl/Cmd+K` palette, `Ctrl/Cmd+N` new thread, `Esc` stop generating (while focused in chat), `Ctrl/Cmd+/` shortcut help.
- Spec 23 replaces the sidebar with the agent rail (§7.1: the agents' avatars, then shortcuts) and the overview with the room (§7.2); tablets and phones follow spec 23 §7.1.

### 6.3 Chat
- **Header**: agent avatar, name, status, thread title (inline edit), model badge, buttons: Computer (terminal/files/live view), Artifacts, Trace, Agent settings, thread menu (pin, archive, delete, export markdown).
- **Thread list** (left column within the agent on desktop, a sheet on mobile): pinned, recent, search, "New thread".
- **Message list**: renders entries by type —
  - user messages with attachment chips and images;
  - assistant messages: streaming markdown (GFM, tables, task lists, Shiki code blocks with copy, mermaid and KaTeX lazy-loaded), collapsible reasoning ("Thought for 12 s");
  - tool calls: compact cards (icon, tool name, one-line summary of arguments, status spinner/check/error, duration); expand for full arguments and result, with its images as thumbnails that open in full size (loaded only then; an image that does not load shows its name); consecutive read-only calls group ("Read 5 files");
  - approval and question cards (spec 15), artifact cards (spec 14), delegation cards (spec 17), notices (subtle), errors (with retry button);
  - plan checklist pinned at the top of the list while a run is active.
- **Composer**: auto-growing textarea; attachments by button, drag-and-drop, and paste (images); upload progress chips; **slash menu** on `/` with built-in commands (`/new`, `/stop`, `/terminal`, `/files`, `/artifacts`, `/plan`, `/settings`, `/trace`) and user-defined commands (spec 20) that expand their prompt template (with `{{input}}` for the rest of the line); `@` opens an agent picker that inserts `@slug` (useful with delegation). Enter sends, Shift+Enter newline. While a run is active: the send button becomes **Steer** (default) with a dropdown "Queue instead", and a **Stop** button appears. **On phones (< 640 px)** the empty composer is one row, with Stop in place of Send while something can be stopped. Focusing it, or having text or attachments in it, opens it to two rows: the textarea at full width, and below it attach and voice input on the left, Stop and Send on the right. Its buttons are 44 px and Send, Steer and Queue show icons only (their names stay for screen readers). Its placeholder is the short "Message…", so it fits on the one row. It is not focused when a chat opens, and it closes after a message is sent and when the user leaves it empty.
- **Run status line** under the last message: "Thinking…", "Running shell: npm test", "Waiting for your approval", elapsed time; tokens/cost on hover.
- **Terminal fallback**: "Open terminal" in the header or `/terminal` opens the terminal panel (spec 09) for the agent's sandbox; for external-CLI agents, "Open in terminal" runs the CLI interactively (spec 08).
- Scroll behavior: stick to bottom while streaming unless the user scrolled up ("Jump to latest" button).
- Spec 23 §7.6 adds mentions: `@slug` brings other agents into the thread as guests (chips, a recipient line, guest turn cards and guest messages, the header's guest stack and Invite, the Joined list), and the agent's living avatar in the header (§6.2).

### 6.4 Onboarding
After setup (or on first embedded launch): a 3-step wizard — (1) add a model provider and test it (spec 04), (2) check the sandbox engine with guidance if missing (spec 09), (3) create the first agent from a template (spec 05) → open its chat. Skippable; reachable later from Settings.

### 6.5 PWA
Web manifest (name, icons, theme color) and a service worker used only for Web Push (spec 15): no app-shell caching, no offline data (D55).

### 6.6 Accessibility & i18n
- All interactive elements reachable by keyboard; bits-ui ARIA patterns; visible focus rings; live region announcing new assistant messages (polite) and approval requests (assertive).
- Strings through `t('key')` with `en.json` only in v1, so translations can be added later.

## 7. UI

This whole spec is UI: the routes are in §5.2 and the layout, chat, onboarding and PWA behavior in §6. Page content owned by other specs is described in their UI sections.

## 8. Configuration & security

- Markdown rendering sanitizes HTML (DOMPurify) — no raw HTML from model output executes; links open with `rel="noopener noreferrer"` and external links show the target host on hover.
- No tokens in `localStorage` in the browser (cookie auth); in native apps the token comes from the bridge (secure storage) and stays in memory.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| UI-01 ✅ | Design system setup: Tailwind v4 tokens, shadcn-svelte components, themes, appearance preference wiring | Light/dark/system switch; accent color applies everywhere |
| UI-02 ✅ | API client middleware, `ApiError`, TanStack Query setup | Unit tests for error parsing and auth header logic |
| UI-03 ✅ | Realtime hub client with topics, reconnect, `resynced` | Test against a mock hub; status indicator updates |
| UI-04 ✅ | App shell: sidebar, bottom tabs, right panel, responsive breakpoints, command palette, shortcuts | Playwright at 1280, 800, 390 widths |
| UI-05 ✅ | Auth pages: setup, login; session guard in root layout | Playwright: setup → login → overview |
| UI-06 ✅ | `NativeBridge` interface + web implementation | Unit tests with mocked browser APIs |
| UI-07 ✅ | Markdown renderer (streaming-safe, Shiki, mermaid, KaTeX lazy, DOMPurify) | XSS test strings render inert; streaming partial code fences render without flicker |
| UI-08 ✅ | `ThreadStore` with delta merge and resync | Unit tests with event sequences incl. out-of-order delta/appended |
| UI-09 ✅ | Chat: message list, entry renderers, tool cards with grouping, reasoning, plan, status line, scroll behavior | Playwright against the fake provider: streamed answer and two tool calls render correctly |
| UI-10 ✅ | Composer: attachments (button, drop, paste), slash menu (built-in + user commands), `@` agent picker, steer/queue, stop | Playwright |
| UI-11 ✅ | Thread list, header actions, export markdown | Playwright |
| UI-12 ✅ | Workspace overview page using layout widgets (spec 20) and live agent status | Playwright with two agents changing status |
| UI-13 ✅ | Onboarding wizard | Playwright on a fresh server |
| UI-14 ✅ | PWA manifest + service worker (push only), i18n scaffolding, accessibility pass (axe) | Lighthouse PWA installable; axe shows no serious violations on main pages |

### 9.1 Implementation notes

- **Markdown** (`lib/components/markdown`): `marked` (GFM) → DOMPurify → `{@html}`. The source is split into top-level blocks; finished blocks keep their DOM node while streaming and only the last block re-renders, and an unclosed code fence is closed for rendering so partial code never flickers between paragraph and code. Shiki, KaTeX and mermaid load on first use (dynamic `import()`); highlighted code is cached so a re-rendered block swaps in synchronously. Raw HTML in model output is sanitized: scripts, event handlers, `style`, forms, frames, `javascript:` URLs are removed. Images load only from otomo itself (`/api/...`, same origin) or `data:` URLs; remote images render as a link "Image: alt" (no tracking pixels). Any other image destination is at best a path in the agent's workspace and renders as the text "Image: alt"; where the message carries the server's copy of that file (`images`, spec 06 §9.1), `workspace-images.ts` puts a `ServerImage` in its place: a thumbnail that opens in full size, loaded with the bearer token in native apps (D60). KaTeX runs with `trust: false`; mermaid with `securityLevel: 'strict'` and its SVG is sanitized again.
- **`ThreadStore`** (`lib/state/thread.svelte.ts`, API types in `lib/api/threads.ts`):
  - "Ignores events with `seq` ≤ the last sealed seq" is applied per entry: an event for an entry the store already has sealed is ignored. A steering message can be sealed after an assistant entry that is still streaming, so a single high-water mark would drop that entry's deltas.
  - The `entry.appended` of a streaming entry carries the payload of its first commit, so a placeholder's streamed text is kept when it is longer than (and starts with) the server's copy; deltas queued before a seal are dropped.
  - A gap in `seq` on `entry.appended` fetches `afterSeq = <last confirmed seq>`; on `resynced` the store fetches after `min(lastSeq, first streaming seq − 1)` (paging while `hasMore`) and refetches the thread detail. `run.status` and `thread.updated` refetch the detail too (active run, queued runs, plan).
  - Events that arrive while the first page loads are applied after it. `pendingInputs` are `input.request` entries without an `input.response`.
  - Tool call status, progress and timings come from `toolCall.status`/`progress` events, `tool.result` entries, and `GET /api/runs/{id}` (fetched once per run shown).
- **Chat routes:** the existing `[id]` parameter is kept (`/agents/[id]/threads/[threadId]`, like `/agents/[id]/settings`). `/agents/[id]` redirects to the latest thread or to `/agents/[id]/threads/new`, the empty chat that creates its thread with the first message (`POST /api/agents/{id}/submissions`). Agent cards in the list open the chat.
- **Chat rendering** (`lib/components/chat`):
  - `buildItems` (`chat-items.ts`) turns entries into messages, tool cards and notes. A tool call's card shows its `tool.result`; a result whose call is on an older page gets its own card. Assistant entries without text or reasoning show only their tool calls.
  - Consecutive calls of read-only tools (`read_file`, `list_files`, `search_files`, `knowledge_search`, `load_skill`, `get_agent_status`) form one group ("Read 5 files"), also across steps, as long as no text is shown between them.
  - Reasoning is collapsible and labeled "Thinking…" while streaming and "Thoughts" after: the server does not record how long reasoning took, so there is no "Thought for 12 s" yet.
  - `input.request`, `artifact.published` and `delegation` entries render as placeholder cards that name the milestone of their spec (15 → M3, 14 → M5, 17 → M7). `error` entries with `retryable` offer Retry (`POST /api/runs/{id}/retry`).
  - The plan checklist is pinned at the top only while a run is active. The status line derives its text from the active run and its running tool call; tokens and cost of the active run show on hover.
  - The message list follows new content through a `ResizeObserver` while the user is at the bottom (so lazy highlighting and images also keep it there), and loads older pages when scrolled near the top.
  - The message list scrolls vertically only. Long words wrap (`wrap-break-word` on the list, inherited by every message); code blocks, tables and `<pre>` scroll inside their own box; text beside other items in a row can shrink (`min-w-0`). `56-chat-overflow.e2e.ts` checks it with wide content at desktop and mobile widths.
- **e2e:** `scripts/e2e-server.sh` sets `Otomo:Testing:FakeScriptsDir` to `web/tests/e2e/scripts`; each `<model>.json` there is a scripted model of the `Fake` provider. `tests/e2e/helpers.ts` signs in and creates a `Fake` connection and an agent using a script.
- **Composer** (`composer.svelte`, `composer-menu.ts`, `attachments.svelte.ts`):
  - The attach button goes through `NativeBridge.pickAndUploadFiles` (the bridge uploads; the chip shows an indeterminate state until it returns). Dropped and pasted files upload with `XMLHttpRequest`, which reports progress. Send waits until no upload is running; chips of failed uploads stay with their error and are not sent.
  - The slash menu opens for `/` at the start of the message; the `@` picker for `@` at a word start (agents from `GET /api/agents`, matched by slug, then by any word of the name). Both are an ARIA combobox listbox: arrows move, Enter/Tab choose, Esc closes. A message that is exactly a command (`/stop`) runs it on Enter.
  - Built-in commands: `/new`, `/stop`, `/plan` (shows the plan also when no run is active), `/settings`. `/terminal` and `/files` open the agent's sandbox terminal or files in the right panel (spec 09 SB-13). `/artifacts` (spec 14, M5) and `/trace` (spec 18, M7) say which milestone brings them. User-defined commands come with spec 20 (M7); until then the menu lists only built-ins.
  - **Drafts** (`state/message-drafts.svelte.ts`): unsent text stays in the box of its thread, and of the agent's new chat, until it is sent or cleared. It is kept in memory and in the tab's `sessionStorage` (`otomo.draft.<agentId>.<threadId|new>`), so it survives navigation and a reload but not closing the tab; signing out removes all drafts. Attachments are not part of a draft. Text from a `compose` intent (spec 26 §6.6) goes above a draft the user typed, and replaces composed text the user left unchanged.
  - While a run is active the send button is **Steer**; its menu offers **Queue instead**; **Stop** cancels the active run (`POST /api/runs/{id}/cancel`), as does Esc in the message box.
- **Thread list and header** (`thread-list.svelte`, `thread-actions.svelte`, `thread-title.svelte`, layout `routes/(app)/agents/[id]/threads/+layout.svelte`):
  - The list loads all of the agent's threads and searches their titles in the browser (the list endpoint has no search parameter). "Show archived" lists archived threads; archived chats can be opened and unarchived. `thread.updated` and `run.status` events refresh it (a spinner marks threads with an active run).
  - The title is edited inline in the header (also "Rename" in the thread menu). Title and pin are last-writer-wins: `PATCH /api/threads/{id}` has no ETag (spec 06 §9.1).
  - Archiving or deleting the open chat goes to `/agents/[id]`, which opens the latest active chat or a new one. Delete asks first; a busy thread is refused by the server (`409 thread_busy`).
  - "Open terminal" opens the sandbox terminal in the right panel (`shell.openSandbox`); Computer opens `/agents/[id]/computer` (spec 09 SB-13). Artifacts and Trace say which milestone brings them (M5, M7). The model badge shows the agent's primary model.
  - **Export as Markdown** is built in the browser from all entries (`GET …/entries` paged): messages, attachments, one line per tool call with its status and result (cut at 2,000 characters), notices, errors and compaction summaries; reasoning is left out. It downloads through a Blob link; a native save dialog comes with spec 21.
- **Workspace overview** (`routes/(app)/+page.svelte`, `components/overview/`): a fixed layout per D18 (spec 20 widgets and the spec 17 workspace status API are M7). The agent grid lists active agents (`GET /api/agents`) and lays the latest `agent.status` event over each card (status, active runs, pending inputs, current activity when the server sends it). "Running now" reads the runs of agents with active runs (`GET /api/agents/{id}/runs`) and refetches on `run.status`; each row links to its thread and can stop the run. A reconnect drops the live overlay and refetches. The two sections are separate components so spec 20 can turn them into the `agentGrid` and `runningNow` widgets.
- **Onboarding** (`routes/(app)/onboarding/+page.svelte`): setup now ends on `/onboarding` instead of `/`; Settings has a "Getting started" link to it. The wizard keeps no state on the server: it opens after setup, and from Settings on request. Step 1 lists the connections and opens the provider dialog (spec 04), whose "Test connection" is the test. Step 2 reads `features.sandbox` from `/api/meta` (`available`, `disabled` = configured off, `unavailable` = no engine) and explains what to do; "Check again" asks `GET /api/sandbox/engine` (which looks for the engine now) and reloads `/api/meta`. Since SB-13 the step is the same component as Settings → Sandbox engine (`components/sandbox/engine-status.svelte`). Step 3 creates an agent from a template and opens `/agents/[id]` (its chat). Steps are checked off only when their goal is met. The embedded desktop's "first launch" entry comes with spec 21. Playwright: `01-shell` checks that a fresh server opens the wizard after setup and that it can be skipped; `09-onboarding` walks the three steps.
- **Native server profiles (spec 21 NA-07, D41):**
  - `addProfileByPairing` takes a fourth argument `{ allowPrivateHttp }`. Without it, an `http://` URL to a private address rejects with `confirmation_required`; `/connect` then shows a warning and calls again with `allowPrivateHttp: true`. `https://` and loopback `http://` need no confirmation, and any other `http://` URL is `invalid_argument`. Two more `NativeBridgeError` codes come with it, `confirmation_required` and `pairing_failed`; the message of `pairing_failed` carries only the server's HTTP status and `errorCode`.
  - In a native app, a missing session means the server no longer accepts the device token: the device was revoked, or the server was reset. `guardRedirect` and the API client's 401 handler therefore go to `/connect?reason=unauthorized` instead of `/login`, and `/connect` stays put. The bridge has no event for it: the SPA notices it from the server's answer.
  - A reset remote server answers `needsSetup` (D58). In a native app whose active profile is remote (`isRemoteProfile(getConnection().profileId)`: set and not `local`), `guardRedirect` checks that together with the profile and goes to `/connect?reason=unauthorized` as well, instead of `/setup`; the root layout remembers the profile ID from `configure()` (the app reloads the page when the profile changes). The browser and the desktop app's own server still go to `/setup`. `localProfileId` and `isRemoteProfile` are in `lib/session-guard.ts`.
  - `/connect` in a native app (`lib/components/native/server-profiles.svelte`) lists the profiles: "This computer" first, the active one marked through `getConnection().profileId`. Each has Open (`switchProfile`) and, for remote profiles, Remove behind a confirmation. Below the list is the pairing form: a server address, or a pasted `otomo://pair` link that also fills the code (`lib/native/pairing.ts` parses it strictly); the code; and a name that defaults to the host name. "Scan QR code" appears on Android and iOS only. With `reason=unauthorized` the page names the server, fills the form with its URL and name to pair again, and offers Remove. In the browser the page keeps its message that connections belong to the apps.
- **Native integrations (spec 21 NA-08, D42):**
  - The bridge's methods do not change. `NativeBridgeErrorCode` gains `download_failed`: a `share` with a `fileId` downloads the file from the active server first, and that failed (status and `errorCode` only in the message). A file the server does not have answers `not_found`.
  - Local notifications (`lib/native/native-events.ts`): the app layout turns each `notification.created` event into `notify` only when `bridge.isNative` and `document.hasFocus()` is false. The title becomes one line of at most 200 characters (`otomo` when empty), the body at most 2,000 characters without control characters other than line breaks and tabs, and the route is passed only when it is an app route (the `SpaRoute` rule). A refused `notify` is ignored: the inbox has the notification. Leaving the app layout sets the badge to 0.
  - Deep links: the root layout subscribes to `onDeepLink` and navigates with `goto`, after checking the route again. While there is no connection (`getConnection().baseUrl` empty) it follows only `/connect` routes.
  - `/connect?pair=<otomo://pair link>` (the route a pairing link arrives as): the page passes the link to `server-profiles.svelte`, which parses it with `parsePairingLink`, fills in the address, code and a name, and pairs only when the user submits; a link that does not parse shows "This link is not an otomo pairing link." The page then removes `pair` from the address (`replaceState`). A filled-in link takes precedence over the `reason=unauthorized` prefill.
  - The contract page checks that a `fileId` share answers `not_found` for an unknown file with a connection and `not_connected` without one.
- **Resume and the app lock (spec 21 NA-09, D43, D44):**
  - `NativeBridge` gains `getAppLock`, `setAppLock` and `onResume`, and `NativeBridgeErrorCode` gains `locked`: while the app is locked the native side refuses the calls that act or reveal (D43). `web-bridge.ts` answers `{ available: false, enabled: false }`, rejects `setAppLock` with `unsupported` and never calls an `onResume` handler.
  - `lib/realtime/resume.ts` (`followResume`, started by the app layout in the browser and in the apps) feeds `RealtimeHub.resume(hiddenMs)` from `visibilitychange`, `online` and `onResume`. The hub starts a new connection at once when it is not connected, and after 30 s or more hidden checks a connected one with a `SetPresence` call of at most 5 s, replacing it when there is no answer; callbacks of a replaced connection are ignored. `RealtimeHub.setVisible(false)` sends presence `null` until the page is visible again.
  - The app layout invalidates every query (`queryClient.invalidateQueries()`) on `resynced`.
  - Settings has a native-only section "This device" (`/settings/device`, `components/settings/device-settings.svelte`) with the app lock's switch. Where the device cannot lock the app (desktops, Android before 10, no device credential) the switch is off and disabled with an explanation. A refused change keeps the switch as it was and says why (not confirmed, not available, failed).
  - The contract page checks `getAppLock`'s shape (never available on a desktop), `setAppLock`'s argument check, `unsupported` on a desktop and a no-prompt `setAppLock` to the current value on mobile, and `onResume`'s unsubscribe function.
- **Desktop settings and pairing a device (spec 21 NA-11, D48, D49):**
  - `NativeBridge` gains `getDesktopSettings` and `setDesktopSettings` (types `DesktopSettings`, `DesktopSettingsState`, `NetworkAddress`, `SharingState` in `lib/native/bridge.ts`), and `NativeBridgeErrorCode` gains `password_required`. `web-bridge.ts` answers `available: false` (sharing `stopped`, port 5280, no addresses) and rejects `setDesktopSettings` with `unsupported`.
  - Settings → This device shows "This computer's server" (`components/settings/desktop-server-settings.svelte`) only where `available` is true. It has:
    - keep running, allow other devices, the port and the address (radio buttons for the detected LAN and Tailscale addresses, or another `https://` address);
    - Save, which notes that it restarts the server, and the status line (on with the URL, the port in use, or not the active server);
    - an inline form for the owner's first password when sharing is turned on without one (`lib/api/devices.ts`: `GET /api/me`, `PUT /api/me/password`);
    - "Pair a device" while sharing is on.
  - The dialog (`pair-device-dialog.svelte`) asks the server for a code (`POST /api/devices/pairing`) each time it opens. It shows:
    - the code and the server address from the link;
    - a countdown, then "New code" once it has expired;
    - the `otomo://pair` link with a copy button;
    - an `http://` warning;
    - the QR code (`components/qr-code.svelte`, `uqr` 0.1.3, one SVG path, no `{@html}`).
  - Turning sharing on moves the server to its fixed port, and the app then loads the SPA again at `/`. Before the call, the form remembers its route (`lib/native/return-route.ts`, `sessionStorage`, 2 minutes, same-origin paths only). The root layout returns to that route once in the native apps. The form forgets the route when the answer shows the server's URL stays the same.
  - The contract page checks:
    - `getDesktopSettings`'s shape, and that it is available exactly on desktops;
    - `setDesktopSettings`'s argument checks;
    - `unsupported` on mobile;
    - on a desktop, that saving the current settings resolves with them.
- **PWA, i18n and accessibility (UI-14, D55):**
  - **Manifest and icons.** `static/manifest.webmanifest` and `static/icons/` (192, 512, maskable 512, `apple-touch-icon` 180), linked from `app.html` with two `theme-color` metas (light, dark). `scripts/gen-web-icons.sh` renders the PNGs with `rsvg-convert` from the website's favicon (`site/favicon.svg`, made by `scripts/site-favicon.mjs`; D86): the `any` icons as the rounded tile, the `apple-touch-icon` as the full square, the maskable icon as the full square with the face inside the safe zone. It copies `site/favicon.svg` and `site/favicon-32.png` to `lib/assets/favicon.svg` and `static/icons/favicon-32.png`, so the tab, the installed app and the home screen show the same face; run it after the site's favicon changes and commit the output. The server's static files serve `.webmanifest` as `application/manifest+json` (checked by `26-pwa.e2e.ts`); the native apps' bundled files already map it (D38).
  - **Service worker.** `static/sw.js` is unchanged: push only, registered by `subscribePush`. `lib/pwa.spec.ts` checks that it listens only to `push` and `notificationclick` and uses no `fetch`, Cache Storage or `importScripts`, and checks the manifest's fields and the icons' pixel sizes.
  - **Installability.** "Lighthouse PWA installable" is checked as Chromium's installability check (D55) in `26-pwa.e2e.ts`, on `/login` and on the overview, together with `Page.getAppManifest` reporting no manifest errors and no service worker registered after a page load.
  - **Languages** (`lib/i18n/locale.ts`): `locales` lists the catalogs (`en` only in v1) and `catalogs` maps each to its JSON file. `startLocale()` in the root layout picks the best match for `navigator.languages` (exact tag, then primary subtag, then English) and sets `<html lang>`. To add a language: add `lib/i18n/<tag>.json` with the same keys, add the tag to `locales` and the catalog to `catalogs`; missing keys fall back to English.
  - **Plurals.** A counted string is a group of keys `key#one`, `key#other` (plus `#zero`, `#two`, `#few`, `#many` where a language needs them). `t('key', { count })` picks the form with `Intl.PluralRules` for the current locale when `count` is a number, else `#other`. `MessageKey` accepts the group's base key. The 22 strings that said "(s)" are now plural groups, and their callers pass numbers.
  - **Catalog checks** (`lib/i18n/catalog.spec.ts`): placeholders are well formed (`{name}`; literal braces only as `{{…}}`), every plural group has `#other`, other catalogs have no keys English lacks, and no `.svelte` file outside `src/dev` has a literal `aria-label`, `aria-description`, `aria-placeholder`, `aria-roledescription`, `title` or `alt` (they go through `t()`).
  - **Formatting** (`lib/i18n/format.ts`, replacing `lib/time.ts`): dates, times, numbers and relative times (`ago`) use the browser's locale through one `formatLocale()`; no component calls `toLocaleString` or builds its own `Intl` formatter. Usage figures (`lib/api/usage.ts`) used `en-US` and now follow the browser. `formatDuration` moved here from `components/usage/format.ts` and `components/chat/chat-items.ts` (which had one each): durations use `Intl.NumberFormat`'s unit style with short names and `Intl.ListFormat` for two units, so in English "320 ms", "4.2 sec", "3 min 5 sec", "2 hr 4 min"; seconds are rounded before minutes are split off, so 119.6 s is "2 min 0 sec", not "1 min 60 sec".
  - **Live regions** (`chat-view.svelte`): the polite region announces sealed assistant messages; an assertive region announces a new approval ("… asks for your approval") or question once, when its input request appears.
  - **Skip link.** The shell's first Tab stop is "Skip to content", visible on focus; it focuses `<main id="main">`. `25-accessibility.e2e.ts` checks it and that the next stop is the sidebar with a visible focus ring.
  - **axe** (`tests/e2e/axe.ts`, `expectAccessible`): see D55 for the rules and pages; `/setup` is checked in `01-shell.e2e.ts`, the only run that shows it, and the rest in `25-accessibility.e2e.ts`.
  - **Fixes the pass made:**
    - theme tokens (`layout.css`): `--primary` L 0.55 → 0.49 (4.5:1 with white text for every accent; green and teal were below), light `--destructive` and the status colors darker, dark `--destructive` and status colors lighter, so text in them meets 4.5:1 on the background, `muted` and their own 15 % tints;
    - `ui/tab-strip.svelte`: closable strips (terminal sessions, browser tabs) are a labelled group of toggle buttons (`aria-pressed`) with 24 px close buttons, because a `tablist` may hold only tabs; the sandbox side panel's tablist gets a label and no longer contains its "open computer" link;
    - `ui/scrollable.ts`: an attachment that gives a scrolling region a Tab stop while its content overflows (axe `scrollable-region-focusable`), used on scrolling `<pre>` blocks and the command palette's list.

## 10. Tests

- Vitest + `@testing-library/svelte` for components and stores.
- Playwright e2e runs against a real `otomo-server` started with `Otomo:Testing:EnableFakeProvider=true`, which registers the test-only provider kind `Fake` (scripted responses defined in `tests/e2e/scripts/*.json`; never available in production builds).
- Visual smoke screenshots at three widths for the main pages (stored as CI artifacts, not compared pixel by pixel in v1).
- Accessibility: axe-core on the main pages in both themes, and Chromium's installability check (D55).

## 11. Open questions / later

- Translations beyond English.
- Multi-window/pop-out panels on desktop.
- Voice input.
