# 08 — External CLI agents (subscriptions)

## 1. Goal & scope

Let an agent think with an official vendor CLI — **Claude Code** or **OpenAI Codex CLI** — running inside its sandbox, so the user can use an existing subscription (D4) or the vendor's own agent harness. otomo provides the sandbox, threads, durability, approvals (where the CLI allows), artifacts, logs and the UI around it.

**In scope:** `ExternalCliConfig`, CLI installation and sign-in status, the adapter interface, the Claude Code adapter (headless stream-JSON), the Codex adapter (`codex exec --json`), mapping CLI events to entries, durable runs with reattach after restart, routing Claude Code permission prompts into otomo approvals, passing instructions/skills/MCP to the CLI, the terms-of-service notice, the interactive terminal fallback.

**Out of scope:** extracting, copying or proxying subscription tokens (never — D4); otomo-side tool execution for these agents (the CLI runs its own tools).

## 2. Depends on

- 05, 06 (`RT-01`–`RT-03`), 07, 09 (`SB-01`–`SB-08`, including processes and the host bridge), 13 (`MC-07`, otomo MCP server) for permission prompts and artifact publishing, 15 for approvals.

## 3. Concepts

- **External CLI agent**: `Agent.HarnessKind = ExternalCli`.
- **Vendor session**: the CLI's own conversation ID; stored on `AgentThread.ExternalSessionId`, so each otomo thread maps to one CLI session and can resume it.
- **Sign-in**: done by the user inside the sandbox terminal with the CLI's own login command. otomo only checks whether a credential file **exists**; it never reads it.

## 4. Data model

```csharp
public sealed record ExternalCliConfig
{
    public ExternalCliKind Cli { get; init; }              // ClaudeCode, Codex
    public string? Model { get; init; }                     // passed to the CLI's --model; null = CLI default
    public string? CliVersion { get; init; }                // npm version pin; null = latest at install
    public ExternalCliAuth Auth { get; init; } = ExternalCliAuth.Subscription; // Subscription, ApiKey
    public Guid? ApiKeySecretId { get; init; }              // only when Auth = ApiKey
    public ExternalPermissionMode PermissionMode { get; init; } = ExternalPermissionMode.AskOtomo;
        // AskOtomo (route prompts to otomo approvals where the CLI supports it), AcceptEdits, BypassAll
    public string[] ExtraArgs { get; init; } = [];
}
```

Run state:

```csharp
public sealed class ExternalRunState
{
    public Guid RunId { get; set; } public Guid ThreadId { get; set; } public Guid AgentId { get; set; }
    public string? ProcessId { get; set; }          // sandboxd process ID
    public long OutputOffset { get; set; }          // bytes of stdout already mapped
    public string? SessionId { get; set; }
    public Dictionary<string, long> OpenEntrySeqs { get; set; } = []; // CLI message ID → streaming entry seq
}
```

## 5. Contracts

```csharp
public interface IExternalCliAdapter
{
    ExternalCliKind Kind { get; }
    CliInstallSpec Install { get; }                                  // npm package, binary name, credential paths
    Task<CliStatus> GetStatusAsync(ISandboxSession sandbox, CancellationToken ct); // installed? version? signed in?
    ProcessStartSpec BuildStart(ExternalRunContext ctx);              // command, args, env, cwd, stdin content
    IAsyncEnumerable<CliEvent> ParseAsync(Stream stdout, CancellationToken ct); // one JSON object per line
    void Map(CliEvent evt, ExternalMappingContext map);               // → entries, usage, session ID, completion
}
```

