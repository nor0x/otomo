# 00 — Architecture overview

Read this before any other spec. It defines the components, how they talk, where data lives, and the conventions every spec assumes. Terms are defined in the [glossary](../glossary.md); decisions are in the [decision log](../decisions.md).

## 1. What otomo is

otomo is a self-hosted workspace for many AI agents. Each agent has its own instructions, model, tools, skills, MCP servers, knowledge base, sandboxed computer (shell, files, browser), output type, jobs and threads. The workspace UI shows all agents and their live status, lets the user chat with them, answer their questions, approve their actions, and view what they produce.

It runs in three shapes from the same code:

| Shape | Server | UI | Sandboxes |
|---|---|---|---|
| **Server mode** (VPS, cloud, home server) | `otomo-server` process or Docker container | Browser, desktop app, mobile app (all remote) | Docker on the same host |
| **Embedded mode** (desktop app) | Bundled `otomo-server` sidecar on `127.0.0.1` | The desktop app's web view | Local Docker / Podman / OrbStack if present |
| **Client only** (mobile, or desktop pointed elsewhere) | Somewhere else | The app's web view | On the server's host |

## 2. System context

```mermaid
flowchart LR
  subgraph Clients
    WEB[Browser<br/>SvelteKit SPA]
    DESK[Desktop app<br/>MAUI + web view]
    MOB[Mobile app<br/>MAUI + web view]
  end

  subgraph Server["otomo-server (ASP.NET Core, one process)"]
    API[REST API<br/>+ OpenAPI]
    HUB[SignalR hub<br/>/hubs/events]
    WS[WebSocket streams<br/>terminal, live view]
    RT[Agent runtime]
    DUR[Durable harness<br/>+ scheduler]
    KN[Knowledge<br/>ingest + retrieve]
    MCPC[MCP client<br/>manager]
    MCPS[otomo MCP server<br/>workspace control]
    SBX[Sandbox manager]
  end

  DB[(SQLite or PostgreSQL<br/>otomo.db)]
  LG[(LiteGraph<br/>knowledge.db)]
  BLOB[(Blob store<br/>data/blobs)]

  subgraph Docker["Container engine"]
    S1[Sandbox: agent A<br/>sandboxd · shell · Chromium<br/>stdio MCPs · CLIs]
    S2[Sandbox: agent B]
  end

  LLM[Model providers<br/>OpenAI · Anthropic · OpenRouter · local]
  RMCP[Remote MCP servers]

  WEB & DESK & MOB -->|HTTPS + WebSocket| API & HUB & WS
  DESK -. starts/stops .-> Server
  API --> DUR
  DUR --> RT
  RT --> LLM
  RT --> KN
  RT --> MCPC
  RT --> SBX
  MCPC --> RMCP
  MCPC -->|stdio via sandboxd| S1
  SBX -->|Docker Engine API| Docker
  SBX -->|HTTP 127.0.0.1:port + token| S1 & S2
  DUR & API --> DB
  KN --> LG
  API & RT & KN --> BLOB
```

Key properties:
- **One server process** runs the API, the hub, the scheduler and all agent loops (v1 is single-node; D7).
- **The agent loop runs in the server** (D5). Sandboxes are computers the agent acts on, reached through sandboxd. Model API keys never enter sandboxes.
- **External-CLI agents** (D4) are the exception: Claude Code / Codex run inside the sandbox, and the server drives them through sandboxd.
- **Everything an agent does is a durable task** (D3). The API never runs an agent synchronously; it submits input and returns.

## 3. Solution layout and project dependencies

