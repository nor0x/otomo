# otomo specs

Implementation specs for otomo, one per part of the app. Each spec is a self-contained work package for a coding agent: scope, dependencies, data model, contracts, behavior, UI, security, **ordered tasks with acceptance criteria**, and tests.

Read first, in this order:
1. [Glossary](../glossary.md) — the vocabulary all specs use.
2. [Decision log](../decisions.md) — binding architecture decisions (D1–D19).
3. [00 — Architecture overview](00-architecture.md) — components, layout, flows, conventions.
4. [`AGENTS.md`](../../AGENTS.md) — how to work on a spec.

## Spec index

| # | Spec | Milestone | Depends on | Task prefix | Status |
|---|---|---|---|---|---|
| 00 | [Architecture overview](00-architecture.md) | — | — | — | Reference |
| 01 | [Repository, solution & dev tooling](01-repo-and-dev.md) | M0 | — | `RD` | Done |
| 02 | [Domain model & persistence](02-domain-model.md) | M0 | 01 | `DM` | Done |
| 03 | [Server API, realtime & auth](03-api-realtime-auth.md) | M0 | 01, 02 | `API` | Done (`API-11` passkeys per D57; `API-13` Devices & pairing per D56) |
| 04 | [Model providers](04-model-providers.md) | M1 | 02, 03 | `MP` | Done |
| 05 | [Agent definition & configuration](05-agent-definition.md) | M1 | 02, 03, 04 | `AG` | Done |
| 06 | [Native agent runtime](06-agent-runtime.md) | M1 | 02–05, 07 | `RT` | Done |
| 07 | [Durable harness](07-durable-harness.md) | M1 | 01, 02 | `DH` | Done |
| 08 | [External CLI agents (subscriptions)](08-external-harness.md) | M8 | 05, 06, 07, 09, 13, 15 | `EH` | Done |
| 09 | [Sandboxes](09-sandboxes.md) | M2 | 02, 03, 05, 07 | `SB` | Done |
| 10 | [Browser](10-browser.md) | M6 | 06, 09, 15 | `BR` | Done |
| 11 | [Knowledge (RAG + GraphRAG)](11-knowledge.md) | M4 | 02, 04, 06, 07 | `KN` | Done |
| 12 | [Skills](12-skills.md) | M3 | 02, 05, 06, 09 | `SK` | Done |
| 13 | [MCP](13-mcp.md) | M3 | 02, 05, 06, 09, 15 | `MC` | Done |
| 14 | [Output types & artifacts](14-outputs-artifacts.md) | M5 | 02, 05, 06, 09, 12 | `OT` | Done |
| 15 | [Human in the loop](15-human-in-the-loop.md) | M3 | 02, 03, 05, 06, 07 | `HL` | Done |
| 16 | [Jobs & automations](16-jobs-automations.md) | M7 | 02, 05, 06, 07, 15 | `JB` | Done |
| 17 | [Orchestration & workspace status](17-orchestration.md) | M7 | 05, 06, 07, 09, 13, 15 | `OR` | Done |
| 18 | [Observability & logs](18-observability.md) | M1 (basic), M7 | 02, 03, 04, 06, 07 | `OB` | Done |
| 19 | [Web UI](19-web-ui.md) | M0 (shell), M1+ | 01, 03 | `UI` | Done (`UI-12` as a fixed layout, D18; `UI-14` per D55) |
| 20 | [Settings & customization](20-settings-customization.md) | M7 | 02, 03, 19 | `ST` | Done |
| 21 | [Native apps (.NET MAUI)](21-native-apps.md) | M9 | 03, 19 | `NA` | In progress (NA-01 spike: Linux and Android (emulator) recorded in D37; Windows, macOS, iOS not tested yet. NA-02: projects and `BuildSpa` built; on PR #5 every head built in CI (iOS and macOS on the `xcode-27` runner), the Windows head's new code (D62) after fixes that wait for their run (spec 21 §9.1). NA-03: web host, injection and bridge round trip built and checked on Linux (CSP per D38); `HybridWebViewHost` runs on the Android emulator (three faults found there and fixed); macOS host written (`WebViewBridgeHost` on `WKWebView`), compiled and started in CI, not yet seen by a person. NA-04: every bridge method with checks, platform interfaces and stand-ins, uploads, `maui-bridge.ts` and the debug-only contract page (D39); the page passes on Linux and on the Android emulator; Windows, macOS and iOS not tested yet. NA-05: embedded server manager, splash and error screen, Linux quit path and the automated Linux test `scripts/test-native-linux.sh`, which passes; Windows and macOS not tested yet; "Allow other devices to connect" split off as NA-11. NA-06: the self-contained single-file `otomo-server` (D40), `BundleOtomoServer` into `server/<rid>/`, the self-contained Linux head and `scripts/publish-desktop.sh`; the published linux-x64 app passes the headless test with .NET hidden (`--published`), also in an Ubuntu 24.04 container that never had .NET (2026-12-17); the macOS app (server in `Contents/MonoBundle/server/`, D61) built, packaged and started in CI (`/health/ready`, stopped by `SIGTERM`); the Windows zip and MSIX with the embedded server in `%LOCALAPPDATA%\otomo` (D62) written, checked in CI once the Windows row is green; neither on a machine without .NET yet. NA-07: server profiles, pairing by URL and code, switching, removing and the 401 path to `/connect` (D41), libsecret storage on Linux; checked headless on Linux against a second local server (debug and `--published`); a reset server goes to `/connect` like a refused token (D58), checked headless; the QR scanner with ZXing.Net.Maui (`ZxingQrCodeScanner`, Android and iOS), the Android head builds; Essentials storage and pairing checked on the Android emulator; open: a scan on a device, Essentials storage on iOS and the Android LAN acceptance run. NA-08: deep links as routes through `DeepLinkRouter`, pairing links filling in `/connect`, local notifications while unfocused, a `fileId` share sending the file (D42); Linux: `Gio.Notification`, the `otomo://` launcher and `.desktop` file, `Gtk.UriLauncher`/`FileLauncher`, Save dialog and clipboard for sharing, `Gtk.FileDialog`; Android: `NotificationCompat` with the notification permission gate, a `singleTask` intent filter and `NoAppBadge` (D59), checked on the emulator; Essentials defaults for the other platforms; server images as `blob:` URLs and downloads through `share` in the apps (D60); checked headless on Linux (debug and `--published`); open: the manual checklist on Windows, macOS, iOS and an Android phone, and notifications, badge and link registration on Windows, macOS and iOS. NA-09: the app lock (D43: `AppLock`, `AppLifecycle`, the native lock screen and cover, links and acting bridge calls held while locked, `getAppLock`/`setAppLock`, Settings → This device) and the SPA's resume path (D44: connection check on return, presence cleared while hidden, refetch of every query on resync); the Android authenticator ran on the emulator with a device PIN; checked in unit tests and headless on Linux, where the page is never reported hidden; open: the iOS authenticator, and the acceptance run on Android and iOS. NA-10: application ID `io.otomo.app` final, a placeholder icon, version codes from `Version` (D46), the Linux AppImage (`scripts/package-linux.sh`, pinned appimagetool, D45) and the Android APK/AAB with signing from CI secrets only (`scripts/package-android.sh`), `otomo://` URL types and `NSFaceIDUsageDescription` in the iOS and macOS plists and an MSIX manifest (not compiled yet), `docs/guides/installing-apps.md`; checked on Linux by `scripts/test-packaging.sh` and the headless test against the AppImage (`--appimage`), also on Ubuntu 24.04 (GTK 4.14) in a container, and without FUSE through `--appimage-extract-and-run`; the aarch64 AppImage built and checked statically, the debug APK run on the emulator; the macOS zip (`scripts/package-macos.sh`: ad-hoc signed, Developer ID and notarization only with the `APPLE_*` secrets, D61) built and checked in CI; the Windows zip (HKCU `otomo://` at every start, one instance) and MSIX (unsigned without `WINDOWS_CERT_*`, D62) in `scripts/package-windows.sh` and `scripts/test-windows-app.sh`; open: their first green Windows CI run, installs on real machines, iOS packaging, release jobs for them, and the tagged release run of DP-06, its criterion. NA-11: "Allow other devices to connect" (D48: a fixed port on every interface, port-in-use fallback, the owner's password first, LAN and Tailscale addresses, `--public-base-url`), the embedded token only from loopback clients with forwarded headers off in embedded mode (D47), `getDesktopSettings`/`setDesktopSettings` and the server settings, password form and pairing dialog with QR code in Settings → This device (D49), Android cleartext and mixed content (D50); checked in unit and integration tests and headless on Linux in a private network namespace (a client pairing over the LAN and Tailscale addresses); open: the acceptance run with an Android phone over a LAN, firewall prompts on Windows and macOS) |
| 22 | [Deployment, CI/CD & security](22-deployment-security.md) | M0 (CI), M9 | 01, 03, 09, 21 | `DP` | In progress (DP-01, DP-03, DP-08, DP-09, DP-10 done; DP-02, DP-04, DP-05, DP-06, DP-07 built; DP-02 and DP-07 rehearsed in local Debian 13 VMs on 2026-12-17 (compose checklist, bare metal with a sandbox, an existing PostgreSQL with a knowledge base, a restore on another VM), which found and fixed two server faults; `scripts/test-guides.sh` indexes and finds a knowledge document (Fake provider, test-only override) in its compose, backup, postgres and systemd phases; first run of every `ci.yml` job on PR #5 (spec 22 §9.1), which found and fixed the causes of the Windows, macOS and Linux test failures; awaiting the merge for "green on main", a real VPS, registry push, staging run, `v0.1.0` tag run and the remaining guides followed on clean machines) |
| 23 | [Agents first: living avatars, the room and mentions](23-agents-first.md) | M10 | 05, 06, 07, 14–17, 19, 20 | `AF` | Done |
| 24 | [Desktop app updates (Velopack)](24-app-updates.md) | M9 | 19, 21, 22 | `AU` | In progress (AU-01 to AU-03, AU-05 and AU-06 done: the updater, bridge, Updates card and banner, and the Linux AppImage with its feed, whose headless test updates A to B with one click; AU-04's Windows and macOS heads and AU-07's Windows and macOS packaging written but not built yet (CI); the release workflow uploads the Linux feed) |
| 25 | [Server updates and version compatibility](25-server-updates.md) | M9 | 03, 19, 20, 22, 24 | `SU` | Done |
| 26 | [Home designs: themes, templates, blocks and packs](26-home-designs.md) | M11 | 10–12, 14–17, 19, 20, 23 | `HD` | Done (HD-01 to HD-14: packs with versions, the validator, home data and the catalog, the home surface with grid and template designs, built-in and script blocks, the editors, sharing with URL, GitHub and gallery imports, agent tools with D71's draft exemption, app-wide themes, and the six built-in designs with the guide. Not verified yet: D73's frame route on macOS, Windows and Android, and the Android status bar color. Open from §7: the editor's axe check and the command palette entries, see §9.1) |
| 27 | [Generative UI with OpenUI](27-generative-ui.md) | M12 | 05, 06, 08, 14, 15, 19, 20, 26 | `OU` | Done |
| 28 | [CLI accounts, plan limits and costs](28-cli-accounts.md) | M13 | 02–05, 08, 09, 15, 18–20 | `CA` | Done |
| 29 | [Speech to text (voice input)](29-speech-to-text.md) | M14 | 02, 03, 04, 19, 20, 21, 22 | `SP` | In progress |
| 30 | [Session secrets](30-session-secrets.md) | M15 | 02, 06–09, 13, 15, 18, 19 | `SS` | Done |
| 31 | [Agent memory](31-memory.md) | M16 | 02, 04–08, 11, 13, 15, 18–20, 23 | `MM` | Not started |
| 32 | [Agent secret environment variables](32-agent-secret-env.md) | M17 | 05, 06, 08, 09, 15, 20, 30 | `AE` | Done |
| 33 | [Mistral models (API key provider and Vibe CLI)](33-mistral.md) | M18 | 04, 05, 06, 08, 09, 18, 19, 28 | `MI` | In progress |

Status values: `Not started` → `In progress` → `Done`. Update the row as work lands, and mark finished tasks in the spec's task table by prefixing their ID with ✅.

## Milestones

Each milestone ends with something usable.

| Milestone | Specs / tasks | Result |
|---|---|---|
| **M0 Foundation** ✅ | 01; 02; 03 (`API-01`–`API-10`, `API-12`); 19 (`UI-01`–`UI-06`); 22 (`DP-03` CI, `DP-10`) | `./scripts/dev.sh` runs server + SPA; setup, login, empty app shell, live connection indicator; CI green |
| **M1 First agent chat** ✅ | 04; 05; 07; 06 (`RT-01`–`RT-11`, `RT-13`, `RT-14`); 18 (`OB-01`–`OB-03`); 19 (`UI-07`–`UI-13`) | Create an agent from a template, chat with streaming answers, `web_fetch`, plan, cancel, crash-safe runs |
| **M2 Sandbox & terminal** ✅ | 09; 06 `RT-12` | Agents get a container: shell and file tools, terminal fallback, file browser, templates with setup scripts |
| **M3 Tooling** ✅ | 15; 12; 13 | Approvals and questions in chat and inbox, notifications, skills, MCP servers, otomo's own MCP endpoint |
| **M4 Knowledge** ✅ | 11 | Knowledge bases with GraphRAG, search tool, auto-retrieval, graph explorer |
| **M5 Outputs** ✅ | 14 | Output types incl. Word/Excel/PowerPoint/PDF/charts, artifact panel and gallery |
| **M6 Browser** ✅ | 10 | Headless/headful browser tools, live view with takeover |
| **M7 Automation & orchestration** ✅ | 16; 17; 20; 18 (rest) | Jobs, delegation, workspace control, dashboard customization, backups, usage and traces |
| **M8 Subscriptions** ✅ | 08 | Claude Code / Codex agents running in sandboxes |
| **M9 Native & release** | 21; 22 (`DP-01`, `DP-02`, `DP-04`–`DP-09`); 24; 25 | Desktop and mobile apps that update themselves, Docker deployment, staging and release pipelines |
| **M10 Agents first** ✅ | 23 (`AF-01`–`AF-11`, then `AF-12`–`AF-16`) | The rail and the room, living avatars, agent profiles, the Library; colleagues and @mentions that bring other agents into a conversation |
| **M11 Home designs** | 26 (`HD-01`–`HD-14`) | A home page shaped by the user and by agents: grid and template designs, themes, script blocks, live screens and delegations, packs to share from files, URLs and galleries |
| **M12 Generative UI** ✅ | 27 (`OU-01`–`OU-10`) | Agents answer with interactive UI written in OpenUI Lang: cards, tables, charts and forms in the chat, forms as questions, and live `openui` artifacts |
| **M13 CLI accounts** | 28 (`CA-01`–`CA-21`) | Claude Code and Codex signed in once in Settings and used by every external CLI agent; 5-hour and weekly plan limits, spend and value at API prices per provider and account; side-by-side CLI updates with a smoke test and rollback, automatic in a nightly window by policy; agent pins and a daily compatibility check |
| **M14 Voice input** | 29 (`SP-01`–`SP-10`) | Talk to an agent: a microphone button in the composer, transcribed on the otomo server with whisper.cpp or by a provider's transcription model |
| **M15 Session secrets** ✅ | 30 (`SS-01`–`SS-09`) | An agent asks for a token or password in the chat; the user types it into a password card; the agent uses it in its sandbox commands or `web_fetch` headers without ever seeing it |
| **M16 Agent memory** | 31 (`MM-01`–`MM-10`) | Agents remember what they learn: memory tools, capture after runs and a nightly reflection while idle, a memory block in every conversation, and a Memory tab to review, edit and forget |
| **M17 Agent secrets** ✅ | 32 (`AE-01`–`AE-07`) | Permanent secret variables in an agent's settings: references to workspace secrets, set only for the agent's commands and CLI runs, scrubbed from output; "Keep for this agent" on a session secret card |
| **M18 Mistral** | 33 (`MI-01`–`MI-08`) | Mistral models for native agents with an API key (regions, reasoning, capabilities, prices, budget errors), and Mistral's Vibe CLI as a third external CLI with a workspace account, side-by-side updates by uv and golden-tested output mapping |

Within a milestone, implement specs in the order listed, and tasks within a spec in ID order unless a task says otherwise.

## Dependency graph

```mermaid
flowchart LR
  S01[01 Repo] --> S02[02 Domain]
  S01 --> S07[07 Durable]
  S02 --> S07
  S02 --> S03[03 API]
  S01 --> S03
  S03 --> S04[04 Providers]
  S02 --> S04
  S04 --> S05[05 Agents]
  S03 --> S05
  S05 --> S06[06 Runtime]
  S07 --> S06
  S04 --> S06
  S05 --> S09[09 Sandboxes]
  S07 --> S09
  S06 --> S15[15 HITL]
  S07 --> S15
  S06 --> S12[12 Skills]
  S09 --> S12
  S06 --> S13[13 MCP]
  S09 --> S13
  S15 --> S13
  S06 --> S11[11 Knowledge]
  S04 --> S11
  S12 --> S14[14 Outputs]
  S09 --> S14
  S09 --> S10[10 Browser]
  S15 --> S10
  S15 --> S16[16 Jobs]
  S13 --> S17[17 Orchestration]
  S15 --> S17
  S09 --> S17
  S13 --> S08[08 External CLI]
  S15 --> S08
  S09 --> S08
  S06 --> S18[18 Observability]
  S03 --> S19[19 Web UI]
  S19 --> S20[20 Settings]
  S19 --> S21[21 Native]
  S21 --> S22[22 Deploy]
  S09 --> S22
  S17 --> S23[23 Agents first]
  S21 --> S24[24 App updates]
  S22 --> S24
  S24 --> S25[25 Server updates]
  S20 --> S25
  S20 --> S23
  S23 --> S26[26 Home designs]
  S14 --> S26
  S10 --> S26
  S14 --> S27[27 Generative UI]
  S15 --> S27
  S26 --> S27
  S08 --> S28[28 CLI accounts]
  S18 --> S28
  S20 --> S28
  S04 --> S29[29 Speech]
  S20 --> S29
  S21 --> S29
  S06 --> S31[31 Memory]
  S11 --> S31
  S23 --> S31
```

## Traceability: original ideas → specs

Every bullet of the original idea list ([`docs/notes/original-ideas.md`](../notes/original-ideas.md)) and where it is covered.

| Original idea | Covered in |
|---|---|
| Multi AI agent workspace (similar to Rakazo) | 00, 17, 19 |
| **Each agent has…** | |
| Sandbox (AgentsInTheCloud-style architecture) | 09, D5, D6, D10 |
| Sandboxes configurable with reusable scripts (pwsh preinstalled, env vars, …) | 09 (templates: Dockerfile fragment, setup/startup scripts, env vars, secrets, presets) |
| Own knowledge (RAG via LiteGraph, vector + GraphRAG, xberg extraction) | 11 |
| Skills | 12, D11 |
| MCPs | 13, D12 |
| Instructions | 05 §4, 06 §5.5 |
| Predefined output format/type (code artifact with template, markdown, chart, pdf, word/excel/powerpoint, user-defined) | 14, 12 (built-in office skills), D14 |
| Browser (headful / headless) | 10, D17 |
| Human-in-the-loop channel (request input, present options) | 15, 27 (questions as forms) |
| Jobs / automations | 16 |
| Conversation history (multiple threads) | 06, 02 |
| Durable harness for long-running tasks | 07, D3 |
| Logs | 18 |
| Model provider connection (OpenAI, Anthropic, OpenRouter, local) | 04, 28 (spend and balance per connection) |
| Use an existing subscription (e.g. Claude Pro) | 08, 28 (sign in once, plan limits), D4, D80, D81 |
| **Agent workspace…** | |
| Collects status about available / running agents | 17 §6.1 |
| Can request agent status for subagents / orchestration | 17 (`get_agent_status`, `delegate_to_agent`) |
| Agents know about each other; mention agents in chats to bring them in | 23 (colleagues section, mentions and guest turns) |
| Agents as the center of the UI, each with its own identity (avatomo avatars) | 23, D63–D65 |
| Can execute stuff in agents' sandboxes | 17 (`exec_in_agent_sandbox`), 09 (terminal, file browser) |
| Fully customizable to the user, also via agents | 20 (layout, widgets, slash commands, appearance), 17 (workspace-control tools), 26 (home designs, themes, packs, agent design tools) |
| Shows a list of agents and their status | 17 §7, 19, 23 (rail, room) |
| Chat interface with terminal fallback, markdown, attachments, slash commands | 19 §6.3, 09 §5.3, 08 §6.6 |
| Talk to agents (voice input, local or hosted speech-to-text) | 29, D83 |
| Shows artifacts created by agents | 14, 19, 27 (interactive `openui` artifacts) |
| Settings for configuration | 20 |
| **Architecture** | |
| Cloud / VPS / native app (MAUI + HybridWebView) | 00, 21, 22, D2 |
| Desktop and mobile; mobile connects to a running server (e.g. via Tailscale) | 21, 03 §5.6 (pairing), 22 §5.3 (Tailscale) |
| **Stack** | |
| Svelte (TypeScript + Vite) | 19, D9 |
| ASP.NET Core Web API, .NET | 03, D7 |
| .NET MAUI with maui-labs AppKit and Linux backends | 21 |
| Microsoft.Extensions.AI | 04, 06, D3 |
| LiteGraph | 11 |
| **Dev** | |
| One start script for local dev | 01 §5.5 |
| CI/CD via GitHub Actions for staging and release | 22 §5.5, D15 |

## Handing a spec to a coding agent

Use this prompt (replace the placeholders):

> You are implementing otomo. Read `AGENTS.md`, `docs/glossary.md`, `docs/decisions.md`, `docs/specs/00-architecture.md`, and then `docs/specs/<NN>-<name>.md`. Implement tasks `<FIRST-ID>` to `<LAST-ID>` in order. For each task: write the code and the tests named in its acceptance criteria, run the full test suite, and mark the task done in the spec's task table (prefix its ID with ✅). Do not change decisions in `docs/decisions.md`; if a spec is wrong or incomplete, stop and describe the problem and your proposed change instead of guessing. When done, update the spec's status in `docs/specs/README.md`.