| | Claude Code | Codex CLI |
|---|---|---|
| Install | `npm install -g @anthropic-ai/claude-code` into `~/.local` (on the volume) | `npm install -g @openai/codex` into `~/.local` |
| Sign-in (terminal) | `claude` then `/login` | `codex login` (device-code flow if available) |
| Credential file (existence check only) | `~/.claude/.credentials.json` (or the platform's documented location) | `~/.codex/auth.json` |
| API key alternative | env `ANTHROPIC_API_KEY` | env `OPENAI_API_KEY` |
| Headless run | `claude -p --output-format stream-json --input-format stream-json --verbose [--resume <session>] [--model m] --append-system-prompt <instructions> --mcp-config <file> --permission-mode <mode> [--permission-prompt-tool mcp__otomo__permission_prompt]` | `codex exec --json [resume <session>] [-m model] --skip-git-repo-check` with approval policy `never` and sandbox mode `danger-full-access` (the container is the sandbox) |
| Input | one stream-JSON `user` message on stdin | prompt as argument or stdin |
| Output events | `system` (init: `session_id`, tools, model), `assistant` (content blocks: text, thinking, tool_use), `user` (tool_result blocks), `result` (success/error, usage, `total_cost_usd`, `session_id`) | JSONL: `thread.started` (thread ID), `turn.started`, `item.started`/`item.updated`/`item.completed` (agent_message, reasoning, command_execution, file_change, mcp_tool_call, web_search, todo_list), `turn.completed` (usage), `turn.failed`, `error` |
| Instructions | `--append-system-prompt` | written to `~/.codex/AGENTS.md` before the run |
| Skills | synced to `~/.claude/skills/<name>/` | synced to the CLI's skills folder if supported, otherwise listed in `AGENTS.md` |
| otomo MCP server | `--mcp-config` JSON pointing at the host bridge URL | `~/.codex/config.toml` `[mcp_servers.otomo]` |

> **Implementer note:** CLI flags and event shapes change between releases. Before implementing each adapter, read the CLI's current documentation (`claude --help`, Claude Code headless/SDK docs; `codex exec --help`, Codex non-interactive docs) and adjust this table. Keep parsing tolerant: unknown event types become `external.event` entries, never errors.

## 6. Behavior

### 6.1 Setup and sign-in
1. When an external agent's sandbox is first provisioned (or on "Check status"), the adapter's `GetStatusAsync` runs `<cli> --version` and checks the credential file's existence through sandboxd (`stat`, not read).
2. Not installed → the UI offers "Install" (runs the install command through sandboxd as a process, streams output to a terminal panel). Templates can preinstall the CLI to skip this.
3. Not signed in (and `Auth = Subscription`) → the UI shows "Sign in", which opens a terminal session in the sandbox running the CLI's login command. The user completes the vendor flow there. otomo re-checks status when the terminal closes.
4. `Auth = ApiKey` → the secret is injected as an environment variable **only into this CLI process** (not the sandbox's global environment). This is the one place a model API key enters a sandbox; the editor shows a warning.

### 6.2 `ExternalCliRunTask` (`otomo.external-run`, version 1)
Submissions to external agents are routed to this task instead of `RunTask` (same router, branch on `HarnessKind`). Steering is not supported: messages sent during a run are always queued.

**`start`** — project `Run(Running)`; ensure sandbox running; status check (fail `external_cli_not_installed` / `external_cli_not_signed_in` with an `error` entry whose payload includes an action hint for the UI); write instructions/skills/MCP config files; → `launch`.

**`launch`** — `BuildStart` → `POST /v1/processes` on sandboxd with stdout/stderr captured to files in the sandbox (`/home/agent/.otomo/proc/<id>/`). Store `ProcessId`, `CommitNowAsync`. → `stream`.

**`stream`**
- Read stdout from `OutputOffset` through sandboxd (`GET /v1/processes/{id}/output?stream=stdout&offset=N&follow=true`), parse lines, map events, commit entries; advance `OutputOffset` in the same commits (at most every 100 ms).
- Because sandboxd keeps the process and its output files alive independent of the server connection, **a server restart reattaches**: on rerun the phase continues reading from the stored offset. The process is never started twice (`ProcessId` already set).
- If the process is gone and its output is complete → map remaining lines.
- When the CLI reports turn completion (`result` / `turn.completed` / process exit): → `finish`.

**`finish`** — save `SessionId` to `AgentThread.ExternalSessionId`; write a `UsageRecord` (tokens; cost from `total_cost_usd` if reported, `Purpose = Chat`, `ConnectionId = Guid.Empty`, `ModelId = "<cli>:<model>"`); project `Run(Completed | Failed)`; next queued message as in spec 06.

**Cancel** — sandboxd `POST /v1/processes/{id}/signal` `SIGINT`, then `SIGKILL` after 10 s; seal open entries as aborted; `Run(Cancelled)`.

### 6.3 Mapping
- Text blocks / `agent_message` → `assistant.message` entries (streamed when the CLI emits partial messages, otherwise appended whole).
- Tool use / `command_execution` / `file_change` / `mcp_tool_call` → `assistant.message` tool call refs + `ToolCall` rows with `Source = Builtin` and a name prefixed `cli.` (e.g. `cli.Bash`, `cli.command_execution`), status from the CLI; the matching result → `tool.result`.
- Thinking / reasoning → `Reasoning` field of the assistant entry.
- `todo_list` → `thread.plan` state doc (same UI as `update_plan`).
- Errors → `error` entry with the CLI's message.

### 6.4 Approvals (Claude Code)
With `PermissionMode = AskOtomo`, Claude Code is started with `--permission-prompt-tool mcp__otomo__permission_prompt`. That MCP tool (spec 13, reached from the sandbox through the sandbox host bridge, spec 09 §5.4) creates an `InputRequest(Approval)` with the tool name and input, waits for the user's answer (blocking the MCP call, with the request ID kept in the run's state so a restart re-links it), and returns the allow/deny JSON shape the CLI expects. For Codex, v1 uses approval policy `never` (the container is the boundary); `AskOtomo` falls back to `AcceptEdits` semantics with a notice.

### 6.5 Artifacts
Both CLIs get the otomo MCP server, whose `publish_artifact` tool (spec 14) publishes files from the sandbox workspace. The preamble appended to the instructions tells the CLI to use it for deliverables.

### 6.6 Terminal fallback
The thread header shows "Open in terminal" for external agents: it opens a terminal session in the sandbox running `claude --resume <sessionId>` / `codex resume <sessionId>` interactively. Work done there is not mirrored into the otomo thread in v1; a notice says so.

## 7. UI

- Agent editor → Harness section: CLI picker, model field, auth mode (Subscription / API key + secret picker), permission mode, status card (Installed vX.Y / Not installed [Install], Signed in / Not signed in [Sign in]), and the **terms-of-service notice** (§8).
- Chat: same as native agents; tool cards are labeled with the CLI's tool names; cost shown from the CLI's report.

## 8. Configuration & security

**Terms-of-service notice** (shown in the editor and in the docs, must be acknowledged once per agent):

> This agent runs the vendor's official CLI inside your sandbox. When you sign in with a subscription, you are using that vendor's product directly under their terms. Some vendors (for example Anthropic since February 2026) only allow subscription logins in their own apps, and their terms can change. You are responsible for checking that your use complies. otomo never reads, stores or transmits your subscription credentials.

- otomo never reads credential files, never copies them out of the sandbox, never logs CLI environment variables.
- Exports and backups of agent packages exclude sandbox volumes (credentials live there). Volume backups (spec 20) warn that they contain CLI credentials.
- `BypassAll` permission mode shows a warning; the sandbox container is the only boundary then.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| EH-01 | `ExternalCliConfig`, validation (requires sandbox), router branch to `ExternalCliRunTask` | Config round-trips; validation errors per spec 05 §6.1 |
| EH-02 | Adapter interface, status checks (version, credential existence), install action | Test with `FakeSandboxProvider`: missing file → not signed in; file present → signed in, content never requested |
| EH-03 | Sign-in flow: open terminal session with the login command, re-check on close | Manual test with a real CLI; automated test asserts the terminal command |
| EH-04 | `ExternalCliRunTask` phases, process launch, output streaming with offsets, reattach on rerun | Crash test: kill the harness during `stream`; after restart no second process starts and entries continue without duplicates |
| EH-05 | Claude Code adapter: args, stream-JSON input, event parsing and mapping | Golden tests with recorded stream-JSON transcripts in `tests/fixtures/claude-code/` |
| EH-06 | Codex adapter: args, JSONL parsing and mapping, `AGENTS.md` + `config.toml` writing | Golden tests with recorded transcripts in `tests/fixtures/codex/` |
| EH-07 | Skills and otomo MCP config sync into the CLI's folders | Files appear in the sandbox before launch |
| EH-08 | `permission_prompt` MCP tool → approvals round trip (Claude Code) | Integration test with a fake CLI script that calls the tool |
| EH-09 | Cancellation, usage records, `ExternalSessionId` resume | Second message in a thread passes `--resume <id>` |
| EH-10 | UI: harness section, status card, install/sign-in buttons, ToS acknowledgment, terminal fallback button | Playwright with a fake adapter |

## 10. Tests

- A **fake CLI** (`tests/fixtures/fake-cli/fake-claude.sh`, `fake-codex.sh`) that replays a recorded transcript to stdout, used in sandbox integration tests so CI needs no vendor accounts.
- Live tests against the real CLIs are manual (documented checklist in this spec's folder when implemented).

## 11. Open questions / later

- Codex `app-server` (JSON-RPC) for real approval routing and richer events.
- Gemini CLI and other agents that speak the Agent Client Protocol (ACP) — an ACP adapter would cover several CLIs at once.
- Mirroring interactive terminal sessions back into the thread by reading the CLI's local session logs.