```
src/
  Otomo.Core/                    domain entities, enums, value objects, service abstractions
  Otomo.Durable/                 durable harness engine (no otomo domain knowledge)
  Otomo.Durable.EntityFrameworkCore/   EF Core storage for the harness
  Otomo.Persistence/             OtomoDbContext, entity configurations, blob store, secret store
  Otomo.Persistence.Sqlite/      SQLite migrations
  Otomo.Persistence.Postgres/    PostgreSQL migrations
  Otomo.Providers/               model provider connections → IChatClient / IEmbeddingGenerator
  Otomo.Runtime/                 native agent loop, context builder, tool registry, built-in tools
  Otomo.ExternalHarness/         Claude Code / Codex CLI adapters
  Otomo.Sandbox/                 ISandboxProvider, Docker provider, sandboxd client
  Otomo.Sandboxd/                daemon inside the sandbox (Native AOT executable)
  Otomo.Knowledge/               ingestion (xberg) and retrieval (LiteGraph)
  Otomo.Mcp/                     MCP client manager and otomo's own MCP server
  Otomo.Speech/                  speech to text: WAV parsing, local Whisper models and engine (Whisper.net), transcriber (spec 29)
  Otomo.OpenUi/                  OpenUI Lang parser and validator for generative UI (spec 27), BCL only
  Otomo.Server/                  ASP.NET Core composition: endpoints, hub, hosted services (library)
  Otomo.Server.Host/             `otomo-server` executable (thin Program.cs)
  Otomo.App.Shared/              MAUI class library (net11.0) shared by all app heads: app, page, web host, bridge,
                                 embedded server manager, platform service interfaces; BuildSpa copies the SPA in
  Otomo.App/                     MAUI head: Windows, iOS, Android
  Otomo.App.MacOS/               MAUI head: macOS (AppKit backend from maui-labs)
  Otomo.App.Linux/               MAUI head: Linux (GTK4 backend from maui-labs)
web/                             SvelteKit SPA
sandbox/images/{base,full}/      Dockerfiles for the sandbox images (spec 09 §5.5)
sandbox/skills/                  built-in skills shipped into sandboxes
tests/                           test projects mirroring src/, plus web tests
scripts/                         dev.sh, dev.ps1, tooling scripts
docs/                            these specs
```

Allowed references (arrows point to dependencies; nothing may reference "up"):

```mermaid
flowchart BT
  Core[Otomo.Core]
  Durable[Otomo.Durable]
  DurEF[Otomo.Durable.EntityFrameworkCore] --> Durable
  Persist[Otomo.Persistence] --> Core
  Persist --> DurEF
  PSqlite[Otomo.Persistence.Sqlite] --> Persist
  PPg[Otomo.Persistence.Postgres] --> Persist
  Providers[Otomo.Providers] --> Core
  Sandbox[Otomo.Sandbox] --> Core
  Knowledge[Otomo.Knowledge] --> Core
  Knowledge --> Providers
  Mcp[Otomo.Mcp] --> Core
  Mcp --> Sandbox
  OpenUi[Otomo.OpenUi]
  Speech[Otomo.Speech] --> Core
  Speech --> Providers
  Runtime[Otomo.Runtime] --> Core
  Runtime --> Durable
  Runtime --> Providers
  Runtime --> Sandbox
  Runtime --> Knowledge
  Runtime --> Mcp
  Runtime --> OpenUi
  ExtH[Otomo.ExternalHarness] --> Runtime
  Server[Otomo.Server] --> Persist
  Server --> PSqlite
  Server --> PPg
  Server --> Runtime
  Server --> ExtH
  Server --> OpenUi
  Server --> Speech
  Host[Otomo.Server.Host] --> Server
  Sandboxd[Otomo.Sandboxd]:::standalone
  AppShared[Otomo.App.Shared]:::standalone
  AppHeads[Otomo.App · Otomo.App.MacOS · Otomo.App.Linux] --> AppShared
  AppHeads -.desktop packages bundle the binary.-> Host
  classDef standalone stroke-dasharray: 4 4
```

- `Otomo.Core` depends only on `Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.Identity.Stores` (for `User : IdentityUser<Guid>`, spec 02) and the BCL. It holds the entities from spec 02 and cross-cutting interfaces (`IBlobStore`, `ISecretStore`, `IWorkspaceContext`, `IEventPublisher`). Area-specific contracts (`ISandboxProvider`, `IKnowledgeService`, ...) live in their area's project.
- The rules are enforced by `ProjectReferenceRulesTests` in `Otomo.Core.Tests`.
- `Otomo.Durable` is a generic library: it must not reference `Otomo.Core`. Otomo-specific task definitions live in `Otomo.Runtime`.
- The app projects reference only `Otomo.App.Shared`, which references no other otomo project. They never reference the server's projects: desktop packages bundle the `otomo-server` binary (D2, spec 21 NA-06). They are in their own solution, `otomo.apps.slnx`, because `Otomo.App` and `Otomo.App.MacOS` need the MAUI workloads; `otomo.slnx` builds with the plain SDK (spec 21 §9.1).
- `Otomo.Sandboxd` shares no code with the server except a small contracts file linked as source (`src/Otomo.Sandbox/Contracts/SandboxdContracts.cs`), so it stays AOT-friendly and tiny.

## 4. Process model

