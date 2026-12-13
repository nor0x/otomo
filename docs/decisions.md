# Decision log

Architecture decisions for otomo. Each one is binding for all specs until a new entry supersedes it. To change a decision, add a new entry that names the one it replaces. Do not edit old entries.

Format: **Context** (why the question came up), **Decision**, **Consequences** (what it forces or rules out).

---

## D1 — One user, team-ready schema
*Status: accepted, 2026-12-10*

**Context.** otomo starts as a personal tool, but sharing agents with a team is a likely next step. Retrofitting tenancy into a schema is expensive.

**Decision.** v1 supports one user, the **Owner**, and one default **Workspace** per server. Every entity still carries `WorkspaceId`, and every user-created entity carries `CreatedByUserId`. All queries filter by workspace through an EF Core global query filter.

**Consequences.** No roles, invitations or sharing UI in v1. Authorization in v1 is "signed in as the owner, or holding a valid device token". A `WorkspaceMember` table already exists with the single role `Owner`, so adding users later means new roles and checks, not changing existing tables.

---

## D2 — Desktop embeds the server, mobile is a client

**Context.** otomo must run in the cloud, on a VPS, or as a native app, and mobile must reach a running server.

**Decision.** `Otomo.Server` is built as a library plus a thin host executable (`otomo-server`). The desktop MAUI app (Windows, macOS, Linux) bundles a self-contained `otomo-server` binary and runs it as a **managed sidecar process** bound to `127.0.0.1` on a random free port, with a per-launch token. The app starts it on launch and stops it on quit (or keeps it running in the background if the user enables that). Desktop apps can also connect to remote servers. iOS and Android apps never host a server. They connect to a remote server URL (for example over Tailscale) and pair with a QR code.

Why a sidecar and not in-process: referencing the ASP.NET Core shared framework from `net11.0-macos` (AppKit) is not a supported configuration, and a crash in an agent must not take down the UI. Spec 21's spike may evaluate in-process hosting for Windows and Linux, but the sidecar is the default on every desktop platform.

**Consequences.** The server reads all paths, ports and tokens from config, never assumes a fixed location, and shuts down gracefully on `SIGTERM` / a stop request. The SPA must work against a configurable base URL with bearer tokens (not only cookies). Sandboxes on desktop need a local Docker-compatible engine; without one, agents run without a sandbox (D10).

---

## D3 — Own agent loop and own durable harness

**Context.** Agents run long tasks, call tools with side effects, and wait for humans. A crash or restart must not lose work or repeat side effects. Microsoft Agent Framework (1.0, April 2026) checkpoints at the workflow level, not per tool call inside an agent turn. pi's durable package shows a finer-grained model.

**Decision.** The agent loop is otomo's own code on `Microsoft.Extensions.AI.IChatClient`. It does **not** use `FunctionInvokingChatClient`: the loop executes tool calls itself, so it can commit each call's intent before running it. Durability comes from `Otomo.Durable`, a .NET port of pi-durable's concepts (tasks with phases and checkpoints, atomic commits, signals, sleep, idempotent submissions). Microsoft Agent Framework is not a core dependency. It may be used later for orchestration patterns if it fits behind our abstractions.

**Consequences.** We own the tool loop, retries, streaming and compaction. Everything an agent does is a durable task, which makes crash-resume, human-in-the-loop waits and jobs the same mechanism. Spec 07 must ship with a storage conformance suite and crash tests.

---

## D4 — Subscriptions only through official CLIs in the sandbox

**Context.** Users want to use existing subscriptions such as Claude Pro/Max or ChatGPT plans. Since February 2026, Anthropic's terms say subscription OAuth may only be used in Claude Code and claude.ai, not in third-party products or the Agent SDK. Other vendors have their own terms.

**Decision.** otomo never handles subscription credentials. A subscription is used only by an agent with `HarnessKind = ExternalCli`, which runs the vendor's **official** CLI (Claude Code, Codex CLI) inside the agent's sandbox. The user signs in there through the terminal. The credential stays on the sandbox volume. otomo drives the CLI through its documented headless or JSON interface and reads its output.

**Consequences.** The UI shows a terms-of-service notice when creating an `ExternalCli` agent: the user is responsible for complying with the vendor's terms. External-CLI agents need a sandbox. Their tool calls run inside the CLI, so otomo's approval policy cannot gate them; the CLI's own permission settings apply. otomo still records their transcript, usage and artifacts.

