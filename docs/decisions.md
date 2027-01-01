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

---

## D20 — Knowledge graph writes within LiteGraph's limits
*Status: proposed, 2026-12-13 (needs the owner's review; implemented this way in M4)*

**Context.** Spec 11 §5 asks `IKnowledgeGraphStore.ReplaceDocumentAsync` to "delete by tag + insert, one transaction". Checking LiteGraph 10.3.3 at implementation time (spec 11 §4.1) found:
- Graph transactions support create, update, upsert and delete of nodes, edges, tags and vectors, but there is no delete-by-tag operation. Deleting a node in a transaction removes its edges, tags and vectors.
- A transaction takes at most 10,000 operations (`TransactionRequestBuilder.WithMaxOperations`). A document writes about three operations per chunk (node, `HAS_CHUNK`, `NEXT`), so documents with more than about 3,300 chunks (about 2.5 million tokens) do not fit in one transaction.
- Vectors written inside a transaction update the SQLite HNSW index (HnswLite) about ten times slower than a bulk insert (`Vector.CreateMany`): about 24 ms against 2–7 ms per vector for 384–1,536 dimensions on a laptop.
- Node GUIDs are unique across graphs.

**Decision.**
1. Delete by tag reads the document's tagged nodes and relation edges right before the transaction, and deletes them in it, together with the inserts. Only the document's own ingestion task writes a document's nodes (reingest cancels the running task first), so nothing can add a tagged node in between.
2. Nodes and edges are written in one transaction when they fit in 10,000 operations. Bigger changes run as consecutive transactions in order (deletes first, nodes before their edges). The document is not `Ready` until `finalize`, and a rerun of the `write` phase starts again by deleting everything tagged with the document.
3. Vectors are bulk-inserted right after the transaction that created their nodes. Until then the new chunks are found by keyword search only. A crash in between reruns the `write` phase, which deletes the nodes (and any vectors) and writes them again.
4. The SQLite HNSW index uses `M = 12`, `EfConstruction = 96`, `Ef = 64` instead of LiteGraph's defaults (16/200/50) to keep ingestion fast. On PostgreSQL, pgvector searches in the database and LiteGraph's index setting is not used.
5. Reindexing writes new node IDs into the new graph (node GUIDs cannot repeat across graphs). Entity nodes get an ID derived from the graph, the entity type and the normalized name, so the same entity resolves to the same node on every rerun.

**Consequences.** A reingested document is briefly missing from vector search while its new vectors are written, and a very large document is replaced in several steps. If LiteGraph adds delete-by-tag or larger transactions, the store can use them without changing its contract. If the owner rejects this, the alternative is to refuse documents over the transaction limit (`document_too_large`) and accept the slower vector writes inside the transaction.

## D21 — Vega-Lite v6 for charts
*Status: proposed, 2026-12-14 (needs the owner's review; implemented this way in M5)*

**Context.** D14 picks Vega-Lite for the `Chart` output kind, and spec 14 names "Vega-Lite v5" in the built-in Chart contract and for the bundled validation schema. At implementation time the current releases are Vega-Lite 6.5.0, Vega 6.4.2 and vega-embed 7.5.0; v5 receives no new releases. Vega-Lite v6 specs differ from v5 mainly in removed deprecated properties, and the v6 schema is the one models are pointed to by `$schema` in current documentation.

**Decision.** Charts use Vega-Lite v6: the built-in Chart contract asks for a v6 spec (`"$schema": "https://vega.github.io/schema/vega-lite/v6.json"`), the server validates against the bundled v6 schema, and the web renders with vega-embed 7 (lazily loaded, expression interpreter instead of `eval`). Spec 14 §9.1 records this.

**Consequences.** Most v5 specs are also valid v6 specs; a spec that uses a property v6 removed fails schema validation, and the agent gets feedback and retries. If the owner prefers v5, the schema file and the contract text are the only server changes, and the web pins vega-lite 5 with vega-embed 6.

---

## D22 — `browser_upload` for file inputs
*Status: accepted, 2026-12-14 (the owner's choice during M6)*

**Context.** Spec 10 §6.3 said uploads go through `browser_act` with `action = upload` (`setInputFiles`), but the tool table has no `browser_act` tool and `/v1/browser/act` did not list `upload`.

**Decision.** A separate tool `browser_upload { ref, paths[] }` (risk External, replay Interrupted, approval key = the first path). `/v1/browser/act` gains `action = upload` with `paths`; every path must be inside `/home/agent`. Spec 10 §5.1, §5.2 and §6.3 say so.

**Consequences.** Approval rules can name upload paths, for example `browser_upload(/home/agent/workspace/public/*)`. An upload is never replayed silently after a crash.

---

## D23 — Browser approval keys are URL hosts
*Status: accepted, 2026-12-14 (the owner's choice during M6)*

**Context.** Spec 10 makes the host of the URL the approval key of `browser_navigate`, so rules like `browser_navigate(*.github.com)` work. `browser_tabs` and `browser_download` can also open URLs.

**Decision.** `browser_navigate`, `browser_tabs` and `browser_download` all use the lowercase host of their URL (`IdnHost`) as the approval key, so `browser_*(*.evil.com)` blocks all three. Calls without a URL (a tab list, a download by element ref) have no key, so only rules on the tool itself apply to them.

**Consequences.** Host rules cover the addresses the agent asks for, not where a page sends the browser by itself (redirects, followed links, scripts); the user guide says so. Navigation by the driving user from the live view's URL bar is the user's own action and does not go through the agent's approval rules.

---

## D24 — "Show last screenshot" takes a fresh screenshot
*Status: accepted, 2026-12-14 (the owner's choice during M6)*

**Context.** Spec 10 §7 gives headless agents a "Show last screenshot" action but does not say where the screenshot comes from.

**Decision.** `GET /api/sandboxes/{id}/browser/screenshot` takes a fresh screenshot of the active tab (PNG, `no-store`). It needs no lease, never starts the sandbox or the browser, and answers `409 browser_not_running` when the browser does not run. Nothing is stored.

**Consequences.** The picture is always current; there is no screenshot history beyond the agent's own `browser_screenshot` results in the chat.

---

## D25 — Warn about the browser together with workspace control or delegation now
*Status: accepted, 2026-12-14 (the owner's choice during M6)*

**Context.** Spec 10 §8 asks the UI to warn when the browser is turned on for an agent with `WorkspaceControl` or delegation. Those features come with M7 (spec 17), but their config fields (`workspaceControl.enabled`, `delegation.enabled`) already exist.

**Decision.** The agent config validator adds the warning `browser_with_powerful_tools` on `browser.mode` when the mode is not `Off` and either field is on. The agent editor shows it under the browser mode.

**Consequences.** The warning works as soon as M7 makes those fields do something; nothing else in M6 depends on M7.

---

## D26 — Job runs start their runs as child tasks through the router
*Status: accepted, 2026-12-14 (the owner's choice during M7)*

**Context.** Spec 16 §6.4 has the `otomo.job.run` task wait for its run as a child task started "via the router", with the job's output type override passed in the submission. The thread router started runs only as top-level tasks, a run queued behind an active run is started later by that run's `finish`, and the runtime read the output type only from `AgentConfig.OutputTypeId`.

**Decision.** `Otomo.Durable`'s `StartTaskOptions` gains `ParentTaskId`, so a commit outside a task can start a child task. The thread submission payload gains `parentTaskId`, `jobRunId` and `outputTypeId`. The router starts the run with that parent (or keeps the three fields in `thread.queue`, and `finish` starts the queued run with them). The run state and the tool task state carry the output type override, and every place that reads the run's config uses `config with { OutputTypeId = override }`. `Run.JobRunId` is projected. A queued run that is cancelled before it starts never gets a task, so cancelling it sends the signal `otomo.run.ended` (key = run ID) to its parent task; a job run waits for its child or for that signal.

**Consequences.** Cancelling a job run cancels its run (children are cancelled recursively). Delegation (spec 17) can use the same fields. An external CLI agent's run (spec 08) must read the same override.

---

## D27 — Request IDs of job submissions use the job run ID
*Status: accepted, 2026-12-14 (the owner's choice during M7)*

**Context.** Spec 16 asks for `requestId = job:<jobId>:<occurrenceKey>:<attempt>`. `durable_submissions.request_id` is at most 64 characters, and that ID takes 70 to 270.

**Decision.** Job submissions use `job:<jobRunId as 32 hex digits>:<attempt>` (about 40 characters). The unique index `(JobId, OccurrenceKey)` on `job_runs` makes one job run per occurrence, so one occurrence still never starts twice, and the attempt number keeps retries apart.

**Consequences.** The request ID names the job run, not the occurrence; the job run row names the occurrence.

---

## D28 — The ending job run starts the next queued one
*Status: accepted, 2026-12-14 (the owner's choice during M7)*

**Context.** Spec 16 §6.3 says a run with the concurrency policy `Queue` "stays `Queued` and starts when the active one ends", without saying which code starts it so that it survives a crash.

**Decision.** Each job has a durable state doc `job.slots` (scope = job ID) with its active and waiting job runs. `TriggerAsync` decides `Skip`, `Queue` or `Allow` against it and writes it with a version check in the same commit that records the job run (and starts its task). A job run's final commit removes it from the doc, moves the oldest waiting job run into it and starts that run's `otomo.job.run` task, all in one atomic commit. Entries whose task has already ended are dropped whenever the doc is written, so a stale entry never blocks the queue.

**Consequences.** A queued job run has no durable task until it starts. Cancelling it removes it from the doc.

---

## D29 — Webhooks find the job through the request's workspace
*Status: accepted, 2026-12-14 (the owner's choice during M7)*

**Context.** `POST /api/hooks/{jobId}/{token}` has no signed-in user, and `JobTrigger` and `JobRun` are not `WorkspaceEntity` types, so they have no workspace filter of their own.

**Decision.** The webhook request uses the same workspace context as every request (the default workspace in v1, D1), which does not need a user. It loads the job through the filtered `Jobs` set and reaches triggers and runs only through that job. No `IgnoreQueryFilters()`. Every job endpoint does the same, so a job of another workspace answers `404`.

**Consequences.** When otomo gets more than one workspace, webhook URLs need a workspace part (or a resolver counted as scheduler code); until then nothing else is needed.

---

## D30 — Delegation limits walk the run chain
*Status: accepted, 2026-12-14 (made while implementing spec 17)*

**Context.** Spec 17 §6.2 asks for "depth < `MaxDepth`" and "no cycle", with a hard cap of depth 5 and at most 10 concurrent children per parent run, without saying whose `MaxDepth` counts when the agents of a chain have different settings.

**Decision.** The chain is the delegating run and its ancestors over `Run.ParentRunId`. The root run has depth 0 and a child run gets its parent's depth + 1, which must not exceed the smallest `Delegation.MaxDepth` among the agent versions of the runs in the chain, nor 5. A delegation is a cycle when the target agent already ran a run of the chain (the caller included). A run may have at most 10 child runs that are `Queued`, `Running` or `WaitingForInput`. The checks run once per tool call and are memoized with the child's IDs.

**Consequences.** An agent deeper in a chain cannot go deeper than the agent that started it allowed. `send_message` runs also carry `ParentRunId`, so delegations they start are counted in the same chain.

---

## D31 — An agent cannot change its own permission settings
*Status: accepted, 2026-12-14 (made while implementing spec 17)*

**Context.** Spec 17 §5.3 has `update_agent_config` reject patches to the caller's own `Approval` and `WorkspaceControl` sections, and §8 says an agent can never raise its own permissions. Per-tool approval overrides (`Tools.Overrides`, spec 15 §6.1 rule 3) and `Delegation` (which decides `exec_in_agent_sandbox` targets) also raise permissions, but are other sections.

**Decision.** When an agent patches its own config, the patched config must keep `Approval`, `Tools.Overrides`, `WorkspaceControl` and `Delegation` exactly as they are (compared after the merge, so every spelling of a patch counts); otherwise the call fails with `403 self_escalation` and nothing is saved. Other agents' configs can be changed after the user's approval, like any workspace-control call.

**Consequences.** An agent can still edit its own instructions, model, tools list and the other sections, always with approval. Users change these settings in the agent editor or over `/mcp` as a user.

---

## D32 — Tools that always ask
*Status: accepted, 2026-12-14 (made while implementing spec 17)*

**Context.** `exec_in_agent_sandbox` must ask on every call, in every mode, and its approval card must name both agents (spec 17 §5.2, §6.3). Spec 15's rule 2 forces a question only for tools of source `Workspace`, and the approval card showed only the tool name and arguments.

**Decision.** `ToolDescriptor.AlwaysAsk` makes rule 2 apply to a tool of any source: agents' calls ask in every mode, over allow lists, overrides and the auto-approver; the block list still denies first; users' own calls are not forced to ask. Tools may implement `IApprovalSummary`; its sentence is stored as `ApprovalPayload.Summary` and shown on the card. Approvals of always-ask and workspace-control tools offer no "remember" patterns.

**Consequences.** "Approve for this thread" and "Always allow" do not appear on those cards. Other tools can use the flag later.

---

## D33 — Which MCP identities get the spec 17 tools
*Status: accepted, 2026-12-14 (made while implementing spec 17)*

**Context.** Spec 13 §6.5 lists `get_agent_status`, `delegate_to_agent` and workspace-control tools for agent identities on the sandbox bridge, and workspace-control tools for users. Spec 13 already has user tools named `list_agents` and `send_message` with other arguments, and its bridge `get_agent_status` returns the caller's own status. Native agents get the spec 17 tools as runtime tools, and only external-CLI agents (spec 08) need them over the bridge; `wait` delegation needs a run-bound wait that the bridge does not have yet.

**Decision.** Users on `/mcp` get the workspace-control tools of spec 17, except `list_agents` and `send_message`, which stay spec 13's tools; user calls are trusted (no approval). Agent identities on the bridge keep spec 13's tools; delegation and workspace-control tools for them come with external-CLI agents in spec 08, through the same approval gate.

**Consequences.** Spec 08 adds the bridge versions (and decides how `wait` delegation blocks there). The bridge's `get_agent_status` keeps its spec 13 meaning until then.

---

## D34 — Approvals can show a document before and after
*Status: accepted, 2026-12-14 (made while implementing spec 20)*

**Context.** Spec 20 §6.2 has the approval card of `update_layout` show a before/after preview. `ApprovalPayload` (spec 15 §4) carried only the tool name, the exact arguments, a reason and the tool's summary sentence (D32), so a merge patch on the layout could only be shown as raw JSON.

**Decision.** `ApprovalPayload.Preview` is an optional `{ kind, before, after }`: the whole document the call changes, before and after applying its arguments, under a kind that names the document (`layout`). Tools provide it through `IApprovalPreview` (next to `IApprovalSummary`); the runtime computes it once, when it asks for the approval, and stores it with the request. The call still runs its exact arguments on the document as it is when approved, so the preview can be out of date if the document changed in between; `update_layout` saves with the stamp it read, so a change in between surfaces as a conflict instead of being overwritten. When the arguments do not apply (e.g. an invalid patch), the preview is left out and the summary says the call will fail.

**Consequences.** The web card shows the layout as two columns with the changes marked and the patch behind a disclosure; other kinds fall back to two JSON blocks. Other document-changing tools can add previews without changing the payload again.

---

## D35 — Fresh authentication for sensitive actions
*Status: accepted, 2026-12-14 (made while implementing spec 20)*

**Context.** Spec 20 §7 says a backup download needs "a fresh authentication within 10 minutes (re-enter password, or embedded mode)". otomo signs users in with a cookie (browser), a device token (native apps, spec 03 §5.5) or the embedded token (the desktop app's own server); none of them recorded when the password was last entered, and there was no endpoint to enter it again.

**Decision.** `POST /api/auth/confirm { password }` checks the signed-in user's password with the auth rate limit and Identity lockout (wrong: `401 invalid_credentials`; locked: `429 locked_out`) and marks the session fresh for 10 minutes: a cookie session gets its cookie re-issued with the claim `otomo:auth_confirmed_at` (kept when the security stamp check refreshes the principal); a device token gets an in-memory stamp by device ID (a restart only means asking again). The embedded owner is always fresh. Endpoints that need it answer `403 reauthentication_required` without it; the UI then asks for the password and retries.

**Consequences.** Other sensitive actions can require the same check. Passwordless owners (embedded mode) never see the prompt.

---

## D36 — The server build names its default sandbox image
*Status: accepted, 2026-12-15 (the owner's choice while implementing spec 22)*

**Context.** Spec 22 §5.4 says the default of `Otomo:Sandbox:BaseImage` uses the server's own version, so server and sandboxd match. Spec 09 §9.1 left the default at the locally built `otomo-sandbox-full:dev` until spec 22 named the registry. A server binary does not know which registry it was published to, and builds from `main` (staging, `edge`) keep the version of `Directory.Build.props`, so no sandbox image with that version exists until a release.

**Decision.** The build names the image. MSBuild properties `OtomoSandboxImageRepository` (e.g. `ghcr.io/nor0x`) and `OtomoSandboxImageTag` are stored as assembly metadata of `Otomo.Sandbox`; the server image passes them as the build args `OTOMO_SANDBOX_IMAGE_REPOSITORY` and `OTOMO_SANDBOX_IMAGE_TAG`. With a repository the default is `<repository>/otomo-sandbox-full:<tag>`: `edge` for builds from `main`, and for releases (tag empty) the server's version without build metadata. Without a repository (`dotnet run`, tests, `dev.sh`) it stays `otomo-sandbox-full:dev`. An empty `Otomo:Sandbox:BaseImage` setting means the default. `images.yml` publishes the sandbox images with the same tags (`edge` from `main`, `<version>` from `v*` tags), and sandboxd reports the release version in `/v1/health`.

**Consequences.** A released server and its sandboxes run the same version without configuration; staging follows the newest `edge` sandbox image, which can be one push ahead or behind the server. `release.yml` (DP-06) must pass the repository without a tag for server images and self-contained binaries. Installs that mirror images set `Otomo:Sandbox:BaseImage`.

---

## D37 — Native web hosts per platform (spec 21 spike)
*Status: accepted for Linux, 2026-12-15 (NA-01 spike), and for Android, 2026-12-17 (on the emulator, spec 21 NA-08); Windows, macOS and iOS not tested yet*

**Context.** Spec 21 §6.1 requires a spike before the native apps are built: on each head, load the bundled SPA, call .NET from JS and back, reach the embedded server on `http://127.0.0.1:<port>` and an `https://` remote server from the SPA's origin (fetch, WebSocket, SignalR), open a file picker, show a notification and handle a deep link, then record which web host works. The maui-labs backends (GTK4, AppKit) document `BlazorWebView` but not `HybridWebView`. Spec 21 named this entry D18, which was already taken; it is D37.

**Decision.** Each platform uses the host in the table. Where `HybridWebView` is missing, the app uses `WebViewBridgeHost` (spec 21 §5.2). Where the bundled SPA's origin can call the loopback server, embedded profiles also use the bundled SPA; loading the SPA from the embedded server (`ServerUrl`) stays the fallback.

| Platform | Host | Bundled-SPA origin | Loopback HTTP from that origin | `https://` remote (fetch, upload, SignalR over `wss:`) | File picker | Notification | Deep link | Status and gaps |
|---|---|---|---|---|---|---|---|---|
| **Linux** (GTK4) | `WebViewBridgeHost` on the backend's `WebViewHandler` (`WebKit.WebView`). `HybridWebView` is not available: it falls through to MAUI's portable handler, whose `CreatePlatformView` throws `NotImplementedException` and ends the app. | `app://0.0.0.1`: a custom URI scheme on the web view's `WebContext`, registered as secure and CORS-enabled. A secure context (`crypto.randomUUID`, `crypto.subtle`). Already in spec 03's CORS list. | Works: fetch, upload and SignalR to `http://127.0.0.1:<port>` with the embedded token. No mixed-content blocking: WebKitGTK 2.54 does not block `http:`/`ws:` from a custom scheme registered as secure, not even to a LAN address. | Works: CORS from `app://0.0.0.1`, multipart upload, SignalR (`skipNegotiation`, WebSockets) over `wss:`. | `Gtk.FileDialog` (`OpenAsync`, `OpenMultipleAsync`); the native side uploads with `HttpClient`. `<input type=file>` opens WebKit's GTK chooser and uploads with fetch. Cancel throws `GLib.GException` "Dismissed by user". | `Gio.Notification` via `GApplication.SendNotification` (freedesktop backend outside a sandbox), default action `app.deep-link` with the route as target; a click reaches the SPA's `onDeepLink`. | `.desktop` file with `MimeType=x-scheme-handler/otomo` and `Exec=… %u` (resolved by `xdg-open` and `gio open`). The backend creates its `Gtk.Application` without `HandlesOpen` and offers no hook, so a launch with an `otomo://` argument forwards it itself: if the app ID's bus name has an owner, it registers a `Gio.Application` with `IsLauncher` and activates `app.deep-link` on the running instance (about 100 ms), otherwise it keeps the link until the page has loaded. | **Tested.** Gaps: no `HybridWebView`; no `HandlesOpen`; GirCore needs `Gio.Module.Initialize()` before Gio is used outside the backend's startup; no badge API (Unity `LauncherEntry` only on some docks); notifications show the process name until the app sets its name; `manifest-src` is reported as an unknown CSP directive (warning only). |
| **Windows** | Expected: `HybridWebView` (official, WebView2). | Expected `https://0.0.0.1`. | Not tested yet. | Not tested yet. | Not tested yet. | Not tested yet. | Not tested yet. | **Not tested yet.** Needs a Windows 10 (1809+) or 11 machine with the .NET 11 SDK, the `maui-windows` workload and the WebView2 runtime. |
| **macOS** (AppKit) | Expected: `WebViewBridgeHost`. A static check of `Microsoft.Maui.Platforms.MacOS` 0.1.0-preview.17.26612.1 finds a `WebViewHandler` (WKWebView) and no `HybridWebViewHandler`. | Not tested yet (a `WKURLSchemeHandler` for `app://0.0.0.1` is the counterpart of the GTK scheme). | Not tested yet. | Not tested yet. | Not tested yet. | Not tested yet. | Not tested yet. | **Not tested yet.** Needs a Mac with the Xcode version the `macos` workload requires (`net11.0-macos27.2`), the .NET 11 SDK and the `macos` workload. If AppKit is not usable, spec 21's rule applies (a Mac Catalyst head). |
| **Android** | `HybridWebViewHost` on MAUI's `HybridWebView` (Android System WebView). It serves `index.html` through `WebResourceRequested` with the CSP of D38, which the web view enforces. | `https://0.0.0.1`. A secure context. | Not applicable (mobile has no embedded server). Cleartext `http://` to a paired server works (D50): fetch, upload and SignalR over `ws:` to `http://127.0.0.1:<port>` (the host's server through `adb reverse`); `/connect` asked for the private-`http://` confirmation for `10.0.2.2`. | Not tested yet: the emulator has no trusted certificate for a local `https://` server. | Essentials `FilePicker`: the system picker (`OPEN_DOCUMENT`) with the accept list as MIME types; files outside it are greyed out. Cancel gives an empty list. The native side uploads with `HttpClient`. | `NotificationCompat` on the channel `otomo`; `POST_NOTIFICATIONS` is asked for on the next return to the foreground after the first notification that could not be shown (D59). A tap opens the route, also from the background. | Intent filter (`VIEW`, `DEFAULT`, `BROWSABLE`, scheme `otomo`) on a `singleTask` `MainActivity`; `OnCreate` and `OnNewIntent` hand the link to `DeepLinkRouter`. Works warm and from a cold start, and waits behind the app lock. | **Tested on the emulator.** Fixed on the way: MAUI on Android takes the `Content-Type` header's value as the MIME type and also sends the header, so `text/html; charset=utf-8` showed the page as text (the host now sends `text/html`); a profile switch did not reload the page (`LoadAsync` now sends it to `/`); and a cold-start link was lost while the web view was shown before the profile was known (the page now waits). Gaps: `https://`; a phone; Android 12 and older; other WebView versions. |
| **iOS** | Expected: `HybridWebView` (official). | Expected `app://0.0.0.1`. | Not applicable (mobile has no embedded server); App Transport Security matters for `http://` private addresses (spec 21 §6.3). | Not tested yet. | Not tested yet. | Not tested yet. | Not tested yet. | **Not tested yet.** Needs a Mac with Xcode, the `ios` workload, a simulator or device, and an Apple developer account for devices. |

Android was tested with MAUI 11.0.10, `Microsoft.Android.Sdk.Linux` 37.2.65 and the .NET 11.0.101 SDK on the Android emulator 37.3.10 (headless, AOSP image `android-37.0` x86_64, a Pixel 7 profile, Android System WebView 145.0.7632.218) against a local server reached through `adb reverse`. The emulator's `10.0.2.2` alias did not reach the host's loopback with this emulator's network stack (netsim).

Linux was tested with `Microsoft.Maui.Platforms.Linux.Gtk4` 0.1.0-preview.17.26612.1, MAUI 11.0.10, GirCore 0.8.1, GTK 4.24.2, WebKitGTK 2.54.3 (API 6.0), GLib 2.90.2 and the .NET 11.0.101 SDK, in a headless sway 1.12 on a private D-Bus session against two local servers: embedded mode on `http://127.0.0.1` and server mode on `https://127.0.0.2` (self-signed certificate trusted for the test with `NetworkSession.AllowTlsCertificateForHost`).

How the GTK4 bridge works (NA-03 builds it this way):
- **JS → .NET:** `UserContentManager.RegisterScriptMessageHandlerWithReply("otomo")`. `window.webkit.messageHandlers.otomo.postMessage(json)` returns a Promise that the native side resolves with `ScriptMessageReply.ReturnValue`, so `invoke` needs no request IDs. 50 round trips took at most 1 ms each.
- **.NET → JS:** `WebViewJavaScriptExtensions.RunJavaScriptAsync` (the backend's helper; GirCore's own `EvaluateJavascriptAsync` can crash, per the backend's README).
- **Injection:** one `UserScript` at document start in the top frame defines `window.__OTOMO_NATIVE__ = { platform, version, invoke, onDeepLink }` (the shape `maui-bridge.ts` expects). WebKit's allow-list patterns cannot contain a port (`http://127.0.0.1:5391/*` never matches), so the list names `http://127.0.0.1/*` and the script itself returns unless `location.origin` is the bundled origin or the active embedded server's origin.
- **Navigation:** `decide-policy` ignores every navigation outside the bundled origin and the active server's origin and hands it to `OpenExternal`.

The SPA's Content-Security-Policy (spec 22 §9.1) under WebKitGTK:
- **Fallback (SPA from the embedded server):** the server's policy applies unchanged. The user script, the script-message bridge and native → JS calls all work under it (user scripts and evaluation from the host are not subject to the page's CSP). `frame-ancestors 'none'` does not affect the top-level page. `http://127.0.0.1:<port>` is a secure context.
- **Bundled SPA:** no policy applies today (spec 22 §9.1). WebKitGTK does enforce a policy sent in the `app:` response headers (`URISchemeResponse.SetHttpHeaders`): with the server's policy for the active server's host, `eval` was blocked, requests to other servers were refused, and the SPA, the bridge and SignalR kept working. `connect-src ws://<host> wss://<host>` already admits `http(s)://<host>` (CSP 3 scheme matching), and the inline-script hashes match because the bundle has the same `index.html`. Applying the policy to the bundled SPA is an open proposal (spec 21 §11), not part of this decision.
- Nothing was loosened. Console messages and `securitypolicyviolation` reports contain the full blocked URL, including `access_token=` on WebSocket URLs: the host never logs them with their query.

**Consequences.** Spec 21 is adjusted: Linux uses `WebViewBridgeHost` with the bundled SPA for embedded and remote profiles; NA-03 builds the bridge as described above, and NA-08 builds Linux deep links on the forwarding launcher (or an upstream hook in the GTK4 backend) and maps a dismissed picker to an empty result. The other four platforms keep the expected hosts in the table until a spike on their hardware replaces "Not tested yet" with results; NA-01 stays open until then. `docs/guides/native-testing.md` has the manual checklist per platform.

---

## D38 — The bundled SPA gets the SPA's Content-Security-Policy
*Status: accepted, 2026-12-15 (the owner's choice for NA-03; checked on Linux, the other web views not yet)*

**Context.** Spec 22 §9.1 gives the SPA a Content-Security-Policy, but only where `otomo-server` serves it. The native apps load the SPA from their own bundle (spec 21 §5.2, D37), which ran without a policy (spec 21 §11). The NA-01 spike found that WebKitGTK enforces a policy sent with the `app:` response, and that the server's policy for the active server's host works there unchanged: `eval` was blocked, requests to other servers were refused, and the SPA, the bridge and SignalR kept working (D37).

**Decision.** The native web host sends the SPA's policy from spec 22 §9.1 with the bundled `index.html`, with these differences:
- `'self'` is the bundled origin (`app://0.0.0.1` on Linux; D37 lists the origin per platform).
- `script-src` is `'self'` plus the SHA-256 of each inline `<script>` in the `index.html` the host serves, computed by the host from that file (and from any script the host itself writes into it). Never `'unsafe-inline'` or `'unsafe-eval'` for scripts.
- `connect-src` is `'self'` plus the active connection's origin and its WebSocket counterpart: `http://<host>:<port> ws://<host>:<port>` for an `http` server (the embedded server on loopback, or a private address the user confirmed, spec 21 §6.3), `https://<host> wss://<host>` for an `https` one. Without an active connection it is `'self'` only. `Otomo:Cors:AllowedOrigins` is a server setting and plays no part.
- Every other directive is the one spec 22 §9.1 names, unchanged.

The host computes the policy each time it serves `index.html`, so a profile switch (which reloads the app) gets the new server. User scripts and the host's own JavaScript calls are not subject to the page's policy (D37), so the bridge needs no exception.

**Consequences.** On Linux, `WebViewBridgeHost`'s `app:` scheme handler sends the policy (NA-03). Hosts on the other platforms send it with their `index.html` response (`HybridWebViewHost` through `WebResourceRequested`, the macOS host through its `WKURLSchemeHandler`); whether each web view enforces it is checked when that platform is tested (D37). `img-src`, `media-src` and `frame-src` stay `'self'`, so the bundled SPA cannot load images, media or frames from the server by URL (attachment images in the chat, HTML artifact previews). Those loads do not work in the native apps today anyway: they carry neither a cookie nor the bearer token. The change that makes them work either loads them as `blob:` URLs, which the policy allows, or adds the active connection's origin to those directives with a new decision. WebKitGTK reports `manifest-src` as an unknown directive (a warning, not a violation); it stays, so the policy matches spec 22's.

---

## D39 — The bridge contract page is a separate page in debug builds only
*Status: accepted, 2026-12-15 (spec 21 NA-04; checked on Linux)*

**Context.** NA-04's acceptance criterion is a bridge contract test page, dev only, that passes on each platform. It must run in the app's own web view on the bundled origin (only there does the web host inject `window.__OTOMO_NATIVE__`), under the bundled SPA's Content-Security-Policy (D38), and it must neither ship in release builds nor be reachable in them. A route of the SPA cannot do that: the app bundles the SPA's production build (`BuildSpa`), where a route gated by a dev flag would still be compiled into the bundle, and the native apps never run the Vite dev server.

**Decision.**
- The page is its own small Vite build, not part of the SPA: sources in `web/src/dev/bridge-contract/` (the checks call the real `maui-bridge.ts`), built by `npm run build:bridge-contract` into `web/build-dev/bridge-contract/` with no inline script and no `eval`.
- `BuildSpa.targets` builds it and adds it to the heads' assets as `wwwroot/_dev/bridge-contract/` only when the configuration is `Debug` and the SPA is built from source (`-p:OtomoDevPages=false` leaves it out of a Debug build too). It is never copied into `Resources/Raw/wwwroot`, so a Release build cannot pick up a stale copy. `HybridWebViewHost` prepares the page for the bridge only in debug builds (`#if DEBUG`).
- Every HTML document a web host serves from the bundle gets the D38 policy, computed from that document's own inline scripts, not only `index.html`; on `HybridWebViewHost` the same documents get the injected script.
- The page is opened by navigating the app's web view to `/_dev/bridge-contract/index.html` (developer tools or the remote inspector); the SPA has no link to it. `?sideEffects=1` also runs the calls that show something outside the page (notification, share sheet, browser, file picker, QR scanner). It reports each check in a table and its result in `document.body.dataset.status` (`pass` or `fail`), so a test can read it through the inspector without test code in the app.

**Consequences.** Release builds contain no developer page: there `/_dev/bridge-contract/index.html` answers 404 (checked on Linux). The checks are the contract's executable description: a change to a bridge method's arguments, results or error codes changes `web/src/dev/bridge-contract/checks.ts` with it, and its unit test runs the checks against a stand-in host that follows the contract. The page is English only and outside the SPA's i18n, like other developer tooling.

---

## D40 — The desktop apps bundle a separately published, single-file otomo-server
*Status: accepted, 2026-12-15 (spec 21 NA-06; checked on Linux, Windows and macOS not yet)*

**Context.** D2 has the desktop apps run a bundled, self-contained `otomo-server`, and spec 21 §5.4 puts a single-file build of it under `server/<rid>/` next to the app, where `EmbeddedServerLocator` looks (NA-05). NA-06's criterion is that the app starts on a machine without .NET. App projects must never reference server projects (D2, `ProjectReferenceRulesTests`). The release workflow (spec 22, DP-06) also offers self-contained server binaries for bare metal. A self-contained single-file publish of `otomo-server` for linux-x64 is a 161 MB executable plus 150 MB of native libraries (xberg's `libxberg_ffi` and `libonnxruntime`, SQLite's `libe_sqlite3`); with `IncludeNativeLibrariesForSelfExtract` .NET puts them into the executable and extracts them into `~/.net` (or `DOTNET_BUNDLE_EXTRACT_BASE_DIR`) on the first start of every version; with `EnableCompressionInSingleFile` the executable shrinks to 72 MB, and in a measurement on linux-x64 the server needed about 70 MB more memory (305 MB instead of 230 MB after start) and started no faster (2.6–3.6 s either way).

**Decision.**
- A self-contained publish of `Otomo.Server.Host` for one runtime ID is a .NET single-file executable with its native libraries and `appsettings.json` beside it in the same folder: not extracted at run time, not compressed, not trimmed (EF Core, ASP.NET Core and reflection-based serialization are not trim-safe), without symbols or XML docs. `Otomo.Server.Host.csproj` holds these settings, so the desktop bundle and the release's bare-metal binary are the same build; the container image stays framework-dependent. `server/<rid>/` therefore holds a folder, not one file.
- A desktop head published for a runtime ID gets that folder in `server/<rid>/` of its publish folder through `BundleOtomoServer` (`src/Otomo.App.Shared/BundleServer.targets`, imported by every head through `Otomo.App.Heads.props`): it runs `dotnet publish` of `Otomo.Server.Host` as a separate build (an `Exec`, like `BuildSpa`'s npm) with the head's configuration, version, commit and sandbox image properties (D36), or copies `-p:OtomoServerPrebuiltDir=<folder>` (a build the release workflow made once per runtime ID). No project reference and no MSBuild task call: nothing of the server enters the app's build or dependency graph, and no global property of the head's build (target framework, output path) leaks into the server's. Runtime IDs are those xberg ships for (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`, `win-arm64`); mobile heads bundle nothing.
- The desktop head itself is published self-contained for the same runtime ID, as a folder (not single-file: its SPA is a folder of files beside the executable anyway), not trimmed (MAUI and GirCore use reflection).

**Consequences.** The published Linux app is a folder of about 410 MB (server 297 MB, SPA 22 MB; 159 MB as `tar.gz`, 124 MB with zstd -19), which packaging (NA-10) wraps without changing file modes. The server writes nothing outside its data folder at start. Release assets of the server for bare metal are archives of that folder (spec 22 §9.1). The machine still needs what the self-contained runtime links against and the desktop already has where GTK 4 and WebKitGTK run: glibc, ICU (`InvariantGlobalization` is off) and OpenSSL. Where the macOS `.app` keeps the folder (`AppContext.BaseDirectory` is `Contents/MonoBundle`) and whether code signing accepts an executable there is settled when the macOS head is built (`-p:OtomoServerBundleDir` places it anywhere).

## D41 — Server profiles in the native apps: http confirmation, Linux secret storage, switching and revocation
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-07; checked on Linux, Android and iOS not yet)*

**Context.** Spec 21 §6.3 allows pairing over `http://` with a private address once the user confirms a warning, but `addProfileByPairing(url, code, name)` (spec 19 §5.6) had no way to say that the user had confirmed (spec 21 §9.1, NA-04). Device tokens belong only in secure storage (spec 21 §8), and on Linux that is the Secret Service. The optional `Microsoft.Maui.Platforms.Linux.Gtk4.Essentials` package does this by running the `secret-tool` command-line program; it is not a dependency of the GTK4 backend, and only a preview of it is available. libsecret itself is already loaded, because WebKitGTK 6.0 depends on it. Spec 21 §6.2 does not say what switching profiles does to the embedded server, and nothing says what the app does once a server refuses its token.

**Decision.**
- **Private `http://`.** `addProfileByPairing` takes an optional fourth argument, `{ allowPrivateHttp }`. The rules for the URL:
  - `https://` is always allowed.
  - `http://` to loopback (`127.0.0.0/8`, `::1`, `localhost`) is allowed.
  - `http://` to a private IP literal needs the flag. The private ranges are `10/8`, `172.16/12`, `192.168/16`, `100.64/10` (CGNAT and Tailscale), `169.254/16`, `fc00::/7` and `fe80::/10`. Without the flag the call answers `confirmation_required`, and `/connect` shows the warning and calls again with the flag.
  - Any other `http://` URL is `invalid_argument`, host names included: a host name is never resolved to decide.
  - A failed pairing answers `pairing_failed`. Its message carries only the server's HTTP status and its `errorCode`, so it shows no server text (D16).
  - Pairing goes only to the URL the user entered, with no redirects and no cookies.
- **Linux storage.**
  - Device tokens are stored through libsecret (`libsecret-1.so.0`, P/Invoke, in `Otomo.App.Linux`). They go in the default collection with the schema `io.otomo.app.Secret`, under the attribute `key` = `otomo.profile.<id>.token`.
  - Without a usable Secret Service, pairing answers `unsupported`, and the app never falls back to a file.
  - Preferences, which never hold secrets, are `<appdata>/preferences.json`: mode 0600, written atomically.
  - No new package.
  - Android, iOS, Windows and macOS use the MAUI Essentials `Preferences` and `SecureStorage`.
- **Switching.**
  - A remote profile becoming active releases the embedded server. The server stops, unless it was started under keep-running (spec 21 §5.4, without `--parent-pid`); then it is left running, unsupervised, and the app no longer watches it.
  - Switching to "local" starts the embedded server again, or reconnects to the kept one.
  - The next launch opens the last active profile. If that was a remote profile, no embedded server starts. If its token cannot be read, the desktop falls back to "local" and mobile goes to `/connect`.
  - Removing a profile revokes its device on the server (best effort), and deletes its token and the profile.
  - Removing the active remote profile switches the desktop to "local" and mobile to `/connect`. "local" itself cannot be removed.
  - Pairing a URL that already has a profile renews that profile: it gets the new token, and the old device is revoked.
- **Revocation.**
  - In a native app, a 401 from the active server, or no session at all, goes to `/connect?reason=unauthorized` instead of `/login`.
  - The profile and its token are kept. `/connect` names the server and offers to pair it again, with its URL and name filled in, or to remove it.
  - The bridge has no event for this.

**Consequences.**
- Linux needs a running Secret Service provider (gnome-keyring, KeePassXC and the like) to add a remote server. Without one, the desktop app works only with "local", as spec 21 §6.7 already says.
- The private-address rule judges only the literal address. A name that resolves to a private address needs `https://`, or the address itself.
- The app notices a revoked device only when the server answers a request with 401, for example on the next API call or reload. It has no push for this.

---

## D42 — Deep links are routes; shared files are sent as files; Linux integrations go through GLib and GTK
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-08; checked on Linux, Windows, macOS, Android and iOS not yet)*

**Context.** NA-08 adds the integrations of spec 21 §6.4–§6.5 behind the bridge contract of NA-04: local notifications, deep links, opening links and folders outside the app, sharing and file picking. Spec 21 §9.1 left open what a `fileId` share sends and how a pairing link reaches `/connect` without pairing by itself (NA-07). Linux has no share sheet, and the GTK4 backend has no `HandlesOpen` (D37). Deep links, notification routes and shared or opened URLs are untrusted (D16).

**Decision.**
- **Deep links are routes.** Every head hands an `otomo://` URI to the shared `DeepLinkRouter`, which accepts only `otomo://open?route=<SpaRoute>` and pairing links (spec 03 §5.6), and sends the page a route through the existing `onDeepLink` channel; the bridge contract does not change for them. A pairing link becomes `/connect?pair=<the link, rebuilt from its checked parts>`; `/connect` parses it with `parsePairingLink`, fills in the server address and code, and pairs only when the user submits the form. A notification's click target is `otomo://open?route=<route>`, so clicks take the deep-link path and are checked again.
- **Notifications.** The SPA calls `notify` for `notification.created` only in a native app whose window does not have focus. Linux sends a `Gio.Notification` through the app's `GApplication` (GLib picks the freedesktop, GTK or portal backend); without a notification server nothing is shown and `notify` still resolves.
- **Linux deep links.** `Main` takes an `otomo:` argument out of the arguments GTK sees. When another instance owns the app ID's bus name, it activates `app.deep-link` on it through a `Gio.Application` with `IsLauncher` and exits; otherwise the app starts and delivers the link once the page has loaded. The `.desktop` file with `MimeType=x-scheme-handler/otomo` is part of the Linux head and installed by packaging (NA-10); the app never registers itself.
- **Opening outside the app on Linux.** `Gtk.UriLauncher` for `http`, `https` and `mailto` URLs and `Gtk.FileLauncher` for "Open data folder", with the app's window as parent (the OpenURI portal when sandboxed, GIO's default handler otherwise), not `xdg-open`.
- **Sharing a file sends the file, on every platform.** A `fileId` share downloads the file from the active connection with its token (`GET /api/files/{id}?download=true`; no redirects, no cookies) into a private temporary folder and shares that file: through the share sheet where there is one, through a Save dialog on Linux. A link to the server's file is never shared: it needs the session, and the embedded server's address means nothing to anyone else. A failed download answers the new bridge error code `download_failed`.
- **Sharing without a share sheet (Linux).** Text, URL and title go to the clipboard: the URL if there is one, else the text, else the title, as the web bridge's fallback does.
- **Platform defaults.** `Otomo.App.Shared` registers MAUI Essentials' `Launcher`, `Share` and `FilePicker` as the default `IExternalLauncher`, `IShareSheet` and `INativeFilePicker`, and a process-based folder launcher (`explorer.exe`, `open`) for Windows and macOS. Local notifications and the badge have no Essentials API: they stay "nothing shown" until each platform's own code exists.

**Consequences.** Spec 19 §5.6's `NativeBridge` keeps its methods and gains the error code `download_failed`; `/connect` gains the query parameter `pair`. Any process of the user can open an `otomo://` link or activate the running app's `app.deep-link` action, so the router's checks are the only gate, and nothing a link carries is acted on without the user. The Linux app needs a notification server for notifications and a handler for `x-scheme-handler/http(s)` and `inode/directory` to open links and folders; without them the calls do nothing visible. Shared files exist briefly in a temporary folder of the user; the next share deletes the previous one.

---

## D43 — The app lock: a device-only setting that covers the app and holds links and acting bridge calls
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-09; built and unit-tested in `Otomo.App.Shared`, the Android authenticator compiles; not yet run on Android or iOS)*

**Context.** Spec 21 §6.6 asks for an optional "Require device unlock to open otomo" that uses the biometric or device credential on resume after 5 minutes in the background. It did not say where the setting lives, whether a fresh start locks, what "background" is, what happens when the device loses its credential, or how a lock stays unbypassable by deep links, notification taps and bridge calls (D16, D42).

**Decision.**
- **The setting belongs to the device.** It is stored in the app's preferences (`otomo.app-lock.enabled`), not on any server and not per profile, and only the device's own unlock can change it: turning it on or off asks for the device credential first (turning it off needs no prompt when the device no longer has one). The SPA reads and sets it through two new bridge methods, `getAppLock` (`{ available, enabled }`) and `setAppLock({ enabled })`, in a native-only Settings section "This device". It is offered on Android (API 29+) and iOS only; desktops answer `available: false` and `unsupported`.
- **When it locks.** On every cold start while it is on, and on return after 5 minutes or more in the background. Background is MAUI's `Window.Stopped` (Android `OnStop`, iOS did-enter-background) until `Window.Resumed`; losing focus (`Deactivated`) is not background. The time away is the larger of the wall-clock and monotonic intervals (Android's monotonic clock stops in deep sleep); a wall clock that went backwards locks. 5 minutes is fixed, not a setting.
- **How it unlocks.** `IDeviceAuthenticator` per platform: Android's platform `BiometricPrompt` with weak biometrics or the device credential (`USE_BIOMETRIC`; no AndroidX package), iOS `LAContext` with `DeviceOwnerAuthentication`. The prompt opens by itself when the app becomes active; a cancelled prompt does not reopen by itself until the next return from the background, and the lock screen has an Unlock button. If the device no longer has a credential, the app unlocks and turns the setting off rather than locking the user out.
- **What the lock covers.** While locked, a native view replaces the web view (it stays loaded; SignalR may keep running). While the app is in the background with the lock on, the same view without text covers it, so the OS app switcher shows no content. No `FLAG_SECURE`: screenshots stay possible.
- **What waits.** `DeepLinkRouter` holds the latest link (also a notification tap) until the app is unlocked. `NativeBridgeDispatcher` answers the new error code `locked` to every call that acts or reveals: `addProfileByPairing`, `switchProfile`, `removeProfile`, `scanQrCode`, `pickAndUploadFiles`, `share`, `openExternal` and `setAppLock`. `getConnection`, `listProfiles`, `notify`, `setBadgeCount` and `getAppLock` stay allowed, so a page that keeps running behind the cover does not break. The lock is enforced on the native side only; the SPA never decides it.
- **Notifications** keep their content (no "hide content while locked" option).

**Consequences.** Anyone with the unlocked device can still use otomo; the lock is a second door for a phone that is left open, not encryption of the app's data. A page running behind the cover keeps receiving events and may send local notifications. The native→JS `resumed` message (D44) is sent while locked too: it carries only a duration. iOS needs `NSFaceIDUsageDescription` in its Info.plist. Linux, Windows and macOS never lock; the GTK4 backend does not raise `Stopped`/`Resumed` at all.

---

## D44 — Resume: the SPA checks its connection on return, keeps no presence while hidden, and refetches everything after a resync
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-09; checked in unit tests and headless on Linux; not yet run on Android or iOS)*

**Context.** Spec 21 §6.4 says that on mobile the SignalR connection drops while the OS suspends the app and that "on resume the SPA reconnects and resyncs". In practice a suspended app may come back with a socket that looks open but is dead (no close frame ever arrived), or with SignalR's retry waiting up to 30 seconds. Presence (spec 15) kept claiming the user was looking at a thread while the page was hidden, which suppressed notifications for it. Spec 19 left open what a resync refetches.

**Decision.**
- **One SPA-wide resume path**, in the browser and in every app: `followResume` listens to `visibilitychange`, to `online` and, in the apps, to the bridge's new `onResume` (the native→JS message `{ type: 'resumed', backgroundMs }`, sent on `Window.Resumed` and `Activated` after a stop). It calls `RealtimeHub.resume(hiddenMs)`:
  - not connected (dropped, or waiting for a retry): start a new connection now;
  - connected and hidden for 30 seconds or more: check the connection with a `SetPresence` call, at most 5 seconds; no answer → stop it and start a new one;
  - connected after a shorter absence: nothing.
  Events and callbacks from a replaced connection are ignored. A new connection resubscribes and signals `resynced`.
- **Presence is cleared while the page is hidden** (`SetPresence(null)`), and sent again when it is visible.
- **A resync refetches everything:** the app layout calls `queryClient.invalidateQueries()` on every `resynced`, so every open query (lists, chats, the inbox, the badge) is refetched. Components that keep a live overlay drop it as before.
- 30 seconds and 5 seconds are fixed constants (`resumeCheckAfterMs`, `resumeCheckTimeoutMs`).

**Consequences.** The return from a long absence costs one call, and a dead connection is replaced within 5 seconds instead of after the server's timeout. Missed events are not replayed: the data comes from the refetch, and missed notifications are in the inbox (spec 15). A page that is only hidden for a few seconds (switching tabs) does nothing extra. Notifications for the thread the user had open arrive while the app is in the background.

---

## D45 — The Linux app ships as an AppImage of the publish folder; the application ID and icon are final
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-10; built and checked headless on Linux; not yet released)*

**Context.** Spec 21 §6.7 names an AppImage for Linux ("and later Flatpak"), and NA-06 left the package formats to NA-10, to be made from the self-contained publish folder as it is (D40). NA-02 called the application ID `io.otomo.app` provisional: it is the GTK application ID and D-Bus name, the name of the desktop entry and icon (which notifications send as `desktop-entry`, D42), the Android package name, the Apple bundle IDs and the MSIX identity, none of which can change once a build is published. No app icon existed. The usual AppImage tools bundle the system libraries an app links (`linuxdeploy`), and `appimagetool` downloads its runtime unless given one. AppImages run through FUSE; some desktops register AppImageLauncher as the binfmt handler for them, which asks the user in a dialog before running one.

**Decision.**
- **Application ID** `io.otomo.app`, final for every platform (`Otomo.App.Heads.props`).
- **Icon.** A placeholder mark (a white ring on the SPA's accent colour `#3665E4`) until there is artwork: `src/Otomo.App.Shared/Resources/AppIcon/appicon.svg` and `appicon_foreground.svg` as the `MauiIcon` of the MAUI heads (Resizetizer makes every size, Android's adaptive icon included), and `src/Otomo.App.Linux/Packaging/io.otomo.app.svg` for Linux. Replacing these files changes the icon everywhere.
- **Linux format.** An AppImage only, `otomo-<version>-<arch>.AppImage` (`x86_64`, `aarch64`), made by `scripts/package-linux.sh` from the Release publish folder: the folder unchanged in `usr/lib/otomo` (files and modes), `AppRun` a link to its launcher, the desktop entry and the icon (SVG and a 256 px PNG, also as `.DirIcon`) at the top and under `usr/share`. The version in the name is the publish's own (its `deps.json`).
- **No system library inside.** GTK 4.12+, WebKitGTK 6.0, libsecret, ICU, OpenSSL and FUSE come from the system, as §6.7 says; WebKitGTK cannot be bundled reliably (helper processes, GPU and sandbox), so no `linuxdeploy`.
- **Tools.** `appimagetool` 1.9.1 and the type 2 runtime 20251108, pinned by SHA-256 in the script and fetched only by `scripts/package-linux.sh --fetch-tools` into `artifacts/tools/`; appimagetool runs extracted (no FUSE while building) with the pinned runtime, without AppStream metadata, update information (zsync) or a GPG signature. Timestamps inside the image are the commit's (`SOURCE_DATE_EPOCH`).
- **Desktop integration stays outside the app (D42).** The AppImage carries `io.otomo.app.desktop` with `Exec=otomo %u`; AppImage integration tools (Gear Lever, AppImageLauncher), or the user by hand, install it with `Exec` pointing at the file. Without that, the app runs but `otomo://` links and the notifications' desktop entry do not resolve.
- **Flatpak stays later**: it needs the GNOME runtime from Flathub, the Secret portal and access to a container engine's socket from inside the sandbox, each its own decision.

**Consequences.** The Linux download is one file of about 146 MB (the publish folder is 410 MB); it starts on systems with the libraries above and FUSE (otherwise `--appimage-extract-and-run`). Each start mounts the image read-only under `TMPDIR`; a server kept running (spec 21 §5.4) runs from the mount of the launch that started it, which stays until that server ends, and the next launch reconnects to it by process name across mounts. Tests and scripts start an AppImage only with `APPIMAGELAUNCHER_DISABLE=1` in an environment without the user's display. An ARM64 AppImage is made the same way with the aarch64 runtime but has not run. Changing the application ID later means a new app for every platform.

---

## D46 — Version numbers come from `Version`; packages are built unsigned or debug-signed, and signed only from CI secrets
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-10; Linux and Android built and checked on Linux; Windows, macOS and iOS not built yet)*

**Context.** Spec 21 §6.7 asks for packages that are "unsigned by default, signed when secrets exist", and spec 22 §5.5 names the secret groups `WINDOWS_CERT`, `APPLE_*` and `ANDROID_KEYSTORE*` without saying what they hold or how a build uses them. Every platform needs a whole-number build version that only grows (Android `versionCode`, Apple `CFBundleVersion`), and Apple and MSIX accept only digits in the version shown; NA-02 left `ApplicationVersion` at `1`. Android cannot install an unsigned APK, and an AAB is only useful for Google Play.

**Decision.**
- **Versions.** `Otomo.App.Heads.props` computes both numbers from `Version` (set from the release tag, spec 22 §5.4), which must be `M.m.p` or `M.m.p-<label>.<n>`, optionally with `+<metadata>`, with `M` ≤ 999, `m` and `p` ≤ 99 and `n` ≤ 98: `ApplicationDisplayVersion` is `M.m.p`, `ApplicationVersion` (the version code) is `((M×100+m)×100+p)×100+s`, with `s` = 99 for a release and `n` for a prerelease. So 0.1.0 is 10099, 1.2.3-rc.4 is 1020304, and a release orders after its prereleases. The target `OtomoCheckAppVersion` stops every head's build on any other form. MSIX's `M.m.p.0` and whether MAUI puts the version code into its fourth part (at most 65535) are for the Windows packaging task to check.
- **Android.** `scripts/package-android.sh` builds Release for `android-arm64` and `android-x64`. With the release keystore it writes `otomo-<version>-android.apk` and `otomo-<version>-android.aab`; without it, only `otomo-<version>-android-debugkey.apk`, signed with the build machine's .NET Android debug key, which installs but cannot be updated by a build with another key.
- **Linux.** Not signed; the release's SHA-256 sums are the check (spec 22 §9.1).
- **Secrets only from the CI environment**, as GitHub Actions secrets of a `release` environment that only `v*` tags can use, so pull requests never see them. Android: `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD` (for a PKCS12 keystore the key password is the store password). All four set: the keystore is decoded into a private temporary file (0600) that is deleted on exit, and the passwords reach the build as `env:` references, never on a command line. None set: the debug key. Some set: the build stops. For the other platforms' tasks: Windows `WINDOWS_CERT_BASE64` (`.pfx`) and `WINDOWS_CERT_PASSWORD`; Apple `APPLE_CERT_P12_BASE64`, `APPLE_CERT_PASSWORD`, `APPLE_TEAM_ID`, `APPLE_NOTARY_KEY_P8_BASE64`, `APPLE_NOTARY_KEY_ID`, `APPLE_NOTARY_ISSUER` and, for iOS, `APPLE_IOS_PROFILE_BASE64`.
- **What an unsigned build tells the user** is written once, in `docs/guides/installing-apps.md`, which the release notes (DP-06) and the desktop guide (DP-07) link: how to check a download's SHA-256, and per format what the system shows and what to do. The app itself shows nothing about it.

**Consequences.** The version in `Directory.Build.props` and every tag must keep this form; a fourth-level fix or a prerelease without a number needs a new decision. Debug-key Android builds from CI runners each have a different key, so moving between them, or to the release-signed build, needs an uninstall, which removes the paired servers. Without Apple secrets there is no iOS build and the macOS app is only ad-hoc signed; without a Windows certificate the MSIX cannot be installed normally (the zip remains).

---

## D47 — The embedded token is accepted only from loopback clients; embedded mode ignores forwarded headers
*Status: accepted, 2026-12-15 (the owner's choice for spec 21 NA-11)*

**Context.** Spec 03 §8 protects the embedded token by "loopback bind only". NA-11 lets the desktop's embedded server listen on every interface so phones can pair with it, and then that no longer holds: anyone on the LAN who got hold of the token would be the owner, without a password or a device. The token lives in a file on the desktop and must stay a local key. `Otomo:Proxy:Trusted` makes the server take the client address from `X-Forwarded-For`, which any client can send.

**Decision.**
- The `Embedded` scheme authenticates only a request whose connection comes from a loopback address (`127.0.0.0/8`, `::1`, or IPv4-mapped forms of them). From any other address the token is refused like a wrong one (`401 unauthenticated`), and so is `POST /api/internal/shutdown`. This holds whether or not the server listens on other interfaces.
- Embedded mode never calls `UseForwardedHeaders`. If `Otomo:Proxy:Trusted` is set in embedded mode, the server logs a warning at startup and ignores it.
- Device tokens and cookies work from any address in both modes, as before. Phones that pair with a desktop use device tokens (spec 03 §5.6).

**Consequences.** A desktop's own app always connects through `127.0.0.1`, also while it serves other devices. A reverse proxy in front of an embedded server cannot pass the embedded token on. Such a setup is server mode's job. Tests that use ASP.NET Core's `TestServer`, which has no client address, set one explicitly.

---

## D48 — "Allow other devices to connect": a fixed port on every interface, the owner's password first, and the address other devices use
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-11; built and checked headless on Linux; not yet checked with a phone)*

**Context.** Spec 21 §5.4 has the setting restart the embedded server "bound to `0.0.0.0:<fixed port>` after the owner has set a password", and show "the LAN/Tailscale URL and pairing QR". The embedded server normally picks a free loopback port at each start. Phones keep the URL they paired with, so the port must stay the same. The QR code needs a URL the phone can reach (`PublicBaseUrl`, spec 03), and the desktop may have several addresses or none. NA-07 left open what `ReleaseAsync` (the desktop switching to a remote profile) means for a desktop that serves other devices.

**Decision.**
- **Desktop settings** live in `<appdata>/desktop.json`: `keepServerRunning`, `allowOtherDevices`, `port` (default 5280, 1024–65535) and `publicBaseUrl`. They are never secret.
- **Binding.** With sharing on, the server starts with `--urls http://0.0.0.0:<port>` and `--public-base-url <publicBaseUrl>`. Otherwise it listens on `127.0.0.1` as before. A loopback port it already used is kept if it is still free, so turning sharing off does not change the app's URL.
- **Port in use.** When the fixed port cannot be bound on every interface, the server runs on a loopback port instead and the state is `portInUse`. The app keeps working; other devices cannot connect until the user saves again with the port free (or another port).
- **The owner's password first.** Turning sharing on (from off) asks the running server, with the embedded token, whether the owner has a password (`GET /api/me`, `hasPassword`). If not, it is refused with `password_required`; if this computer's server is not the active one, with `not_connected`. The SPA offers to set the first password right there (`PUT /api/me/password`, no current password needed).
- **The address.** The app lists this computer's addresses: LAN means a private IPv4 address (`10/8`, `172.16/12`, `192.168/16`) on an interface that is up and has an IPv4 gateway; Tailscale means an address in `100.64/10`. LAN addresses come first. `publicBaseUrl` is required while sharing and is either an `https://` URL (for example from `tailscale serve`) or `http://<private IPv4>:<the same port>` with no path. Anything else is `invalid_argument`. Interface names are cut to a safe set of characters (D16).
- **Restarts.** Saving restarts the server, with the same token, when sharing changes, or while sharing when the port or address changes, or when keep-running is turned on for a server that watches the app. Otherwise it only saves. A server kept running from an earlier run is reconnected only if its recorded sharing, port and address match the settings; otherwise it is stopped and started again.
- **Independent of keep-running and profiles.** Other devices reach the desktop while its server runs: while the app is open, or with keep-running also after it closes. Switching the desktop to a remote profile releases the server as before (NA-07), so other devices lose it unless keep-running is on.
- **When the app's own URL changes** (sharing turned on moves the server to the fixed port), the app loads the SPA again. The SPA remembers the settings route for 2 minutes in `sessionStorage` and returns to it once.

**Consequences.** A desktop that serves other devices has a stable URL. The firewall of Windows and macOS may ask about the port the first time, and on Linux a host firewall may block it; the app does not change firewall rules. Over `http://` the traffic is not encrypted. D41's confirmation on the phone says so, and `https://` needs the user's own proxy or `tailscale serve`. Port 5280 is also the dev server's port, which the port-in-use state covers.

---

## D49 — `getDesktopSettings` and `setDesktopSettings` in the native bridge; pairing from Settings → This device
*Status: accepted, 2026-12-15 (the owner's choices for spec 21 NA-11; a spec 19 §5.6 change)*

**Context.** Spec 21 NA-05 left the keep-running setting to a file until the SPA could change it, and NA-11 asks for both desktop settings in the SPA (spec 19 §5.6). The server has `POST /api/devices/pairing`, but the SPA had no pairing dialog and no way to set a password (spec 20 §6.1 places "Devices & pairing" in Settings).

**Decision.**
- `NativeBridge.getDesktopSettings(): Promise<DesktopSettingsState>` returns `{ available, keepServerRunning, allowOtherDevices, port, publicBaseUrl, sharing: 'off' | 'on' | 'portInUse' | 'stopped', addresses: { kind: 'lan' | 'tailscale', address, interfaceName }[] }`. `available` is true only in the desktop apps. The browser and mobile answer `available: false`.
- `setDesktopSettings({ keepServerRunning, allowOtherDevices, port, publicBaseUrl })` replaces all four and resolves with the new state once the server runs again. It is refused while the app is locked. A new error code, `password_required`, joins `NativeBridgeErrorCodes`. Elsewhere it is `unsupported`.
- The UI is a section "This computer's server" in Settings → This device, in the desktop apps only:
  - the two switches, the port, the address (detected addresses or another `https://` one), and the status;
  - the inline "Set a password" form when it is needed;
  - "Pair a device" while sharing is on: a dialog with the code, a countdown, the server address, the `otomo://pair` link with a copy button, and its QR code. The QR code comes from `uqr` 0.1.3 and is drawn as one SVG path, black on white, error correction M, with a 4-module quiet zone.
- A full Settings → "Devices & pairing" page (listing and revoking devices, pairing from a browser) stays its own task.

**Consequences.** The SPA can change the embedded server without a restart of the app. The native side checks every value again. The same dialog can later move into "Devices & pairing".

---

## D50 — Android allows cleartext HTTP and mixed content for servers the user pairs with
*Status: accepted, 2026-12-15 (the owner's choice for spec 21 NA-11; built, not yet run on a device)*

**Context.** A phone pairs with a desktop over `http://<LAN or Tailscale address>:5280` (D48), after D41's confirmation. Android blocks cleartext HTTP by default (API 28+), and the bundled SPA's origin is `https://0.0.0.1` inside the HybridWebView, whose default mixed-content mode blocks `http://` requests from an `https://` page. Android's network security config cannot list a whole private address range; it names domains only.

**Decision.**
- `Platforms/Android/Resources/xml/network_security_config.xml` permits cleartext traffic for the app, with the system's trust anchors only (no user CAs). The manifest points to it.
- The HybridWebView's `MixedContentMode` is `AlwaysAllow` (Android only). The page's CSP still lists only the active server's origin in `connect-src` (D38), so the page reaches no other `http://` origin.
- Which `http://` servers the app talks to stays the native side's rule: D41's pairing URL rule (https, loopback, or a private address after the user confirmed).

**Consequences.** The phone can use a desktop on the LAN or Tailscale without HTTPS. The OS no longer blocks a cleartext request the app's own code makes, so D41's rule and the CSP are what keep the app on `https://` everywhere else. iOS's App Transport Security needs the same decision when the iOS head is built.

---

## D51 — The release workflow: reusable image and deploy workflows, CI checked by API, the version set in the checkout, and a dry run
*Status: accepted, 2026-12-16 (the owner's choices for spec 22 DP-06; scripts tested and a local dry run made on Linux; not yet run on GitHub)*

**Context.** Spec 22 §5.5 has `release.yml` check that CI passed for the commit, build the images, binaries and packages, and deploy to production on approval. `images.yml` published release tags by itself on every `v*` push, and `staging.yml` built the server image and deployed it inline (DP-04, DP-05). Copying those steps into the release would leave three copies. CI runs on pull requests and on pushes to `main`, not on tags. §5.4 has the release workflow set `Version` in `Directory.Build.props` and `web/package.json` from the tag, and D46 limits which versions the app heads accept. A release can only be tried by tagging.

**Decision.**
- **Reuse.** `images.yml` gets a `workflow_call` trigger and loses its own `v*` tag trigger. `release.yml` calls it, and its publish job returns the image digests. Staging's build and deploy jobs move into the reusable workflows `server-image.yml` (inputs: commit, version, sandbox tag, tags; outputs: image, digest) and `deploy.yml` (environment, secret prefix, image tag, commit, expected version), which `staging.yml` and `release.yml` both call. `deploy.yml` reads `<PREFIX>_*` secrets and variables of its environment, so staging keeps its `STAGING_*` names and production uses `PRODUCTION_*`. The release logic (versions, tags, archives, the smoke test, sums, SBOMs, notes, the CI check) lives in `scripts/release.sh`, and `images.yml` takes its release tags from there too.
- **CI for the commit.** Before anything builds, `release.sh check-ci` asks the GitHub API (`gh`, `actions: read`) for runs of `ci.yml` for the tagged commit. It passes on a successful run started by a push or by hand, waits up to 60 minutes while one is queued or running, and fails otherwise. Pull-request runs do not count, because they test a merge commit. Commits off `main` can be released once CI ran on them by hand.
- **Versions.** A tag is `v` plus D46's form without build metadata (image tags cannot hold `+`) and without leading zeros (SemVer). Anything else stops the release before it builds. Every building job runs `release.sh set-version` in its own checkout: `Directory.Build.props` and `web/package.json` with its lock file get the version (with `npm version`), and nothing is committed back. Builds also get `-p:Version` or `OTOMO_VERSION` explicitly. Prereleases publish only their version tag and are marked as prereleases. Releases also publish `<major>.<minor>` and `latest`.
- **Jobs and permissions.** The workflow has `permissions: {}`, and each job states its own. Only the job that creates the GitHub Release has `contents: write`, only the image jobs have `packages: write`, and only the Android job uses the `release` environment (D46). The release is created as a draft, the files are uploaded, and then it is published. A tag that already has a release fails.
- **Production** is a call of `deploy.yml` with environment `production` after the release. It runs only when the repository variable `PRODUCTION_DEPLOY` is `true` and the tag is not a prerelease, and the environment's required reviewers approve it.
- **Dry run.** A manual run of `release.yml` with a version builds the binaries, the packages (Android with the debug key) and the SBOMs of the files, then `SHA256SUMS` and the notes. It uploads them as one workflow artifact and builds no image, creates no release and deploys nothing. `scripts/release.sh dry-run` does the Linux part of it locally.

**Consequences.** A `v*` tag builds the sandbox images once, inside the release, and the GitHub Release waits for them. Tagging a commit whose CI has not run (for example, a commit pushed to a branch only) needs a manual CI run first. `Directory.Build.props` on `main` keeps its own version after a release, so `edge` builds report it until someone raises it. Staging's behaviour is unchanged except that `deploy.yml` sets `OTOMO_IMAGE` on the compose command; it names the same `edge` tag as the VM's `.env`. Whether GitHub skips the environment when its expression is empty (the Android job in a dry run), and whether a reusable workflow's job reads its environment's secrets by a computed name, is first shown by a real run.

---

## D52 — Release assets, SBOMs and tools: archives under one folder, SPDX per binary and image, tools pinned in the script
*Status: accepted, 2026-12-16 (the owner's choices for spec 22 DP-06)*

**Context.** Spec 22 §5.5 asks for self-contained server binaries with SHA-256 sums, SBOMs made with `syft` and release notes made with `git-cliff`. D40 made the binary a folder, and spec 22 §9.1 an archive per runtime ID. Upload and download of workflow artifacts drop file modes, and the macOS and Windows runners have different `tar` and no `zip`. Each new GitHub action is another supplier the release trusts (T9), while D45 already pins downloaded tools by SHA-256 in a script.

**Decision.**
- **Names.** Every asset is in one flat folder:
  - `otomo-server-<version>-<rid>.tar.gz` for `linux-x64`, `linux-arm64` and `osx-arm64`, and `.zip` for `win-x64`. Each holds one top folder of the same name, made with Python's `tarfile` or `zipfile` on every runner: entries sorted, file modes kept, owner root, the commit's time, no symbolic links, so the same folder gives the same bytes.
  - `otomo-<version>-x86_64.AppImage` (D45), and `otomo-<version>-android.apk` with `.aab`, or `otomo-<version>-android-debugkey.apk` (D46).
  - `<asset>.spdx.json` for SBOMs.
  - `SHA256SUMS` over all of them in `sha256sum` format.
- **Binaries.** Each runtime ID is published, started and archived on its own OS (`ubuntu-24.04`, `ubuntu-24.04-arm`, `macos-latest`, `windows-latest`). The smoke test starts it with a throwaway data folder and no sandbox engine and checks `/health/ready` and the version in `/api/meta`. The AppImage bundles the linux-x64 server unpacked from its released archive.
- **SBOMs** (SPDX JSON, syft) for the four server binaries, for the Linux app's publish folder and, on tags, for the three images by digest. None for the APK, whose .NET assemblies syft does not read.
- **Notes.** `release.sh notes` writes the install section (links to `deploy/README.md` and `docs/guides/installing-apps.md` at the tag), the images with their digests, the list of files, and then git-cliff's grouping of the Conventional Commits since the previous release (`cliff.toml`). The previous release is the latest earlier release tag for a release, so prereleases are folded in, and the latest earlier tag of either kind for a prerelease. It shows Features, Fixes, Performance, Documentation and Other (refactor, build, revert). It leaves out `ci`, `chore`, `style` and `test` commits (except breaking ones), commits that are not Conventional Commits, and commit bodies.
- **No new actions.** The workflows use the `gh`, `docker`, `dotnet` and `npm` CLIs and the actions `ci.yml` already pins. syft 1.57.2 and git-cliff 2.14.2 (and actionlint 1.7.12, for checking the workflows locally) are fetched only by `scripts/release.sh --fetch-tools` into `artifacts/tools/`, from their GitHub releases, for Linux x86_64 or aarch64, with SHA-256 pinned in the script and checked on every use.

**Consequences.** A download is checked with `sha256sum -c SHA256SUMS --ignore-missing`, and a bare-metal install unpacks one folder. Updating a tool means a new version and SHA-256 in `release.sh`, which Dependabot does not see. The archives are reproducible from the same publish folder, but the .NET publish itself is not checked for reproducibility. The SBOMs of the binaries and the app list the NuGet packages that syft finds in their `deps.json` files (the native libraries only as the NuGet packages that carry them, the SPA not at all); the image SBOMs also list the OS packages.


---

## D53 — The server archive carries the SPA, and server mode serves `wwwroot` beside the executable by default
*Status: accepted, 2026-12-16 (the owner's choice for spec 22 DP-07)*

**Context.** Spec 22 §5.3 has bare-metal installs download the self-contained `otomo-server` from the release and run it, and `docs/guides/installing-apps.md` §4 says to unpack it and start it. The server archive (D52) held only the publish folder, and `Otomo:SpaRoot` defaults to unset, which means the server serves no UI (spec 03 §5.1): a bare-metal server answered the API but showed no page in a browser. The container image sets `OTOMO__SPAROOT=/app/wwwroot`; the desktop apps bundle the SPA themselves and pass no SPA root to their embedded server.

**Decision.**
- `scripts/release.sh server` takes the built SPA (`--spa <folder>`, required) and copies it into the publish folder as `wwwroot/` before the smoke test and the archive, so every server archive contains it. The smoke test also checks that `/` serves the SPA's `index.html`. `release.yml`'s server jobs download the `release-spa` artifact that the app jobs already use.
- In server mode, when `Otomo:SpaRoot` is not configured at all, the server serves `wwwroot/` in the folder of its executable (`AppContext.BaseDirectory`) if that folder has an `index.html`. A configured value wins, and an empty value (`OTOMO__SPAROOT=`, `--spa-root ""`) means no UI. Embedded mode never uses this default.
- Desktop apps that bundle a server from an archive (`-p:OtomoServerPrebuiltDir`, D40) leave its `wwwroot/` out (`BundleServer.targets`), because they serve their own bundled SPA.

**Consequences.** `tar -xzf … && ./otomo-server` serves the web UI, and the systemd unit (D54) needs no SPA flag. Each server archive grows by the SPA (about 21 MB unpacked, about 6 MB compressed), and its SBOM does not list the SPA's npm packages (D52). The container image keeps its explicit setting. A development build (`dotnet run`) has no `wwwroot/` beside it and is unchanged.

---

## D54 — `otomo-server install-service` writes a hardened systemd unit and a root-only environment file with a setup token, and starts nothing
*Status: accepted, 2026-12-16 (the owner's choices for spec 22 DP-07)*

**Context.** Spec 03 §5.1 and spec 22 §5.3 name a subcommand `otomo-server install-service` that "writes a systemd unit" with `User=otomo`, the `docker` group and `ReadWritePaths=/var/lib/otomo`, without saying more. A setup token is generated and printed only when the server binds beyond loopback (spec 03 §5.5), so a bare-metal server bound to loopback behind Caddy or `tailscale serve`, as the guides recommend, would accept the first setup from anyone who reaches the proxy before the owner does.

**Decision.**
- **Command.** `otomo-server install-service [--name otomo] [--user otomo] [--data-dir /var/lib/otomo] [--urls http://127.0.0.1:8080] [--docker-group docker | --no-docker] [--env-file /etc/otomo/otomo.env] [--unit-dir /etc/systemd/system] [--exec <path>] [--print] [--force]`, Linux only. `--exec` defaults to the running executable and is refused when that is the `dotnet` host (a framework-dependent build). Paths must be absolute, names must be plain systemd and user names, URLs absolute `http`/`https`; a URL beyond loopback is allowed with the bind-safety warning (spec 03 §6). Exit codes as `restore`: 0, 1 when writing failed or was refused, 2 for wrong arguments.
- **Files.** `<unit-dir>/<name>.service` (0644); an existing unit is replaced only with `--force`. The environment file (0600, created with its folder) only when it does not exist, never overwritten: a new setup token (`OTOMO__AUTH__SETUPTOKEN`, `ots_` + 32 random bytes, as the server generates) and the other settings commented out. systemd reads it as root before starting the service. The token is not printed; the output says how to read it (`sudo grep`). `--print` writes the unit to standard output and touches no file.
- **The unit.** `Type=exec`, `User=`/`Group=` the user, `SupplementaryGroups=` the Docker group (not with `--no-docker`), `ExecStart=<exec> --data-dir <dir> --urls <urls>`, `WorkingDirectory=` the executable's folder (so `appsettings.json` and `wwwroot/` are found), `EnvironmentFile=-<env file>`, `Environment=ASPNETCORE_ENVIRONMENT=Production`, `StateDirectory=` (when the data folder is under `/var/lib`, so systemd creates it 0750 for the user), `ReadWritePaths=<data dir>`, `Restart=on-failure`, `RestartSec=5`, `TimeoutStopSec=40` (the 30 s drain, spec 03 §6), `UMask=0027`, and sandboxing: `NoNewPrivileges`, `ProtectSystem=strict`, `ProtectHome`, `PrivateTmp`, `PrivateDevices`, `ProtectKernelTunables`, `ProtectKernelModules`, `ProtectKernelLogs`, `ProtectControlGroups`, `ProtectClock`, `ProtectHostname`, `RestrictNamespaces`, `RestrictRealtime`, `RestrictSUIDSGID`, `LockPersonality`, `RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK`, `SystemCallArchitectures=native`, `SystemCallFilter=@system-service`, an empty `CapabilityBoundingSet` and `AmbientCapabilities`. Not `MemoryDenyWriteExecute`, which the .NET JIT cannot run under.
- **Nothing else.** The command creates no user or group and runs no `systemctl`; it prints those steps (`useradd --system …`, `systemctl daemon-reload`, `systemctl enable --now`). The bare-metal guide shows the same unit for people who write it by hand.

**Consequences.** A bare-metal install has a setup token without exposing the server, the token never appears on a command line or in the journal, and the guide's commands stay short. The `docker` group stays root-equivalent (T4); rootless Podman needs a different unit, which the guide only describes. A unit written for one data folder or user is regenerated with `--force` for another. The server's own setup-token rule (spec 03 §5.5) is unchanged.

---

## D55 — The PWA: a push-only service worker, Chromium's installability check for "installable", and axe-core for the accessibility pass
*Status: accepted, 2026-12-16 (the owner's choices for spec 19 UI-14)*

**Context.** Spec 19 §6.5 describes a service worker "used only for Web Push (spec 15) and app-shell caching of hashed assets", while task UI-14 says "service worker (push only)". The push-only worker `static/sw.js` already exists and is registered only when push is turned on (spec 15). UI-14's acceptance asks for "Lighthouse PWA installable", but Lighthouse removed its PWA category in version 12; its former `installable-manifest` audit was Chromium's own installability check. "Axe shows no serious violations on main pages" names neither the rule set nor the pages. The SPA's Content-Security-Policy (spec 22 DP-09) allows no inline script, so axe cannot be inserted as a `<script>`.

**Decision.**
- **Service worker: push only.** No `fetch` handler, no Cache Storage, no offline data, and the worker is registered by `subscribePush` only, never when a page loads. Hashed assets are cached by HTTP (`/_app/immutable/` is served immutable; everything else `no-cache`). This replaces §6.5's app-shell caching. The worker therefore never caches API responses or signed-in pages.
- **Manifest.** `static/manifest.webmanifest` (`id` and `start_url` `/`, `display: standalone`, theme `#3665e4`, background the light theme's), PNG icons 192 and 512 (`any`), 512 `maskable` and a 180 px `apple-touch-icon`, all rendered from the D45 mark by `scripts/gen-web-icons.sh` (`rsvg-convert`) and committed. The favicon becomes the D45 mark. `<meta name="theme-color">` follows the light and dark backgrounds.
- **"Installable"** means Chromium's installability check (`Page.getInstallabilityErrors` over the DevTools protocol) reports no errors. Playwright runs it in a persistent headless profile of the full Chromium build in a temporary folder, because Chromium reports `in-incognito` for every private context. Lighthouse is not added.
- **Accessibility pass.** `axe-core` (4.14.1, a dev dependency, exact version) is injected with `page.evaluate`, which the page's policy does not apply to. Rules: the WCAG 2.0, 2.1 and 2.2 A and AA tags. Serious and critical violations fail the test; moderate and minor ones are listed in the test report. The "main pages" are `/setup`, `/login`, `/connect`, every top-level page, every Settings section, one page of each kind under an agent (a chat with a streamed answer and tool cards, a chat waiting for an approval, the editor, the computer, a run trace), the command palette, a dialog and a menu open, in the light and the dark theme at 1280 px, and the shell with bottom tabs and the navigation sheet at 390 px. Fixes go into `components/ui` and the theme tokens first.

**Consequences.** otomo has no offline mode and no cached app shell; a first load after a release fetches the new `index.html` as before. The CSP stays as it is (`manifest-src 'self'` was already there). The installability test needs the Playwright Chromium build CI already installs, not a branded Chrome. The theme's `--primary`, `--destructive` and status colors are darker in light mode and `--destructive` lighter in dark mode, so text in those colors meets 4.5:1 for every accent. A future spec that wants offline use or app-shell caching needs a new decision.

---

## D56 — Settings → Devices & pairing: the page, its four rules, and a fresh authentication for pairing codes
*Status: accepted, 2026-12-16 (the owner's choices for spec 03 API-13)*

**Context.** Spec 03 §7 lists "Settings → Devices: list, revoke, Pair a device dialog", and spec 20 §6.1 names a section "Devices & pairing", but no task built them: the only pairing UI was the dialog in the desktop app's Settings → This device (D49), and the deployment guides created codes with `curl`. Some cases had no answer: a pairing link that points to a loopback address (the server has no `PublicBaseUrl` and listens on loopback), a desktop app whose own server other devices cannot reach, revoking the device the client itself uses, and old revoked devices filling the list. A pairing code lets a new device sign in as the owner, yet any signed-in session could create one.

**Decision.**
- **Task API-13** in spec 03: Settings → Devices & pairing (`/settings/devices`), in the browser and the native apps, reusing the pair dialog, the QR code and `lib/api/devices.ts`.
- **a) Loopback warning.** When the pairing link's server is a loopback address (`localhost`, `127.x`, `::1`), the dialog says other devices cannot reach it and names `PublicBaseUrl` (`--public-base-url`, `OTOMO__PUBLICBASEURL`).
- **b) Desktop not sharing.** In a desktop app on its own server that does not let other devices connect now, the page links to Settings → This device ("Allow other devices to connect") instead of offering a code.
- **c) Revoking this device** is allowed, after a warning that it signs this client out.
- **d) Revoked devices** sit in a collapsed "Show revoked devices" list under the active ones (`GET /api/devices?revoked=true|false`).
- **e) Fresh authentication for pairing codes.** `POST /api/devices/pairing` needs a fresh authentication (D35), else `403 reauthentication_required`; the dialog asks for the password inline and continues. Embedded mode is always fresh. The Tailscale guide's `curl` steps are replaced by the page.

**Consequences.** A stolen session cookie or device token no longer suffices to enroll a new device without the password. Scripts that create pairing codes call `POST /api/auth/confirm` first (the guide test and the native headless test do). The page is one more Settings section after Secrets.

---

## D57 — Passkeys: browser only, a section "Sign-in & passkeys", fresh authentication to add or remove, and no fresh authentication from a passkey sign-in
*Status: accepted, 2026-12-16 (the owner's choices for spec 03 API-11)*

**Context.** Spec 03 §5.5 names four ceremony endpoints for optional passkey sign-in with ASP.NET Core Identity's built-in support, but no place to manage passkeys and no rule on how they relate to fresh authentication (D35). WebAuthn binds a passkey to the page's host name and works only in a secure context with a host name: the native apps' bundled origin (`https://0.0.0.1`, `app://0.0.0.1`) cannot be a relying party, and neither can a server reached by IP address. Identity stores passkeys only with its schema version 3, which also sets key lengths on its other tables.

**Decision.**
- **Browser only.** Registering a passkey needs a cookie session (`403 passkey_browser_only` otherwise); the login page shows "Sign in with a passkey" where the browser can use one for this host. The native apps keep their device tokens. WebAuthn reaches the SPA through `NativeBridge` (`passkeysSupported`, `createPasskey`, `getPasskey`); the MAUI bridge reports them unsupported.
- **Management.** A Settings section "Sign-in & passkeys" (`/settings/sign-in`) right before Devices & pairing: the passkeys with name and date added, add, rename, remove. Endpoints `GET /api/auth/passkeys`, `PATCH`/`DELETE /api/auth/passkeys/{id}` next to the four ceremony endpoints. At most 20 passkeys.
- **Fresh authentication.** Adding and removing a passkey need one. Signing in with a passkey is a sign-in like the password one (same cookie, lockout and rate limit), not a fresh authentication: sensitive actions still ask for the password.
- **Schema.** The server runs Identity's schema version 3, with migrations for both providers (`Passkeys`). The model states the version 3 tables itself, so design-time and test contexts build the same model as the server.

**Consequences.** Passkeys are optional and add no package. A server reached by IP address, or by a host name that differs from the one a passkey was made for, offers no passkey sign-in. Identity keeps no time of last use, so the list shows the date added only. The migration shortens Identity's external-login and token key columns to 128 and the phone number to 256 characters on PostgreSQL; otomo stores none of them.

---

## D58 — A native app on a remote profile treats a server that needs setup like a refused token
*Status: accepted, 2026-12-16 (the owner's choice for spec 21 NA-07)*

**Context.** A remote server that was reset to an empty database answers `needsSetup` in `/api/meta`. The SPA's session guard (spec 19 §5.2) checks that before anything else and sends every client to `/setup`. In a native app that has paired with the server, setting it up from there would make an owner with a password, but would give the app no session: the app signs in only with a device token (D41), and the reset server no longer knows the app's device. The app would sit on a setup page that cannot lead back into it.

**Decision.**
- In a native app whose active profile is a remote one (`Connection.profileId` set and not `local`), `needsSetup` goes to `/connect?reason=unauthorized`, as a refused token does (D41). `/connect` stays put. The profile is kept, so the user can pair again once the server is set up, or remove it.
- The browser, and the desktop app on its own embedded server (`local`), still go to `/setup`.
- `/connect` keeps its text ("The device was signed out on the server, or the server was reset."); no new reason.

**Consequences.** Spec 19 §5.2's order changes for native remote profiles only: the guard checks `needsSetup` together with the profile. Setting up a reset server happens in a browser (or on the server's machine); the app then pairs again with a new code from Settings → Devices & pairing.


---

## D59 — Android: notifications per route, the permission asked on the next return to the foreground, links through `singleTask`, and no badge
*Status: accepted, 2026-12-17 (the owner's choices for spec 21 NA-08 on Android; checked on the emulator, not on a phone)*

**Context.** Spec 21 §6.4 and §6.5 and NA-08 name what Android needs: `NotificationCompat` with a channel, the `POST_NOTIFICATIONS` permission (Android 13+), a `PendingIntent` that carries `otomo://open?route=…`, an intent filter on `MainActivity`, and a badge. Android 13 asks for the notification permission only when an app requests it at runtime. Asking at startup shows the question before the app has given any reason for it. Android has no badge API: launchers draw a dot or a count from the app's active notifications.

**Decision.**
- **Notifications.** One channel, `otomo` ("Notifications", default importance). The tag is `LocalNotificationIds.For(route)`, the same one the Linux head uses, so a new notification for a route replaces the previous one, and one without a route stands alone. A tap starts `MainActivity` through an immutable `PendingIntent` with `ACTION_VIEW` and `otomo://open?route=…`. The route was already checked with `SpaRoute` (D42), so the tap takes the deep-link path below. A notification without a route opens the app.
- **Permission.** The **notification permission gate** decides when to ask. While the permission is missing, the first `notify` records that it is needed and shows nothing; that notification is in the inbox only. The app asks the next time it comes to the foreground unlocked, and records that it asked before it asks. It asks once per install. After a denial, `notify` shows nothing, and every `notify` checks the permission again, so allowing it later in the system settings works.
- **Links.** `MainActivity` is `singleTask` and has an intent filter for `VIEW` with the `otomo` scheme (`DEFAULT`, `BROWSABLE`). `OnCreate` and `OnNewIntent` hand the link to `DeepLinkRouter`, which holds it until the page is loaded and the app is unlocked (D43). `OnCreate` skips it when the activity is restored or started from the recent apps, so an old link does not open again.
- **Badge.** `NoAppBadge`. `setBadgeCount` does nothing on Android; launchers show what the notifications imply.
- **File picker.** Essentials' `FilePicker` with the accept list mapped to MIME types (`image/*`, `.pdf` → `application/pdf`). The system picker greys out everything else. Cancel gives an empty list.

**Consequences.** The first notification after install is never shown as a notification. Android 12 and older need no runtime permission, and the gate passes at once. `singleTask` keeps one app instance for links and notification taps; the system file picker and share sheet run in their own tasks and return to it. The first runs on the emulator (spec 21 §9.1) found three faults in `HybridWebViewHost` and `MainPage`, and fixed them; they are not part of this decision.

---

## D60 — Server images in native apps load as `blob:` URLs, open in an in-app preview, and files download through `share`
*Status: accepted, 2026-12-17 (the owner's choice for spec 21 §11; checked in the Android app and in component tests)*

**Context.** D38 left images, media and frames from the server open in native apps. A native app authenticates with a bearer token (D41), which an `<img src>` cannot send, and its bundled origin has no cookie for the server. Chat attachments and tool-call screenshots used server URLs, so they did not load in the apps. Links to files (`<a href … target=_blank>`) fail the same way, and a native app has no browser tab to open them in. The spec 22 policy already allows `img-src 'self' data: blob:` and `media-src 'self' blob:`. Artifact images, sandbox file previews and browser screenshots already load as object URLs. HTML artifacts use `srcdoc` when the connection has a token.

**Decision.**
- **Images.** A component `ServerImage` shows server images. In the browser nothing changes: a lazy `<img src>` and a link to a new tab. With a token, it fetches the image with `Authorization: Bearer` (`credentials: 'omit'`) into an object URL, and revokes that URL when the component goes away. A click opens an in-app dialog with the larger image. A failed load shows "Image not available". Chat attachments and tool-call screenshots use it.
- **Downloads.** With a token, a non-image attachment is a button that calls `NativeBridge.share({ fileId })` (D42): the native side downloads the file and offers it through the share sheet or a save dialog. A failure shows a toast. In the browser it stays a download link.
- **Policy.** No change. The bundled SPA keeps spec 22's `img-src`, `media-src` and `frame-src`. A server URL in an `<img>` stays blocked in the apps.

**Consequences.** In the apps an image loads when its message renders, not lazily, and stays in memory as a blob while it is shown. The SPA loads no image, media or frame from the server by URL in a native app any more, which closes D38's open point. The browser keeps its behaviour, including a cookie session's links.

---

## D61 — macOS: the server inside `Contents/MonoBundle`, a zip made with `ditto`, signed inside out, and MAUI Essentials from maui-labs
*Status: accepted, 2026-12-17 (the owner's choices for spec 21 NA-06 and NA-10; checked in CI on a macOS runner, spec 21 §9.1; not yet run on a Mac by a person)*

**Context.** D40 bundles the self-contained server in `server/<rid>/` next to a desktop app, where `EmbeddedServerLocator` looks (`AppContext.BaseDirectory`). On macOS that is `Contents/MonoBundle` inside the `.app`, while Apple documents `Contents/MacOS` and `Contents/Helpers` for nested executables; NA-06 left the place open. Spec 21 §6.7 names "`.app` in a zip/dmg", ad-hoc signed by default, Developer ID signing and notarization when the secrets of D46 exist. The AppKit backend has no MAUI Essentials of its own, so the shared adapters (`Preferences`, `SecureStorage`, `Launcher`, `Share`, `FilePicker`) had nothing behind them on macOS.

**Decision.**
- **Place.** The server is in `otomo.app/Contents/MonoBundle/server/<rid>/` (`osx-arm64`, `osx-x64`): `BundleServer.targets` puts it there for a macOS head (the SDK's `AppBundleDir`), and the locator needs no change. .NET for macOS keeps the app's own managed and native code in the same folder.
- **Signing inside out.** `scripts/package-macos.sh` signs every Mach-O file in the bundle, deepest first (the server's executable and `.dylib`s included), then the bundle, and checks it with `codesign --verify --deep --strict`. Without the Apple secrets: ad-hoc (`--sign -`). With the six `APPLE_*` secrets of D46 other than `APPLE_IOS_PROFILE_BASE64`: the Developer ID Application identity of `APPLE_TEAM_ID` from a temporary keychain, the hardened runtime with a secure timestamp and the entitlements .NET needs (`allow-jit`, `allow-unsigned-executable-memory`, `disable-library-validation`), then notarization with the App Store Connect API key (`notarytool --wait`) and stapling. Some set: the script stops.
- **Format.** A zip of `otomo.app` made with `ditto` (signatures and modes kept), no dmg and no installer package: `otomo-<version>-macos-<arch>.zip` when signed and notarized, `otomo-<version>-macos-<arch>-adhoc.zip` when ad-hoc signed, as Android names its debug-key APK (D46).
- **Essentials.** The macOS head references `Microsoft.Maui.Platforms.MacOS.Essentials` (the maui-labs release of the backend) and calls `AddMacOSEssentials()`, so the shared Essentials adapters work there as on Windows.
- **Lifecycle.** Closing the window quits the app; Quit, `SIGTERM` and `SIGINT` go through `applicationShouldTerminate:`, which answers "later" until `EmbeddedServerManager.QuitAsync` has stopped the server (spec 21 §5.4).

**Consequences.** The ad-hoc zip opens only after the user allows it (Gatekeeper; `docs/guides/installing-apps.md`), and an app moved out of quarantine keeps working. Every Mach-O file of the server is re-signed by otomo's identity, so library validation passes for the files otomo ships. The `.app` is about the size of the Linux publish folder (the server dominates). The x64 package is made the same way but no CI job builds it.

---

## D62 — Windows: one instance, `otomo://` written to HKCU by the zip at every start, an MSIX shipped unsigned too
*Status: accepted, 2026-12-17 (the owner's choices for spec 21 NA-08 and NA-10; the native job's Windows row builds and checks it, spec 21 §9.1 has its state; not yet run on a PC by a person)*

**Context.** Spec 21 §6.7 ships the Windows app as an MSIX (sideload) and a zip. §6.5 registers `otomo://` by "Windows protocol activation", which only a package has: the unpackaged zip has no manifest, so NA-08 left open how it gets links, and how a link reaches a window that is already open. D46 names `WINDOWS_CERT_BASE64` and `WINDOWS_CERT_PASSWORD`, and its consequences note that without them the MSIX cannot be installed normally. The Windows head had no embedded server yet (NA-05 ran on Linux).

**Decision.**
- **Registration (zip).** The unpackaged app writes `HKCU\Software\Classes\otomo` at every start: `URL:otomo`, `URL Protocol`, its own executable as the icon and `"<exe>" "%1"` as the open command. The copy started last handles links; nothing needs an installer or an administrator, and removing the folder leaves only that key. The MSIX build (`OTOMO_MSIX`) declares the protocol in its manifest and never writes the key.
- **One instance.** `Platforms/Windows/Program.cs` replaces the XAML entry point. Before any window exists, `AppInstance.FindOrRegisterForKey("io.otomo.app")` decides: a later start, with or without a link, gives the foreground to the running process, redirects its activation there (`RedirectActivationToAsync`) and exits. The running app brings its window forward and hands the link (protocol activation, or the argument of a launch) to `DeepLinkRouter`, which checks it as every link (D16, D42). Packaged and unpackaged starts go the same way.
- **Embedded server.** The head registers it with `%LOCALAPPDATA%\otomo` (the variable when set, else the known folder) and quits it after the XAML application has ended, as the Linux head does after its main loop.
- **MSIX.** Built with `-p:WindowsPackageType=MSIX`, self-contained (.NET and the Windows App SDK inside), with the zip's server as content in `server\<rid>\` (`OtomoMsixServerDir`). Its version is `M.m.p.s`: D46's numbers with the stage (99 for a release, `n` for a prerelease) as the fourth part, since MSIX allows at most 65535 there and the version code would not fit. With both `WINDOWS_CERT_*` secrets the publisher is the certificate's subject and `signtool` signs it: `otomo-<version>-windows-<arch>.msix`. Without them it is still built and attached, with the publisher `CN=otomo, OID.2.25.311729368913984317654407730594956997722=1` that Windows requires for unsigned packages: `otomo-<version>-windows-<arch>-unsigned.msix`, meant to be installed with `Add-AppxPackage -AllowUnsigned` (not yet tried). One secret alone stops the build. The zip, `otomo-<version>-windows-<arch>.zip` with one top folder, always ships.

**Consequences.** Two unpackaged copies take turns owning `otomo://`; the one last started wins until another starts. Inside the MSIX, Windows redirects writes to `%LOCALAPPDATA%` into the package's own folder, so a packaged and an unpackaged app keep separate data, and uninstalling the package removes its data. An unsigned MSIX and the zip show SmartScreen warnings (`docs/guides/installing-apps.md`). The badge needs package identity (NA-08), so only the MSIX can have one.

---

## D63 — Agents are the navigation: the rail and the room replace the feature sidebar and the agent grid
*Status: accepted, 2026-12-17*

**Context.** The UI is organized around features: a sidebar of Overview, Inbox, Agents, Artifacts, Jobs, Knowledge, Skills, Usage and Logs (spec 19 §6.2), and an overview dashboard whose agent grid is one widget among ten (spec 20). The agents are what the app is for, but they are one item in a list and a tile on a dashboard. The owner wants the agents to be the main thing in the UI, without large changes to what the backend does.

**Decision.**
- The left column becomes the **rail**: every agent's avatar in the user's order, "New agent", then Inbox, Library and Settings. Agents are no longer pinned; all non-archived agents are in the rail. On phones the bottom tabs are Room, Inbox, Library, Settings, with an agent switcher in the agent space.
- The home page becomes the **room**: agents grouped by what they need from the user (Needs you, Working, Around, Resting), with a crew composer. The spec 20 widget board stays below it; the `agentGrid` widget is retired.
- An agent's pages become its **agent space** with the tabs Chat, Profile (new), Computer, Activity (new, runs, logs and usage of the agent), Settings.
- Feature pages move behind one **Library** page. Their routes do not change, and every page that exists is reachable in at most two clicks.
- The `layout` preference moves to version 2 (rail, room, board). The server upgrades v1 documents on read. A v1 write from an older native app is merged into the stored v2 document and replaces only the widgets, so it cannot erase the rail order.

**Consequences.** Spec 19 §6.2 (sidebar, bottom tabs) and spec 20's sidebar customization and `agentGrid` widget are superseded by spec 23. The `update_layout` tool describes v2. Lists of work (artifacts, jobs, runs, usage, logs) gain an agent filter in the UI. Artifacts, jobs, runs and logs already filter by agent; `GET /api/usage` gains `?agentId=`. The full agent list (archived agents, import) moves behind the Library's Agents tile.

---

## D64 — Living avatars from a vendored avatomo, with stable faces, a live budget and a motion preference
*Status: accepted, 2026-12-17*

**Context.** Agents need an identity that is recognizable at a glance and can show their state. The owner built avatomo, a dependency-free MIT library of reproducible, animated SVG avatars that follow the cursor and show moods and reactions. It is not published to npm, and CI has no access to the owner's machine. The SPA runs under a strict CSP (spec 22 DP-09), in web views on phones, and must stay accessible.

**Decision.**
- avatomo 0.1.0 is **vendored** byte-identical into `web/src/lib/vendor/avatomo/` with its license (which the avatomo project must add first, with a copyright line) and a script to update it from a path. A typed wrapper imports it for its side effect (`globalThis.Avatomo`). One component, `AgentAvatar`, renders every avatar.
- **Faces are stable.** A snapshot test pins five seeds' static SVGs. An avatomo update that changes a face needs a new decision entry, because a changed face is a changed identity.
- **Cost.** Avatars smaller than 40 px and avatars in lists are static: `<img>` elements with avatomo's `toDataURI`, cached. Each is its own SVG document, so repeated faces never share gradient IDs. At most 40 living avatars per page; past that, static. avatomo's shared loop and off-screen skipping stay.
- **Motion preference** `appearance.avatarMotion`: `auto` (lively with a fine pointer, calm with a coarse one), `lively`, `calm` (no cursor following, no dozing, smaller reactions), `still` (static everywhere). `prefers-reduced-motion` caps it at calm.
- **Accessibility.** Avatars are decorative (`aria-hidden`) unless labelled; status is always in text too; agent colors never color text.
- Avatars need no `{@html}`: living ones are built by avatomo in their own element, static ones are `data:` images (`img-src data:` is already allowed). Seeds are validated on the server and in the SPA.

**Consequences.** avatomo's style writes (CSSOM and one `<style>` element) fit the SPA's existing `style-src 'unsafe-inline'`; nothing needs `'unsafe-eval'`. The third-party license list includes vendored files. Publishing avatomo to npm later replaces the vendored copy without changing the component.

---

## D65 — The avatar seed is the agent's visual identity; it defaults to the agent's ID, emoji leaves the UI and color follows the avatar
*Status: accepted, 2026-12-17*

**Context.** `AgentAppearanceJson` has `Emoji`, `Color` and an unused `AvatarBlobHash` (spec 02 §4.3). An avatomo face comes from a seed. Deriving the seed from the name or slug would change the face on every rename; adding a column with a data migration for existing agents is more work than the default needs.

**Decision.** `AgentAppearanceJson` gains `AvatarSeed` (`^[A-Za-z0-9._-]{1,64}$`). When null, the seed is the agent's ID in `N` format, filled in by the server in every DTO, so existing agents get a stable face without a migration. New agents get a random seed or their template's. `Emoji` stays in the schema and in packages but is no longer shown or edited. The SPA saves `Color` as the avatar's base color whenever it saves a seed. Agent packages carry `avatarSeed`; built-in templates have fixed seeds.

**Consequences.** Two agents can share a face (an imported package keeps its seed); the avatar picker lets the user change it. Places that cannot draw an avatar use `Color`.

---

## D66 — Mentions address agents: user messages only, guest turns in guest threads, the host answers after its guests only when mentioned
*Status: accepted, 2026-12-17*

**Context.** The owner wants agents to know about each other and wants to bring other agents into a chat by mentioning them. Today `@slug` in the composer only inserts text (spec 19 §6.3); delegation (spec 17) lets an agent hand work to another when its settings allow it; spec 17 §11 lists group chats with mentions as later work. A mention must not become a way for untrusted text to start agents, must not bypass the guest's own approvals, and must be safe to rerun after a crash.

**Decision.**
- Only `user.message` submissions written by the user and sent with `parseMentions: true` (by the new SPA's composers) are parsed. Job prompts, webhooks, delegation prompts, `send_message`, retries and agent output never mention anyone, and older clients keep today's behavior.
- The addressed agents are the valid mentions; with none, the host. Mentioned agents other than the host are **guests**. A guest must be enabled, not archived and native, with no active run in its guest thread; at most 5 guests per message. Threads of external CLI agents take no guests.
- Each guest answers in its own **guest thread** (`ThreadOrigin.Mention`, one per host thread and guest, reused), with its own configuration and approval policy. It gets the user's message as its `user.message` and a fenced excerpt of the host conversation as a separate `mention.context` entry, which retries and the auto-approver never treat as the user's words. Its final answer is posted into the host thread as a `guest.message`. A guest run is the user's request, not a delegation: `RunOrigin.Mention`, no `ParentRunId`.
- One durable **mention task** (`otomo.mention`) per message follows the job run's pattern (D26, D27): guest prompts are queued submissions with the task as `ParentTaskId`, it wakes on `durable.child` or `otomo.run.ended`, reads each turn's status from the `Run` row, and uses request IDs of at most 50 characters. When the host was mentioned too, the router creates the host's run at once as a deferred `Queued` run, and the task starts it after all guests have ended. When the host is not mentioned, the message does not steer, queue or start a host run, and active host runs do not see it. The task's abort handler closes every unfinished guest turn.
- The host sees guest answers as `<agent_message>` data blocks (D16), and messages not addressed to it with a `[To @…]` prefix.

**Consequences.** New entry types `guest.turn`, `guest.message` and `mention.context`, the `thread_guests` table, `RunOrigin.Mention`, `NotificationKind.GuestReplied`, the submission types `mention.prompt` and `host.resume`, and `POST /api/threads/{id}/stop`, which stops the host and its guests together. Deleting a thread with an active mention task is refused. Agents mentioning agents, hostless group threads and external CLI guests remain later work.

---

## D67 — Agents know their colleagues by name and description
*Status: accepted, 2026-12-18*

**Context.** For mentions and delegation to work well, an agent should know which other agents exist and what they do, so it can suggest the right colleague or delegate to it. Today only the delegation tools' descriptions list agents, and only when delegation is on.

**Decision.** `AgentConfig.Colleagues.Enabled` (default true) adds a "Colleagues" section to the system prompt after the skills index: up to 30 other agents that can be mentioned (enabled, not archived, native), ordered by slug, as `@slug — name: description` (description cut at 200 characters), and one sentence saying whether the agent may delegate to them or should suggest that the user mention them. It is left out when there are no other agents. It holds no configuration. It is not a permission setting, so an agent may change it on itself.

**Consequences.** The system prompt's stable prefix changes when agents are added, renamed or described differently, which costs a prompt-cache miss once per change. The section gives no ability to contact anyone; delegation still needs its own settings.

---

## D68 — Desktop apps update themselves with Velopack from GitHub Releases, one feed per runtime ID, and one button
*Status: accepted, 2026-12-18 (spec 24)*

**Context.** Spec 21 §11 left auto-update for desktop apps open, naming Velopack. Each desktop package (D45, D61, D62) is a plain file the user replaces by hand, and the embedded server inside it migrates the data forward only. Velopack ships a library (`UpdateManager`) and a packer (`vpk`): on Linux it builds the AppImage itself and swaps the file in place, on Windows it installs to `%LOCALAPPDATA%` with a portable zip of the same layout, and on macOS it packs and signs the `.app` and runs only on a Mac. Velopack documents macOS only with a Developer ID. The MSIX is updated by Windows, and the mobile apps by their stores.

**Decision.**
- **Velopack 1.2.161** for the Linux AppImage, the Windows installer and portable zip, and the Developer-ID-signed macOS zip. The MSIX, the ad-hoc macOS zip, the mobile apps and development builds do not update themselves; the app says so and links the releases page (spec 24 §6.1).
- **Feeds.** One Velopack channel per runtime ID (`linux-x64`, `linux-arm64`, `win-x64`, `osx-arm64`), uploaded as `releases.<rid>.json` and `io.otomo.app-<version>-<rid>-full.nupkg` to the same GitHub Release as the packages. Updates are read anonymously with `GithubSource` from `OtomoUpdateRepository` (default `https://github.com/nor0x/otomo`; `none` disables). Prerelease builds see prereleases; releases see releases. `OTOMO_UPDATE_URL` replaces the source with a URL or folder, for the update test and mirrors. No deltas yet.
- **One button.** With "Check for and download updates automatically" on (the default), the app checks a minute after start and then every 6 hours, and downloads what it finds. "Restart to update" (Settings → This device, and a banner in the shell) stops the embedded server, a kept one included, hands the package to Velopack's updater and quits through the head's normal path; the updater swaps the files and starts the new version. With the setting off the app contacts nothing until the user checks.
- **Packaging.** `vpk` is a local dotnet tool (`.config/dotnet-tools.json`). Linux: `scripts/package-linux.sh` builds its AppDir as before but with the app in `usr/bin` (Velopack's locator needs it), then `vpk pack` makes the AppImage with its own pinned runtime and the system `mksquashfs`, replacing appimagetool (D45's tool pins). Windows: `vpk pack` on the Windows runner, signed through `--signTemplate` with `signtool` when the certificate exists. macOS: `vpk pack --signDisableDeep` after D61's inside-out signing, notarized through a notarytool keychain profile made from the API key.

**Consequences.** Every desktop `Main` calls `VelopackApp.Build().Run()` first. The AppImage layout changes (`usr/bin` instead of `usr/lib/otomo`) and its runtime comes with `vpk`, not from D45's pins. The Windows zip has Velopack's portable layout (`Update.exe`, a starter `Otomo.App.exe` and the app in `current\`) inside its one top folder (D62), and a Setup.exe ships beside it. The updater on Linux runs `mv` from `PATH` (then `pkexec`), which every desktop has. The ad-hoc macOS zip stays without updates until ad-hoc signing through `vpk` is shown to work. Each update downloads the full package (about the size of the download). The GitHub API allows 60 anonymous requests an hour per address, plenty for a check every 6 hours.

---

## D69 — Servers do not update themselves: the owner gets a notice; clients check API compatibility
*Status: accepted, 2026-12-18 (spec 25)*

**Context.** Desktop apps update themselves (D68), but a server in server mode is updated by hand: `docker compose pull && docker compose up -d`, or replacing the program folder of the server archive. Nobody learns that a release exists. Migrations only go forward, so an update without a backup cannot be undone. A container that could pull and restart itself would need the Docker socket for that, and would update at a time nobody chose. `GET /api/meta` has carried `apiVersion` and `minClientApiVersion` since spec 03, but no client compares them, and the native apps now change version independently of the servers they pair with. A browser tab that was open during an update keeps the old SPA until a navigation fails.

**Decision.**
- **No self-update for servers.** The server looks for newer releases (anonymously on GitHub, a minute after start and every 6 hours; `Otomo:Updates:Check=false` turns it off) and tells the owner in Settings → About and a banner. The notice says how to update this deployment (container or archive) and to make a backup first. Embedded servers are left to the desktop app.
- **API compatibility in the client.** The SPA carries `CLIENT_API_VERSION` (equal to the server's `ApiVersion` of the same commit) and `MIN_SERVER_API_VERSION`. When the server's `minClientApiVersion` is higher than the first, or its `apiVersion` is lower than the second, every route leads to `/incompatible`, which says which side to update.
- **New builds in open tabs.** The SPA polls SvelteKit's `_app/version.json` every 15 minutes besides its checks on focus, shows "Reload" when the build changed, and makes the next navigation a full page load.

**Consequences.** The server makes one outgoing request nobody configured, documented in `docs/security.md`. Releases must keep their `v<SemVer>` tags (D51). Raising `ApiVersion` raises `CLIENT_API_VERSION` in the same commit (a test checks it); raising `MinClientApiVersion` locks out older apps and pages, so it is reserved for changes that would break them.

---

## D70 — Home designs: sanitized templates in the page, scripts only in sandboxed frames, and nothing that acts for the user
*Status: accepted, 2026-12-18 (spec 26)*

**Context.** Spec 26 lets users and agents shape the home page with any content, arrangement and look, and share the result. Designs come from the internet or from agents that may have read hostile content (D16). The home page shows approvals and runs inside the app's origin, where a script could use the session to do anything the user can.

**Decision.**
- **Templates** are Liquid with HTML-escaped output, rendered in the page and sanitized against one allow-list on the server (to report) and in the browser (to protect). No scripts, event handlers, forms or frames; Liquid only in text and attribute values; links leave the app only after a host dialog.
- **CSS** is parsed and re-serialized by the server, scoped to the home surface, and limited to the pack's own assets. The surface contains its painting (`contain: paint`, `isolation`), so a design cannot draw over the rail or dialogs. Only a theme's tokens may apply app-wide, after contrast checks.
- **Scripts** run only in script blocks: frames with `sandbox="allow-scripts"`, an opaque origin and a CSP without network. They see only the data scopes their manifest declares and ask for intents through a message protocol.
- **No intent acts for the user.** Designs can navigate, prefill the composer and open links after a dialog. They cannot send messages, answer approvals, start jobs or change data. With a custom theme CSS or a template, approval buttons on the home page open the unthemed approval dialog outside the surface.
- **The rail, the phone tabs and the connection indicator always show** (except in kiosk mode, which only the user starts), and safe mode is always reachable.

**Consequences.** Some designs are harder to build than with free scripts in the page: a fully interactive world (a pixel-RPG map) is one large script block. One more click to approve from a themed home page. The allow-list and the protocol are versioned by `homeApi`, so packs can say what they need. "Nothing acts for the user" may be lifted later, for example by acting intents that need a one-time approval in a host dialog (spec 26 §11); that would be a new decision.

---

## D71 — Agents write home drafts without approval; anything the user will see or install asks
*Status: accepted, 2026-12-18 (spec 26)*

**Context.** Spec 17 gates every workspace-control call by an agent with an approval (D16). Designing a home page takes many write–validate–fix rounds; an approval for each would make the feature unusable, while the result is only content that the sanitizing of D70 already constrains.

**Decision.** For agents with `WorkspaceControl.Enabled`: `get_home`, `read_home_files` and `validate_home_files` need no approval; `write_home_files`, `edit_home_file` and `upload_home_asset` need none while no changed file belongs to the user's active designs or their themes. Writing to an active design or its theme, `set_home_design` and `install_home_pack` always ask, with a rendered before/after preview (D34, kind `homeDesign`) or the import preview. Every write is a pack version with the agent as author and can be restored. Agents cannot write built-in or installed packs, delete packs, apply app-wide themes or start kiosk mode.

**Consequences.** This is the first workspace-control write without approval; it is limited to the local pack, which the user sees only by opening a preview or the editor. A misbehaving agent can fill the local pack within its size limits; versions and retention bound that.

---

## D72 — Packs are the format for sharing home customization: a zip with a manifest, installed read-only, shared by file, URL or gallery index
*Status: accepted, 2026-12-18 (spec 26)*

**Context.** Users should be able to share designs, themes and blocks the way herdr's gallery shares layouts and mods, and agents should be able to install one from a link. A format without a schema makes installs guesswork.

**Decision.** A **pack** (`otomo.pack/v1`) is a zip with `pack.json` (key `<author>/<name>`, SemVer version, `homeApi`, items, dependencies), themes, designs, script blocks, assets (images and `woff2` only) and previews. Installed packs are read-only and updated by installing a newer version from their kept source; changes go to the local pack by cloning. Packs install from a zip, an `https` URL or a GitHub repository (latest release asset, else the default branch), always after a preview that lists what script blocks can see and ask for. Galleries are JSON indexes (`otomo.gallery/v1`) configured per server; otomo ships none and proxies their preview images. Packs travel in the workspace package.

**Consequences.** A community gallery can be a Git repository with an index and CI that validates packs. Cross-pack dependencies are resolved only among installed packs; otomo does not install them on its own.

---

## D73 — The native apps load untrusted frames from their own frame route
*Status: accepted, 2026-12-19 (the owner's choice for spec 26 HD-08; checked on Linux, the other web views not yet)*

**Context.** Untrusted active content runs in `<iframe sandbox="allow-scripts">` (D16): script blocks of home designs (spec 26 §5.6, D70) and HTML artifacts (spec 14 §8). The browser loads such a frame from the server with the session cookie. A native app holds a bearer token a frame cannot send (D41), so the SPA fetched the document and showed it as `srcdoc`. An `about:srcdoc` frame inherits the policy of the page that made it, and the bundled SPA's `script-src` is `'self'` plus hashes, never `'unsafe-inline'` (D38). In the Linux app WebKitGTK refused every inline script of a script block, so the block never started; HTML artifacts with scripts fail the same way, and their relative files did not load either. The other choice was a short-lived signed URL from the server, loaded directly from the server, with the active server added to the apps' `frame-src`.

**Decision.**
- Each native web host answers `<bundled origin>/_frame/<server path>` itself (`NativeFrames` in Otomo.App.Shared): it fetches the path from the active server with the bearer token (no redirects, no cookies, at most 32 MB) and answers with the content.
- Only two kinds of path are served, without a query: `/api/home/blocks/{packId}/{version}/{name}/frame` and `/api/artifacts/{id}/versions/{n}/files/{path}`. Paths with `..`, a backslash or an escaped `.`, `/` or `\` are refused.
- Every answer's `Content-Security-Policy` starts with `sandbox allow-scripts`, followed by the server's own policies, and it has `X-Content-Type-Options: nosniff`. The content therefore runs in an opaque origin even when a frame lacks the attribute or a page opens the URL. The bridge script does nothing on `/_frame/` paths, as it already does in frames.
- The SPA loads these frames with `src` from `frameUrl()`: in the browser that is the server's URL, and in the native apps (a token, and the server on another origin) it is `/_frame/<path>`. Neither script blocks nor artifacts use `srcdoc` any more.
- Linux (`WebKit.URISchemeRequest`) and macOS (`WKURLSchemeHandler`, which skips tasks WebKit stopped) answer once the fetch is done. `HybridWebView` (Android, Windows, iOS) needs the status and headers at once. It answers `200` with the type the path implies and `sandbox allow-scripts`, and the body follows; a refusal comes as a short text.
- The SPA's policy does not change: `frame-src 'self'` already allows the bundled origin.

**Consequences.** Script blocks and HTML artifacts with scripts work in the apps, and so do an artifact's relative files, which load through the same route. The token stays in the native host and never reaches a frame. A host must keep the allow-list narrow: anything served under `/_frame/` is untrusted. On the `HybridWebView` platforms a refused frame shows its text with status `200`.

---

## D74 — avatomo lives in the repository and the app uses it directly; the vendored copy goes
*Status: accepted, 2026-12-19 (the owner's choice; replaces the vendoring of D64)*

**Context.** D64 vendored avatomo because it lived only on the owner's machine, unpublished, where CI could not reach it. Its playground and the otomo logo explorations lived there too, out of sight of everyone working on otomo, and the vendored copy had fallen behind (it lacked avatomo's looks: flat, mono and outline).

**Decision.**
- avatomo's source, its types (`avatomo.d.ts`), playground (`index.html`) and logo explorations (`brand/`) live in `avatomo/` at the repository root, as their own small project with its own `package.json` and `readme.md`. It is not part of the .NET solution or the web package.
- The web UI imports `avatomo/avatomo.js` directly, still only through `lib/avatars/avatomo.ts`. `web/src/lib/vendor/avatomo/` and `scripts/vendor-avatomo.sh` are removed. The dev server allows `../avatomo`; the server image's build copies `avatomo/avatomo.js` beside `web/`.
- The rest of D64 stands: faces are stable, and the five-seed snapshot (`lib/avatars/avatomo.spec.ts`) guards them. A change to `avatomo/` that changes a face needs a new decision entry. This change moved the five hashes once: the newer avatomo wraps the body in a group and gives the edge layer `stroke="none"`, and its static IDs hash the look options too. Across 300 seeds and every mood the drawings are otherwise identical, so no face changed.

**Consequences.** A change to avatomo reaches the app in the same commit and is reviewed with it; there is no copy to keep in step. avatomo is still listed in the third-party license list (ecosystem `vendored`, pointing at `avatomo/`). Publishing avatomo to npm later would change only the import in `avatomo.ts`.

---

## D75 — Generative UI is OpenUI Lang, rendered in the page with otomo's own Svelte components
*Status: accepted, 2026-12-19 (spec 27)*

**Context.** Agents need small structured, interactive UIs in answers, questions and artifacts. HTML artifacts (spec 14) can do anything, but run in sandboxed frames, look unlike the app, cannot stream usefully and cost many tokens. JSON UI trees (A2UI, json-render) are verbose and do not render well while streaming. OpenUI Lang (thesysdev/openui, MIT) is a compact, line-oriented language built for streaming, with a written specification, conformance fixtures, a framework-free core (`@openuidev/lang-core`) and Svelte 5 bindings (`@openuidev/svelte-lang`). Its programs only name components the host defines; the language has no statements that run code.

**Decision.**
- OpenUI Lang 1.x is otomo's format for generated UI: `openui` fenced blocks in assistant messages, the `ui` of `ask_user`, and the `openui` output kind for artifacts.
- The SPA renders programs **in the page** with `@openuidev/svelte-lang` and otomo's own component library on `components/ui` and the app's tokens. OpenUI's React packages, chat shell and CDN bundle are not used.
- Programs are data: no component renders raw HTML except through the chat's sanitizing `Markdown` component, and `openui-js` blocks are never run.
- The library (`otomo`, version 1) only grows compatibly within a version: new components, functions, actions, query tools, enum values and trailing optional arguments. Anything else needs a new library version, and old versions stay renderable.

**Consequences.** Generated UIs look native, follow themes, stream, and work in the native apps without a frame route. otomo depends on an outside language specification and two npm packages, pinned exactly and with their install telemetry turned off. Programs cannot do what the library does not offer; HTML artifacts stay for free-form pages.

---

## D76 — The server parses and validates OpenUI Lang with its own C# parser, checked against the upstream fixtures; the prompt is generated at build time
*Status: accepted, 2026-12-19 (spec 27)*

**Context.** Runs happen without a browser, so the server must check programs itself: to give the model feedback, to refuse invalid artifacts and questions. OpenUI's parser and its prompt generator are TypeScript; there is no .NET implementation. Running lang-core in a JavaScript engine inside the server (Jint, Node) was the alternative: exact, but it adds an engine or a process to every validation.

**Decision.**
- `Otomo.OpenUi` is a C# parser and validator for OpenUI Lang 1.x: parse, library checks and otomo's limits, never evaluation or queries.
- It is held to the upstream `spec/fixtures/1.0` cases (vendored with their source commit), and a cross-check test runs the same programs through lang-core and the C# parser and fails on any disagreement.
- The library's `LibrarySpec` and the system-prompt section are generated from the SPA's library definition at build time with lang-core, checked in as embedded resources, and verified in CI (`gen:openui -- --check`).

**Consequences.** No JavaScript at run time on the server. A new OpenUI Lang version means updating the fixtures and the parser; the cross-check makes drift visible. Library changes always go through the generator, so the prompt cannot fall behind the renderer.

---

## D77 — Generated UIs read but never act; a click that talks to the agent is a marked UI action
*Status: accepted, 2026-12-19 (spec 27)*

**Context.** OpenUI programs can bind to tools (`Query`, `Mutation`, an MCP client as tool provider) and send messages on a click (`@ToAssistant`). A program is written by a model that may have read hostile content (D16). A mutation would let a UI change data behind a label the model chose; a message sent on a click would carry the user's authority with text the model wrote.

**Decision.**
- Programs get otomo's own tool provider with **read-only** query tools only: the home data scopes of spec 26 and an artifact's own data files. No `Mutation`, no MCP client, no agent tools.
- `@ToAssistant` sends a user message only on a click, visible in the transcript and marked with `UiAction` (label, form state, context). The context builder wraps it as `<ui_action>`: the user chose the control and typed the values; the message text is the agent's own and is not a new instruction. Approval policies apply as always. During a run it is queued, never steered.
- In a question UI, `@ToAssistant` answers the question through the authenticated answer endpoint. On the home page it only prefills the composer (D70). Links, navigation and copying go through the host dialogs of spec 26.

**Consequences.** UIs can show live data and collect input, but every change still happens through the agent's tools and approvals. Mutations, MCP queries and acting buttons need a new decision with a consent design (spec 27 §11).

---

## D78 — The first releases ship without the mobile apps
*Status: accepted, 2026-12-20 (the owner's choice for the first release, spec 22 DP-06)*

**Context.** `release.yml` builds the Android APK (and the AAB with the release keystore) in every release (DP-06, D46). The mobile apps have never been checked on a phone (spec 21 NA-07 to NA-09 are open there), there is no `release` environment with the Android keystore, so a release would carry only a debug-key APK that a later release-signed build cannot replace, and the intended channels are TestFlight and a Google Play testing track, which need store accounts, signing and upload steps that do not exist yet. iOS is not built at all.

**Decision.**
- The release workflow's Android job runs only when the repository variable `RELEASE_ANDROID` is `true`. Unset, the job is skipped, the release goes on without it, and the release notes name only the AppImage under the apps and list Android with the packages not built yet (`scripts/release.sh notes` looks for an APK among the assets).
- The mobile apps come back in a later version together with store distribution: TestFlight for iOS and a Google Play testing track for Android, each with its own decision on signing secrets and upload (D46's Apple secrets are for Developer ID, not App Store distribution).
- `scripts/release.sh dry-run` still builds the debug-key APK locally unless `--skip-android`; the packaging scripts and the CI's native job are unchanged.

**Consequences.** The first releases have no Android download; `docs/guides/installing-apps.md` says so. Nobody installs a debug-key APK from a release that the first store build could not update. Turning Android back on is setting the variable (with the `release` environment and its keystore secrets of D46) and changing this decision's consequences for the notes and the guide.


---

## D79 — External CLI agents drive the sandbox browser through otomo's MCP server
*Status: accepted, 2026-12-20 (the owner's choice, spec 08 EH-11)*

**Context.** Spec 08 left "otomo-side tool execution for these agents" out of scope: the CLI runs its own tools. The browser tools of spec 10 are runtime tools, so only native agents had them. An external CLI agent with the browser turned on could not use it, and the agent editor still offered the setting. A browser the CLI starts itself (for example a Playwright MCP server in the sandbox) would bypass the driver lease and takeover (D17), the live view, and the approval keys and block lists of spec 10 (D23). `publish_artifact` already runs on the server for these agents through otomo's MCP server.

**Decision.**
- otomo's MCP server offers the twelve browser tools of spec 10 §5.2, under the same names and schemas, to an agent identity whose current config has `browser.mode` other than `Off`, when the server has a sandbox provider. They run the same tool code as native calls: the agent's lease per call, the browser started in the agent's mode, the same results.
- The approval gate sees each call with the tool's own descriptor: its risk, its approval key (the URL host of navigate, tabs and download, the first path of upload) and `browser_evaluate`'s `AlwaysAsk` default. An "ask" needs one of the agent's active runs, like every agent MCP call (spec 13 §6.5).
- `browser_screenshot` returns an MCP image block (the PNG) next to its text line; the file is stored as a `FileObject` as for native calls.
- Tools of otomo's own MCP server are approved by that server, under their own names. Claude Code is started with `--allowedTools mcp__otomo` in the `default` (Ask otomo) and `acceptEdits` modes, so its permission prompts do not ask a second time for `cli.mcp__otomo__*`, and otomo's tools are not refused in `acceptEdits` mode, where Claude Code has nobody to ask.
- The preamble appended to the CLI's instructions names the browser tools when the browser is on.

**Consequences.** The same browser, approval rules, block lists and live view apply whichever harness an agent uses. An approval rule for a browser tool is written as for native agents (`browser_navigate(*.github.com)`), not as `cli.mcp__otomo__browser_navigate`. Approval rules on `cli.mcp__otomo__*` no longer have any effect. The CLI's tool cards show the calls under the CLI's names (`cli.mcp__otomo__browser_navigate`); screenshots are not shown as images on those cards yet.

---

## D80 — CLI accounts: one sign-in per vendor account, on its own volume, used by the agents that choose it
*Status: proposed, 2026-12-20 (spec 28; the credential link per CLI follows from CA-01)*

**Context.** D4 keeps subscription credentials on the sandbox volume of the agent that signed in, so every external CLI agent needs its own install, sign-in and terms acknowledgment, and Settings → Model providers knows nothing about the CLIs. Users want to sign in once and have new agents use it. Copying a credential from one sandbox to another, or keeping it on the server to inject it, would make otomo handle the credential, which D4 rules out.

**Decision.**
- A **CLI account** is a workspace entity with its own Docker volume (`otomo-cliacct-<id>`). The user signs in once, in a terminal of the account's own small container (the account sandbox), with the vendor's CLI. The credential is written there by the CLI (or by the account helper `otomo-cli-account` inside the container) and stays on the account volume.
- Agent sandboxes that use the account mount the volume at `/otomo/accounts/<cli>`. The CLI reaches the credential through links or through sandboxd's environment files, which sandboxd fills inside the container for one process. The server never reads, stores, logs or returns the credential; it only learns whether one exists and the non-secret facts the helper prints.
- New external CLI agents use their CLI's default account (`ExternalCliConfig.Auth = Account`). Signing in inside the agent's own sandbox and API keys stay available.
- The terms notice of spec 08 §8 is acknowledged once per account and counts for the agents that use it.
- Offering an account to every sandbox is a per-account opt-in with a warning, because every sandbox that mounts an account can read its credential.

**Consequences.** D4's rule "the credential stays on the sandbox volume" now reads "on a sandbox volume: the agent's or a CLI account's". One sign-in reaches every agent that uses it, so a compromised agent with that account exposes the account for all of them; mounts follow the agent's config and the Claude Code mount is read-only. Changing which accounts a sandbox mounts recreates its container (not its home volume). Account volumes are never in backups. Spec 28 CA-01 checks the intended per-CLI mechanism with real accounts, including concurrent runs across a token refresh, and records the result as a new decision.

---

## D81 — Plan limits come from the CLIs, inside the sandbox
*Status: proposed, 2026-12-20 (spec 28)*

**Context.** Users want to see the 5-hour and weekly limits of their subscriptions in Settings. The vendors' account usage endpoints need the subscription's token, and rate-limit headers are only visible to whatever carries the CLI's traffic. Calling those endpoints from the server, or proxying the sandboxes' traffic, would put the credential in otomo's hands (D4).

**Decision.**
- Limits are read only through the CLIs' own output and interfaces, in containers: Claude Code's `rate_limit_event` lines in stream-JSON during runs, Codex's `rate_limits` in its session log after a run, and on demand the account helper in the account sandbox (Codex: `codex app-server`'s `account/rateLimits/read`; Claude Code: what CA-01 finds, headless `/usage` or a minimal one-turn run).
- A check that uses part of the plan (a minimal Claude Code turn) runs only when the user asks, throttled; free checks may run when the Settings page opens.
- The server keeps one snapshot per account, merged window by window with the newest observation winning, so replayed durable phases change nothing; a passed reset time shows the window as reset.

**Consequences.** Limits can be minutes or hours old; the UI shows when and how each was observed. Nothing in otomo depends on undocumented vendor endpoints; when a CLI changes its output, only the adapter's tolerant parser and the helper change, and unknown windows are shown by their key. API-key accounts show spend only.

---

## D82 — CLI accounts reach the CLIs through a token file for Claude Code and a linked `auth.json` for Codex; both limit checks are free
*Status: accepted, 2026-12-20 (spec 28 CA-01; Claude Code checked live, Codex from its source)*

**Context.** D80 left the per-CLI credential link and D81 the Claude Code limit check to a spike. Sharing a refreshing OAuth login between containers can break when two of them rotate the refresh token at once; a check that spends part of the plan should not run on its own.

**Decision.**
- **Claude Code**: a Subscription account holds the long-lived token of `claude setup-token` in `/otomo/accounts/claude-code/oauth-token` (0600). Agent sandboxes mount the account read-only and get the token as `CLAUDE_CODE_OAUTH_TOKEN` through sandboxd's environment files, for the CLI process only. The token is never refreshed, so any number of sandboxes can use it at once. Its lifetime is taken as one year from the sign-in.
- **Codex**: the account's `CODEX_HOME` is `/otomo/accounts/codex/home`. Agent sandboxes mount it read-write and link `~/.codex/auth.json` to its `auth.json`. Codex follows and keeps the link, locks `auth.json.lock` beside the target, reloads before refreshing and writes rotated tokens only when the file is unchanged, so concurrent sandboxes do not lose the login.
- **Limits**: Claude Code's `claude -p /usage` answers without a model call and Codex's `codex app-server` `account/rateLimits/read` is free; both run automatically, throttled to once a minute per account. The minimal one-turn check D81 allowed for is not used. Runs add Claude Code's `rate_limit_event` (`unifiedWindows`) and the `rate_limits` of Codex's session log.

**Consequences.** Claude Code `/usage` is human-readable text, so its parser is tolerant and only takes the "Current session" and "Current week" lines; a changed wording shows `limits_unavailable` until the parser follows. A real `setup-token` capture and live Codex sign-ins are on spec 28's manual checklist.

---

## D83 — Voice input: the client records, the server transcribes, locally with whisper.cpp or with a provider
*Status: accepted, 2026-12-21 (spec 29; replaces "Voice input" in spec 00 §9's non-goals, voice output stays one)*

**Context.** Users want to talk to agents. Speech can be turned into text in three places: in the browser or app on the device (Whisper in WebAssembly or WebGPU, or the platform's own recognizer), on the otomo server, or at a provider. On-device Whisper needs `'wasm-unsafe-eval'` in the SPA's Content-Security-Policy (spec 22 §9.1, D38), a 40–150 MB model download on every device and a fast device; the Web Speech API sends audio to the browser vendor in most browsers and is missing in some web views. The owner chose that "local" means the otomo server.

**Decision.**
- Clients only **record**. They send one recording per request as **WAV, 16-bit PCM, mono, 16 kHz**, which they make from `MediaRecorder` output with the Web Audio API, so the server needs no audio decoder.
- The server **transcribes**, with one of two engines chosen in the workspace's speech settings: `Local`, whisper.cpp in the server process through Whisper.net (CPU runtime) with a Whisper ggml model from a fixed catalog with pinned SHA-256 hashes, downloaded into `<DataDir>/speech/models/`; or `Hosted`, a transcription model on a provider connection through Microsoft.Extensions.AI's `ISpeechToTextClient` (OpenAI and OpenAI-compatible kinds). `Off` is the default.
- A transcription is a **synchronous request** (`POST /api/speech/transcriptions` returns the text), not a durable task and not `202`: it is short, interactive, has no side effects and is not agent work; a crash loses nothing but the recording the user still remembers.
- The transcript goes **into the message box**, never straight to the agent: the user sends it like typed text. Audio and transcripts are never stored or logged.
- `Permissions-Policy` allows the microphone for the SPA's own origin only (`microphone=(self)`); frames stay without it.

**Consequences.** Voice input works the same in browsers, the desktop apps and the mobile apps, with no CSP change and no per-device model. `otomo-server` carries whisper.cpp's native libraries (a few MB per runtime ID) and, when used, a model of 78–574 MB in the data folder; local transcription costs server CPU and is limited to one at a time by default. Recording in a browser needs a secure context, so a server reached over plain `http` on a LAN address cannot offer it there. Streaming captions, voice output and GPU runtimes need their own decisions (spec 29 §11).

## D84 — Release notes: the changes are written by DiffLog, once, and shown with the update in the apps and the server
*Status: accepted, 2026-12-21 (specs 22 §5.5, 24 §5.2 and §7, 25 §5.2 and §6; amends D52's notes)*

**Context.** D52 had git-cliff group the Conventional Commits since the previous release into the release notes. The grouping reads like a commit log, and the notes were only on the GitHub release page: the desktop app's Updates card (spec 24 §7) and the server update notice (spec 25 §6.2) only linked to it. The owner wants friendlier notes written by a model with their own tool, DiffLog, and wants to read them where the update is offered.

**Decision.**
- **One text, written once.** A new job, `changes` in `release.yml`, runs `scripts/release.sh changes <tag>`. With the repository secret `OPENAI_API_KEY`, DiffLog (the NuGet tool `DiffLog`, pinned in `.config/dotnet-tools.json` like vpk, D68) writes the changes since the previous release (D52's range) with the prompt in `scripts/release-notes-prompt.txt`. Headings above `###` are lowered to `###`. Without the key the changes come from git-cliff as before. When DiffLog fails or writes nothing, they also come from git-cliff, with a workflow warning: a release is not stopped by the model.
- **Into the app's package.** `linux-app` passes the changes to `vpk pack --releaseNotes`. The package and the feed carry them, and Velopack gives them to the app (`VelopackAsset.NotesMarkdown`) with the update found or the package that is ready. `AppUpdateState.releaseNotes` is set while `availableVersion` is.
- **Into the release body.** `release.sh notes --changes <file>` puts the same text, unchanged, under "Changes since …". It stands between `<!-- otomo:changes -->` and `<!-- /otomo:changes -->` (GitHub hides the markers). The server's release check reads the marked text of the release it chooses into `ServerUpdateDto.releaseNotes`; a release without markers (one made before this decision) has none.
- **Shown in Settings.** The Updates card and Server updates show "What's new in otomo <version>" with the notes, rendered by the sanitizing Markdown component (spec 19 §6.3), while an update is available, downloading or ready. Both sides trim the notes and cut them at 20,000 characters.
- **The key** reaches only the step that runs DiffLog, as an environment variable. DiffLog sends what it reads of the range's git history to the OpenAI API.

**Consequences.** The notes read better, and users see them before they update. A release depends on one more supplier (DiffLog from NuGet, T9) and on the OpenAI API, which gets the git history of the range; for a public repository that history is public anyway. The release notes vary between runs of the same tag, because the model writes them. The notes are untrusted text from GitHub or from the update package; they are sanitized like any Markdown. Releases made before D84 show no notes in the apps, only the link. Other app packages (Windows, macOS, spec 21 NA-10) need the same `--releaseNotes` once they become release jobs.


## D85 — External CLI agents get a native agent's otomo tools through otomo's MCP server
*Status: accepted, 2026-12-21 (the owner's choice; specs 08, 13 §6.5, 17 §5; extends D79)*

**Context.** Spec 13 §6.5 lists workspace control and delegation among an agent identity's tools on the bridge, and spec 17 deferred them to spec 08, which never added them. So a Claude Code or Codex agent with "Let this agent manage the workspace" turned on got the `home-design` skill but none of the home tools, and the delegation switch, knowledge bases and MCP servers of its settings did nothing either. The owner wants Claude Code and Codex agents to have the same tools as agents of the otomo harness.

**Decision.**
- otomo's MCP server offers an agent identity the tools a native agent with the same current config gets, under the same names, schemas and descriptors: the workspace-control tools (home tools included) with `WorkspaceControl.Enabled`, and whatever the tool registry resolves for the config (knowledge, the agent's MCP servers, delegation, and tools of later specs). Left out are the tools the CLI has itself (the configurable built-ins: shell, files, `web_fetch`, `update_plan`, `wait`; `load_skill`, as the CLI loads skills from its skills folder), those the server offers in its own way (`ask_user`, `publish_artifact`, the browser tools of D79), and sleeping tools other than `delegate_to_agent`. With delegation on, `get_agent_status` is the native tool (the agents it may delegate to) instead of the server's own-status tool.
- These calls need one of the agent's active runs (`X-Otomo-Run`), else `run_required`: approvals are asked in that run's thread, and delegations and `send_message` name it as their parent.
- The approval gate sees each call with the native descriptor, as D79 does for the browser: rule 2 for workspace-control tools with D71's exemptions, the MCP servers' default approvals, the same summary and preview on the card, and no "remember" patterns for tools that always ask.
- The agent's MCP servers are called by otomo, as for native agents: their credentials never enter the sandbox.
- `delegate_to_agent` runs without a tool task: the same checks, attachments, child thread, submission and thread card. In mode `wait` the MCP call is held until the child run ends; it looks after every commit that wrote events. The child is not a child task, so a waiting call that is dropped (the CLI's run was cancelled) cancels the child itself, as D26 does.
- `install_home_pack` installs the zip of the preview the user approved: the server keeps that preview with the call, as a bridge call has no tool call to find its approval by.
- The CLIs let otomo's MCP calls run for 24 hours (Claude Code `MCP_TOOL_TIMEOUT`, Codex `mcp_servers.otomo.tool_timeout_sec`), so waiting approvals and delegations are not cut off.

**Consequences.** Switching an agent between harnesses keeps its otomo tools. External CLI agents are still not delegation targets (D30's native-harness rule). A crash of the server ends a waiting `delegate_to_agent` call with an error while the child run goes on; the CLI can read its answer with `get_delegation_result`. New native tools reach CLI agents without further work unless they sleep or need a durable commit, which an MCP call cannot give.

---

## D86 — The web app's icons are the website's face
*Status: accepted, 2026-12-23 (the owner's choice; spec 19 UI-14; changes D55's icon sources)*

**Context.** D55 rendered the favicon, the manifest icons and the `apple-touch-icon` from the placeholder mark of D45 (a white ring on `#3665E4`). The browser tab has since switched to the website's favicon (`site/favicon.svg`, made by `scripts/site-favicon.mjs`), so a phone that adds otomo to its home screen, or installs it as an app, showed the old ring while the tab showed the face.

**Decision.**
- `scripts/gen-web-icons.sh` renders every web icon from `site/favicon.svg`: the manifest's `any` icons (192, 512) as the rounded tile, the `apple-touch-icon` (180) as the tile without its rounded corners (iOS rounds them itself), and the `maskable` icon (512) as the full square with the face at 80 % around the centre, inside the safe zone. The favicon and its 32 px PNG are copied as before.
- The native apps keep D45's icon files; replacing those is its own change.

**Consequences.** The tab, the installed PWA and the home-screen shortcut show the same face. Changing the site's favicon means running `scripts/site-favicon.mjs` and then `scripts/gen-web-icons.sh`, and committing both outputs. The manifest's `theme_color` stays the accent colour.

---

## D87 — Agents ask for secrets with a tool; the value lives in server memory per conversation, reaches only the places of use, and is redacted from everything else
*Status: proposed, 2026-12-24 (spec 30; extends D5 and D16)*

**Context.** Agents regularly need a credential the workspace doesn't have yet: a GitHub token to push, a database password, a key for a one-off API. Today the only routes are a workspace `Secret` wired into a sandbox template (which needs a rebuild and is visible to the whole container, spec 09 §8) or the user pasting the value into the chat, which puts it into model context, thread entries, the harness and the logs.

**Decision.**
- A built-in sleeping tool `request_secret` creates an input request of kind `Secret` (a name, the agent's reason, allowed hosts, a lifetime). Only an authenticated user can answer it, through its own endpoint (D16).
- The value is held only in the server process's memory, keyed by thread, agent and name, with an expiry (default 8 h, max 24 h). It is never written to the database, the durable harness, thread entries, events, logs, traces, backups or exports. The answer, the signal and the thread entry carry only `{ provided, expiresAt }`. A server restart forgets every session secret, and the agent asks again.
- With a sandbox, the value is an environment variable of each `shell` command (`ExecRequest.Env`), never of the container. External CLIs get it through files on a tmpfs (`/run/otomo/secrets`) and `EnvFiles` at their next launch. Without a sandbox, it's used only through `{{secret:NAME}}` in `web_fetch` headers, substituted after the approval gate and only for the secret's allowed hosts.
- The model only ever sees names, expiry and how to use them. All tool output, CLI events, logs and errors are redacted of the value and its common encodings before they are stored or shown.

**Consequences.** The user can hand over a credential in the conversation without it leaking into history. Code running in the sandbox can still read the value during a command, which is the same limitation as template secrets, until the egress proxy (spec 09 §11) arrives. Redaction catches plain and encoded copies, not deliberate transformations. The value isn't durable: a crash or restart between "provided" and "used" means asking again, which is accepted in exchange for never persisting it. Model keys still never take this path (reserved names, D5).


## D88 — Agent memory is a per-agent store of short items, scoped per user, written by the agent, by capture after runs and by a nightly reflection, and shown to the agent as untrusted context
*Status: proposed, 2026-12-25 (spec 31; extends D16; answers spec 05 §11's "agent memory")*

**Context.** Agents forget everything between conversations unless the user repeats it or wires a knowledge base with `AllowWrite` and the agent remembers to call `knowledge_add` (spec 11). That route is coarse (whole documents), needs approvals, and nothing prompts the agent to use it. Issue #46 asks for real long-term memory: tools, capture during conversations and a nightly "reflect" pass. It left three questions open: where memory is stored, its default scope with several users, and whether agents share it.

**Decision.**
- **Store:** memory is its own table of short **memory items** (≤ 300 characters), not a knowledge base. Each item has a type, scope, status (`Active`, `Suggested`, `Stale`), source, trust (`Stated`, `Inferred`), pinned flag, provenance (thread, entry, run) and an embedding of its text with the workspace's default embedding model. Recall is hybrid (BM25 + cosine, RRF as in spec 11) over one agent's items. Writes are idempotent by key, so native tools, the MCP bridge (which has no durable commit) and durable tasks write through one store safely.
- **Scope:** per agent × user by default. `User` items are only ever in that user's runs; `Agent` items hold for everyone. Runs without a user (jobs, delegated children) see and write `Agent` items only. With one user (D1) this behaves like per-agent memory, and the team step needs no migration.
- **Sharing:** strictly per agent. A guest agent in a mention uses its own memory. Workspace-wide memory is left for later.
- **Sources:** the four tools (`memory_recall`, `memory_remember`, `memory_update`, `memory_forget`, Write tools allowed by default but under the approval gate), capture after each completed user run by the small task model (`suggest` by default, or `auto`), and a nightly reflection while the agent is idle (`otomo.memory.reflect`, watermark, consolidation, report). Capture and reflection use only user-authored messages as evidence; anything resting only on tool output, files, web pages, MCP results or other agents is `Inferred` and waits for the user's review.
- **Use:** a `<memory>` context message before the latest user message (pinned items, then items recalled for that message, within a token budget), listed with `<tool_output>` and `<knowledge>` in the preamble's untrusted-content rule. External CLI agents get it in their instructions file and the tools through otomo's MCP server (D85).

**Consequences.** Agents learn preferences, corrections and project facts without the user wiring anything, and the user can see, edit and undo every item with its source. Memory adds model spend (purpose `Memory`), capped per reflection. Poisoning through tool output is reduced, not removed: an agent can still be talked into remembering something by the user's own words. The conservative trust rule sends some genuine items to review. Memory isn't in agent packages yet, and agents can't share what they learned; both are listed as later in spec 31 §11.


## D89 — CLI accounts update their CLI side by side, switch atomically, keep the previous version, and turn off the CLIs' own updaters
*Status: proposed, 2026-12-28 (spec 28 §6.12; issue #75; extends D80 and D82)*

**Context.** Claude Code and Codex release new versions several times a week. An account's CLI was installed with `npm install -g` straight into `/otomo/accounts/<cli>/cli`, the folder every agent sandbox using the account mounts (read-only for Claude Code, read-write for Codex). "Update CLI" reinstalled in place: it swapped files under CLI processes that might be running from the same volume, showed no current-versus-latest information, had no smoke test and no way back. Nothing told the user that a version was newer than the one otomo's adapters and fixtures follow, and nothing stopped the CLIs from updating themselves.

**Decision.**
- **Layout.** Each version is its own npm prefix on the account volume, `cli/versions/<version>/`. `cli/current` is a symlink to the active one and `cli/bin` a symlink to `current/bin`, so `PATH`, the adapters and `otomo-cli-accounts.sh` keep using `/otomo/accounts/<cli>/cli/bin`. An install from before this layout is moved into `cli/versions/<its version>/` on the next install.
- **Install = install, smoke test, switch.** `otomo-cli-account install` resolves the version (npm `latest` by default; the server passes the release check's answer so "Update now" installs what the card showed), installs it next to the active one, runs `--version` (must name the version) and the help (`claude --help`, `codex exec --help`) that must still list every flag the adapter passes, and only then renames a new `current` link over the old one. A failing smoke test removes the new folder and leaves the active version as it was (`smoke_test_failed`).
- **Previous version and rollback.** The version that was active before is kept as `cli/previous`; `activate <version>` switches back after the same smoke test. Every other version is removed at the next install. Running processes keep the files of their version, because nothing they use is deleted while it is current or previous.
- **Versions known to the server.** A release check asks the npm registry for each package's `latest` dist-tag once a day (`Otomo:CliAccounts:CheckReleases`, `RegistryUrl`, `ReleaseCheckHours`); it needs no sandbox, sends no workspace data, respects the process's proxy settings and fails quietly. Each adapter declares its tested versions; the account DTO shows `latestCliVersion`, `updateAvailable`, `compatibility` and `testedCliVersion`.
- **Built-in updaters off.** Claude Code runs with `DISABLE_AUTOUPDATER=1` (adapter environment, helper, and every shell through `otomo-cli-accounts.sh`); Codex gets `-c check_for_update_on_startup=false` on its runs and resume terminals. otomo is the only thing that changes an account's installed version.
- Manual updates ("Update now" and "Roll back" on the account card) use the same steps; automatic updates follow in D90.

**Consequences.** An update can no longer break a running agent by swapping its files, a broken release is refused before it becomes active, and the previous version is one click away. The account volume holds two CLI versions instead of one (each about 50–200 MB). The smoke test catches removed flags, not changed event shapes; a version newer than the tested one is flagged on the card, and the user decides. A run that started more than one update ago may still lose its files when its version is pruned; with manual updates this is rare and accepted until the update task waits for idle accounts.


## D90 — CLI accounts update automatically to tested versions by default, in a nightly window, when none of their agents runs
*Status: proposed, 2026-12-29 (spec 28 §6.13; issue #75; builds on D89)*

**Context.** With side-by-side installs and a smoke test (D89), an update can no longer break a running agent or activate a broken release, but someone still has to press "Update" several times a week. Issue #75 asked for mostly automatic updates and left open the default policy (safe "tested versions only" or current "latest"), whether an update window is needed or "when the account is idle" is enough, and whether a failed update should roll back by itself.

**Decision.**
- **Policy per account**, default **`AutomaticTested`**: update up to the newest version otomo's adapter was checked against, never past it. `Automatic` (latest), `Manual` and `Pinned <version>` are the alternatives. Automatic policies never go back; a pin is applied in both directions. A new event format can break runs in ways the smoke test cannot see, so the default favours working agents over the newest CLI; the tested range is bumped when the fixtures are checked against a new release.
- **Both a window and idleness**: updates run in a daily workspace window (default 03:00 for 4 hours, workspace time zone; 24 hours = at any time) *and* only while no run of an agent that mounts the account is queued, running or waiting and no terminal is attached. Idleness alone would update in the middle of the user's working day as soon as one agent paused; a window alone would update under a long nightly job.
- **One durable task per account** (`otomo.cli.update`), named on the account row so a superseded task ends by itself; it sleeps at most an hour so settings changes apply without restarts, memoizes the install per window and version, and is started again by the scheduler when missing (restore, failure).
- **No automatic rollback** in this step: a version that fails to install or fails its smoke test is never activated, so there is nothing to roll back; it is recorded (after a failed smoke test as `FailedCliVersion`, not retried until a newer target; download failures are retried the next window) and reported with a `CliUpdate` notification. Rolling back after runs fail with unknown events stays a manual action until there is a reliable signal for it (spec 28 §11).

**Consequences.** Accounts stay current without attention, and new releases newer than the tested range wait until otomo has checked them — the price is that a fix in a new release can arrive days late (choose `Automatic` for that account). A busy account may skip a night. Existing accounts start with `AutomaticTested` after the migration, so they may update in the first window after the upgrade. Each automatic update costs one npm install in the account sandbox at night.

## D91 — Agent pins install side by side through the account helper and are never updated automatically
*Status: proposed, 2026-12-29 (spec 28 §6.14–6.15; issue #75; builds on D89, D90)*

**Context.** An external agent can pin its own CLI version (`cliVersion`, spec 08). Its install ran `npm install -g` over the version in `~/.local`, so a bad release replaced a working one, and nothing told the user which CLI a run used (its own or a mounted account's) or that a newer release exists. Issue #75 asked for "Pinned to X · latest Y" with "Update pin", and for a CI check of new releases.

**Decision.**
- The agent's install uses the same helper as accounts (D89) with its root in `~/.local/lib/otomo-cli`: side by side, smoke tested, switched by a link rename, the previous version kept; `~/.local/bin/<binary>` links to the active version. Images without the helper keep the plain npm install.
- A pin is the user's choice for that agent and is **never updated automatically**; the update policies of D90 are for accounts. "Update pin" only suggests the latest release in the agent's settings; saving and installing apply it.
- The status check reports the binary's path, so the UI can say whose CLI runs and compare it with the pin and the tested range.
- A daily workflow installs the latest releases with the helper (the same smoke test) and runs the golden tests, and keeps one open issue per CLI while its latest is newer than the tested range. It uses no credentials, so it cannot check a release's events; raising `TestedVersions` stays a reviewed change.

**Consequences.** A broken release cannot replace a working agent install, and the user sees which version an agent runs. Pinned agents fall behind until someone presses "Update pin". The agent volume holds up to two CLI versions. The workflow's issues are a reminder, not a gate: accounts on `AutomaticTested` wait for the tested range to move.

## D92 — An agent's permanent secret variables are references in its config, resolved per command, never set in the container
*Status: proposed, 2026-12-28 (spec 32; extends D5, D16 and D87). D88 is taken by spec 31 (agent memory).*

**Context.** To give one agent a lasting credential, the user has to make a sandbox template for it. The template's `SecretEnvVars` are decrypted into the container's environment when it's created: every process can read them, and each change needs a rebuild. Session secrets (D87) avoid both problems but end with the conversation. Users look for a place in the agent's own settings.

**Decision.**
- The agent config holds `Sandbox.SecretEnv`: environment variable name → workspace `Secret` ID. The config and its versions hold references, never values.
- The values are decrypted when a `shell` command runs or a CLI launches. They go into that process's environment only (`ExecRequest.Env`, the CLI's `Env`), with the thread's session secrets on top. Nothing goes into the container's environment or volume.
- Delivered values are registered with the session secret redactor for that thread, so output is scrubbed the same way.
- Only an authenticated user can set them. The workspace-control tools refuse the field even with approval. A model provider key can't be mapped (D5).
- A session secret card can "Keep for this agent". That's the only path that stores a value given in a conversation, and only as an encrypted workspace secret.

**Consequences.** Changes take effect at the next command without a rebuild, and processes outside the agent's commands (terminals, MCP servers, setup scripts) don't see the values. Code running in a command can still read them, as with every sandbox secret, until the egress proxy (spec 09 §11).


## D93 — Mistral: a native provider for API keys, Vibe CLI accounts by key, CLIs installed by uv or npm
*Status: proposed, 2026-12-30 (spec 33; extends D4, D5, D89–D91).*

**Context.** Issue #36 asks for Mistral models in both of otomo's ways: an API key for native agents, and the subscription through Mistral's own CLI (Vibe). Mistral's paid plans have two separate allowances, one for Vibe and one for the API. Vibe is a Python package installed with uv, not npm. Its headless mode reads only `MISTRAL_API_KEY`, even after a browser sign-in, and it can't ask a host for approval.

**Decision.**
- `ProviderKind.Mistral` talks to Mistral's native Chat Completions API through the OpenAI SDK, with a request policy that removes or renames the fields Mistral rejects, and handles Mistral's thinking chunks itself. Regional endpoints are base URLs.
- "Budget or credits used up" answers (HTTP `402`) become a new `ModelCallErrorKind.QuotaExceeded`: not retried, and the agent loop tries the fallback models like after rate limits.
- A Vibe CLI account is always a key (`Auth = ApiKey`); the key from the Vibe CLI page uses the plan's Vibe allowance, which is how D4's "subscription only through the vendor's CLI" applies to Mistral. The key goes only into the CLI process's environment (spec 08's exception to D5).
- The CLI install helper of D89 gets a second manager: `uv tool install` at an exact version, release checks from PyPI. Updates, pins, the smoke test and the daily compatibility check work as for npm CLIs.
- Vibe doesn't support `AskOtomo`; it runs as `AcceptEdits` with the same warning as Codex.

**Consequences.** Mistral works without OpenRouter, with reasoning, capabilities and its error codes. The sandbox base image gains `uv`; each Vibe version brings its own Python on first install. Vibe accounts show no plan-limit bars, because Mistral offers no endpoint for them; otomo learns about an exhausted allowance only when a run fails.