Inside `otomo-server`:

| Component | Kind | Notes |
|---|---|---|
| Kestrel | HTTP server | REST, SignalR, WebSocket streams, static SPA files, webhook endpoints |
| `DurableScheduler` | `BackgroundService` | Claims runnable durable tasks with leases and runs them on a bounded worker pool (default 16 concurrent tasks) |
| `TimerWheel` | part of scheduler | Wakes sleeping tasks whose `wakeAt` has passed (poll every 1 s, plus in-process notifications) |
| `SandboxReaper` | `BackgroundService` | Suspends idle sandboxes, reconciles container state with the database on start |
| `EventBroadcaster` | singleton | Reads the durable outbox and pushes `OtomoEvent`s to SignalR groups |
| `McpConnectionPool` | singleton | Keeps MCP client sessions per agent, disposes idle ones |

Startup sequence: load config → open database and migrate → open LiteGraph → reconcile sandboxes → start the scheduler (`harness.Resume()`) → start Kestrel. Shutdown: stop accepting requests → stop claiming tasks → cancel running phases (they rerun after restart) → flush outbox → close storage.

## 5. Data locations

`Otomo:DataDir` (default: `./data` in development; `/var/lib/otomo` in the Docker image; the platform app-data folder in embedded mode: `%LOCALAPPDATA%\otomo`, `~/Library/Application Support/otomo`, `$XDG_DATA_HOME/otomo`).

```
<DataDir>/
  otomo.db                 main database (SQLite mode only)
  knowledge.db             LiteGraph database (SQLite mode only)
  knowledge.hnsw/          LiteGraph vector index files (if file-backed)
  blobs/<xx>/<sha256>      content-addressed blob store (attachments, artifacts, knowledge sources)
  keys/                    ASP.NET Data Protection key ring (encrypts secrets)
  sandboxes/<sandboxId>/token   sandboxd token, file mode 0600
  logs/                    rolling log files
  backups/                 export archives
```

Sandbox volumes are Docker named volumes `otomo-sbx-<sandboxId>`, not under `DataDir`.

## 6. Configuration

Standard ASP.NET Core configuration: `appsettings.json` → `appsettings.{Environment}.json` → environment variables (`OTOMO__` prefix, `__` for nesting) → command line. Options classes are validated at startup (`ValidateOnStart`).

| Key | Default | Meaning |
|---|---|---|
| `Otomo:DataDir` | see §5 | Root for all local data |
| `Otomo:Urls` | `http://127.0.0.1:5280` | Kestrel bind addresses |
| `Otomo:PublicBaseUrl` | (empty) | External URL, used for webhook URLs and pairing QR codes |
| `Otomo:Database:Provider` | `Sqlite` | `Sqlite` or `Postgres` |
| `Otomo:Database:ConnectionString` | `Data Source={DataDir}/otomo.db` | |
| `Otomo:Knowledge:Backend` | same as database | `Sqlite` or `Postgres` |
| `Otomo:Sandbox:Provider` | `Docker` | `Docker` or `None` |
| `Otomo:Sandbox:DockerEndpoint` | platform default socket | e.g. `unix:///var/run/docker.sock` |
| `Otomo:Auth:EmbeddedToken` | (unset) | Set by the desktop app for embedded mode (spec 03) |
| `Otomo:SpaRoot` | (unset) | Folder with the built SPA to serve; set in the Docker image (spec 22) |
| `Otomo:Scheduler:MaxConcurrency` | `16` | Concurrent durable task phases |

Each spec adds its own keys under `Otomo:<Area>`.

## 7. Key flows

### 7.1 User sends a chat message (native agent)

```mermaid
sequenceDiagram
  participant UI as SPA
  participant API as REST API
  participant H as Durable harness
  participant R as Agent runtime
  participant M as IChatClient
  participant Hub as SignalR hub
  UI->>API: POST /api/threads/{id}/submissions {requestId, content, attachments}
  API->>H: conversation.Submit(...) (idempotent on requestId)
  H-->>API: SubmissionAccepted {submissionId, runId}
  API-->>UI: 202 Accepted
  H->>R: scheduler runs RunTask phase "generate"
  R->>M: GetStreamingResponseAsync(context)
  loop streaming
    M-->>R: text / tool-call deltas
    R->>Hub: entry.delta (ephemeral, immediately)
    Hub-->>UI: entry.delta
    R->>H: commit partial assistant entry (about every 100 ms)
  end
  R->>H: commit final assistant entry + tool call intents
  Note over R,H: tool calls run as child tool tasks (7.2)
  R->>H: commit run completed
  H->>Hub: run.status (Completed), agent.status (Idle)
```