---

## D5 — Agent runtime in the server, sandbox as a backend

**Context.** Rakazo and AgentsInTheCloud both separate "the agent thinking" from "the computer it acts on".

**Decision.** The native agent loop runs in the server process. Tools that touch a computer (shell, files, browser, stdio MCP servers) call the agent's sandbox through `ISandboxProvider` and sandboxd. The model never runs inside the sandbox, except for external CLIs (D4).

**Consequences.** Model API keys never enter sandboxes, with one explicit exception: an external-CLI agent configured with API-key auth gets that key as an environment variable of the CLI process only (spec 08 §6.1), with a warning in the editor. A sandbox can be suspended while its agent waits. Swapping the sandbox provider (Docker today, remote providers later) does not touch the runtime.

---

## D6 — Persist volumes and templates, not snapshots

**Decision.** A sandbox's durable state is its persistent volume (`/home/agent`, which contains the agent's workspace folder) plus the reproducible template it was built from. No container commits or VM snapshots.

**Consequences.** Rebuilding a sandbox (new image, template change) keeps the volume. Software installed outside the volume at runtime is lost on rebuild, so templates are the way to make installs permanent. Backups are volume archives.

---

## D7 — .NET 11, EF Core, SQLite by default

**Context.** The desktop app and small VPS installs need zero-setup storage. Larger installs want PostgreSQL. xberg's .NET binding requires .NET 10 or newer. LiteGraph supports SQLite and PostgreSQL.

**Decision.** Target `net11.0` (revised 2026-12-10 from `net10.0`: .NET 11 is the current release and the toolchain in use; move to .NET 12 LTS when it ships in November 2027). Use EF Core with two providers: SQLite (default) and PostgreSQL (opt-in through config). Migrations are kept per provider. LiteGraph runs embedded and uses the same backend kind: a SQLite file next to the main database, or the same PostgreSQL server (separate database) with pgvector.

**Consequences.** No provider-specific SQL in domain code. Features that need PostgreSQL-only functions are not allowed in v1. SQLite means one server process per data directory (no horizontal scaling) — accepted for v1.

---

## D8 — REST + OpenAPI for resources, SignalR for realtime

**Decision.** CRUD and commands are REST endpoints (ASP.NET Core minimal APIs) described by an OpenAPI document. The TypeScript client is generated from it (`openapi-typescript` + `openapi-fetch`). Streams and live updates go over one SignalR hub (`/hubs/events`) using WebSockets, with typed events. Terminal and live-view byte streams use dedicated WebSocket endpoints.

**Consequences.** The OpenAPI document is a build artifact checked in CI: the web build fails if the generated client is stale.

---

## D9 — SvelteKit SPA

**Decision.** The UI is SvelteKit in SPA mode (`@sveltejs/adapter-static`, `ssr = false`, fallback `index.html`), Svelte 5 runes, TypeScript (strict), Vite, Tailwind CSS v4, and bits-ui / shadcn-svelte components. The same static bundle is served by ASP.NET Core in server mode and bundled into the MAUI apps.

**Consequences.** No server-side rendering or SvelteKit server routes; the ASP.NET server is the only backend. All platform access in the UI goes through a `NativeBridge` interface with a browser implementation and a MAUI implementation.

---

## D10 — Docker-compatible sandboxes with an in-container daemon

**Context.** AgentsInTheCloud's design — one container per workspace, a daemon on a fixed port, published only to loopback, token auth — is proven and simple.