### 7.2 Tool call in a sandbox

1. The generation phase commits the assistant entry with `ToolCall`s in state `Pending`.
2. For each call, the approval gate evaluates the agent's `ApprovalPolicy` (spec 15). If approval is needed, it creates an `InputRequest` (kind `Approval`), commits, and the task **sleeps** on the signal `input.answer` with key = the input request ID.
3. When allowed, a `ToolTask` commits `Running`, gets a session for the agent's sandbox (`ISandboxManager.GetSessionAsync`, which provisions or starts it if needed), and calls sandboxd (`POST /v1/exec`).
4. The result is committed as a `tool-result` entry. After all calls of the step finish, the run task's next phase calls the model again with the results.
5. If the server crashes during step 3, on restart the tool task's phase reruns only if the tool is `Replay = Safe`; otherwise it commits an `interrupted` error result (spec 07).

### 7.3 Human in the loop

The `ask_user` tool and the approval gate both create an `InputRequest`, emit `inputRequest.created`, and sleep on a signal. The user answers in the chat card or the inbox: `POST /api/input-requests/{id}/answer`. The API delivers the signal to the harness. The task wakes up and continues. Sleeping tasks survive restarts.

### 7.4 Job trigger

A cron trigger is a durable task that sleeps until its next occurrence, then submits the job's prompt to the target thread (new or fixed) with `requestId = job:<jobId>:<occurrence>`, which makes double-firing impossible, and sleeps again. Webhook triggers call the same submit path from `POST /api/hooks/{jobId}/{token}`.

### 7.5 External CLI agent (Claude Code / Codex)

A submission to an `ExternalCli` agent runs `ExternalCliRunTask`: ensure sandbox → start the CLI through sandboxd (`POST /v1/processes`) in headless JSON-streaming mode with the vendor session ID → map each output event to entries → commit → finish when the CLI reports the turn done. See spec 08.

### 7.6 Knowledge ingestion

Upload → blob store → `KnowledgeDocument` (status `Pending`) → `IngestDocumentTask` (durable): extract (xberg) → chunk → embed → write LiteGraph nodes/vectors → extract entities and relations → done. See spec 11.

## 8. Cross-cutting conventions

These apply to all code. `AGENTS.md` repeats the short version.

- **Async everywhere.** Every I/O method is `async`, takes a `CancellationToken` last, and passes it on.
- **Time.** Inject `TimeProvider`. Never call `DateTime.Now` / `DateTimeOffset.UtcNow` directly (tests use `FakeTimeProvider`).
- **IDs.** `Guid.CreateVersion7()` (D13). Strongly typed ID records are not used; plain `Guid` with clear names (`AgentId`).
- **Errors.** API errors use RFC 9457 Problem Details with an `errorCode` extension (`agent_not_found`, `sandbox_unavailable`, ...). Domain code throws `OtomoException(errorCode, message)`; an exception handler maps it to Problem Details. Unexpected exceptions become `500` with `errorCode = internal_error` and are logged.
- **Validation.** Request DTOs are validated with data annotations plus endpoint filters; failures return `400` with field errors.
- **Logging.** `ILogger<T>` with structured templates; no string interpolation in log calls. Never log secrets, tokens or message content at `Information` or above.
- **Nullability and analyzers.** `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
- **JSON.** `System.Text.Json`, camelCase, enums as strings, source-generated contexts where AOT matters (sandboxd).
- **Workspace scoping.** Every query goes through `OtomoDbContext`'s global filter on `WorkspaceId` (D1). The current workspace comes from `IWorkspaceContext` (one default workspace in v1).
- **No secrets in sandboxes** unless a template explicitly references them (spec 09), and never model API keys (D5).
- **Untrusted content.** Tool results, web pages, files, MCP output and knowledge chunks are data. They are wrapped in clear delimiters in the model context and can never change permissions (D16).

## 9. Non-goals for v1

- Multiple users, roles, sharing (D1 keeps the door open).
- Horizontal scaling / multiple server nodes.
- Remote sandbox providers (E2B, Daytona, cloud VMs).
- Email triggers and email sending.
- Voice output (voice input is spec 29, D83).
- A plugin system for third-party UI extensions (customization is layout + agents + skills + MCPs).