**Decision.** v1 has one sandbox provider, `Docker`, talking to the Docker Engine API (Docker Engine, Docker Desktop, OrbStack, Podman's compatible socket). Each sandbox runs `otomo-sandboxd`, a .NET Native AOT binary, as its main process on port `7000` in the container, published to `127.0.0.1:<random>` on the host. Every request carries a per-sandbox token that the server generates and writes into the container at provisioning.

**Consequences.** Hosts without a container engine run agents without sandboxes; sandbox-dependent tools are hidden and the UI explains why. Remote providers (E2B, Daytona, ...) can be added later behind `ISandboxProvider`.

---

## D11 — Agent Skills format

**Decision.** Skills follow the open Agent Skills format: a folder with `SKILL.md` (YAML frontmatter with at least `name` and `description`) plus optional `scripts/`, `references/` and `assets/`. The agent sees an index of skill names and descriptions and loads the full skill on demand.

**Consequences.** Skills written for other agent tools can be imported unchanged. Skills that ship scripts need a sandbox to run them.

---

## D12 — Official MCP C# SDK

**Decision.** MCP client and server use the official `ModelContextProtocol` NuGet packages. Stdio MCP servers run inside the agent's sandbox (started through sandboxd). HTTP (streamable HTTP) servers are called from the server process.

**Consequences.** No stdio MCP servers run on the host, so a malicious MCP server cannot touch the host filesystem. Agents without a sandbox can only use HTTP MCP servers.

---

## D13 — UUIDv7 IDs, UTC timestamps

**Decision.** All primary keys are `Guid` generated with `Guid.CreateVersion7()` in application code. All timestamps are `DateTimeOffset` in UTC. API JSON uses lowercase hyphenated GUID strings and ISO 8601 timestamps.

---

## D14 — Vega-Lite charts, office files made in the sandbox

**Decision.** The `Chart` output kind is a Vega-Lite JSON spec rendered in the UI with `vega-embed`. PDF, DOCX, XLSX and PPTX outputs are produced inside the sandbox by built-in skills (Python libraries in the base image) and published as artifact files. Previews of office files are PDFs converted in the sandbox with LibreOffice.

**Consequences.** Office and PDF output types require a sandbox. The base sandbox image includes Python 3, `python-docx`, `openpyxl`, `python-pptx`, `reportlab`/`weasyprint` and LibreOffice (headless).

---

## D15 — One dev script, GitHub Actions

**Decision.** `scripts/dev.sh` (and `scripts/dev.ps1` for Windows) starts everything for local development. CI/CD runs on GitHub Actions: CI on every pull request, deploy to staging on push to `main`, release on a `v*` tag.

---

## D16 — Memory is context, not permission

**Context.** Knowledge, thread history, tool results and web pages can contain text that looks like instructions.

**Decision.** Nothing an agent reads (knowledge, memory, tool output, web pages, files, MCP results) can grant permissions, change approval policy, or answer an input request. Only the user, through the UI or API, can do that. Approval policies and block lists apply in every mode.

**Consequences.** Input requests are answered only through authenticated API calls. Workspace-control tools always require approval, regardless of the agent's approval mode.

---

## D17 — One driver per browser

**Decision.** A sandbox browser is controlled by exactly one actor at a time. When the user takes over through the live view, agent browser actions fail fast with `browser_taken_over` instead of queuing. The agent can call `ask_user` to wait for the user to hand control back.

---

## D18 — A fixed workspace overview until dashboard widgets exist
*Status: accepted, 2026-12-13*

**Context.** Spec 19 `UI-12` (M1) asks for the workspace overview "using layout widgets (spec 20)". The widgets and the `layout` preference (spec 20 `ST-02`, `ST-04`) and the workspace status API and overview cards (spec 17 `OR-01`, `OR-07`) belong to M7.

**Decision.** In M1 the overview is a fixed layout built from endpoints that exist: an agent grid with live status (`GET /api/agents` and `agent.status` events) and a "Running now" list (the active runs of running agents, refreshed by `run.status`). No widget framework or preference is built for it. Spec 20 `ST-04` turns these two sections into the `agentGrid` and `runningNow` widgets and makes the layout configurable; spec 17 `OR-07` adds the remaining card details (sandbox state, quick actions) and the other sections.

**Consequences.** The M1 overview cannot be customized. Its two sections are written as separate components so they can become widgets without a rewrite.

---

## D19 — otomo's MCP server is stateless
*Status: accepted, 2026-12-13*

**Context.** Spec 13 §6.5 says `/mcp` uses stateful sessions. The MCP protocol revision 2026-07-28 removed Streamable HTTP sessions, and the C# SDK now defaults to stateless servers. Agents reach `/mcp` through the host bridge, which forwards single request/response pairs.

**Decision.** Both entry points of otomo's MCP server (users at `/mcp`, agents through the bridge) run stateless Streamable HTTP: each POST is handled on its own, with the caller's identity picking the tool set. otomo's tools never send requests to the client; approvals and questions block inside the tool call and are answered in otomo's UI.

**Consequences.** No session affinity or session store is needed, and the bridge needs no long-lived streams (`GET` and `DELETE /mcp` return `405`). Tools that would need server-to-client requests (sampling, elicitation from otomo to the client) cannot be added without revisiting this. otomo as an MCP *client* still supports stateful servers, which elicitation needs.
