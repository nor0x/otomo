# 08 — External CLI agents (subscriptions)

## 1. Goal & scope

Let an agent think with an official vendor CLI — **Claude Code** or **OpenAI Codex CLI** — running inside its sandbox, so the user can use an existing subscription (D4) or the vendor's own agent harness. otomo provides the sandbox, threads, durability, approvals (where the CLI allows), artifacts, logs and the UI around it.

**In scope:** `ExternalCliConfig`, CLI installation and sign-in status, the adapter interface, the Claude Code adapter (headless stream-JSON), the Codex adapter (`codex exec --json`), mapping CLI events to entries, durable runs with reattach after restart, routing Claude Code permission prompts into otomo approvals, passing instructions/skills/MCP to the CLI, the terms-of-service notice, the interactive terminal fallback.

**Out of scope:** extracting, copying or proxying subscription tokens (never — D4); otomo-side tool execution for these agents (the CLI runs its own tools), except the tools of otomo's MCP server: `publish_artifact`, `ask_user` and the browser tools (§6.5, D79).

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
| Install | `@anthropic-ai/claude-code` into `~/.local` (on the volume), side by side through the account helper (spec 28 §6.14) | `@openai/codex` into `~/.local`, the same way |
| Sign-in (terminal) | `claude auth login` | `codex login --device-auth` (device-code flow; works without a browser in the sandbox) |
| Credential file (existence check only) | `~/.claude/.credentials.json` (or the platform's documented location) | `~/.codex/auth.json` |
| API key alternative | env `ANTHROPIC_API_KEY` | env `CODEX_API_KEY` and `OPENAI_API_KEY` (both set; only on the CLI process) |
| Headless run | `claude -p --output-format stream-json --input-format stream-json --verbose [--resume <session>] [--model m] --append-system-prompt-file <file> --mcp-config <file> --permission-mode <default\|acceptEdits\|bypassPermissions> [--permission-prompt-tool mcp__otomo__permission_prompt]` | `codex exec --json --skip-git-repo-check --sandbox danger-full-access -c approval_policy="never" -c mcp_servers.otomo.… [-m model] [resume <session>] -` (the container is the sandbox) |
| Input | one stream-JSON `user` message on stdin | the prompt on stdin (`-`) |
| Output events | `system` (init: `session_id`, tools, model), `assistant` (content blocks: text, thinking, tool_use), `user` (tool_result blocks), `result` (success/error, usage, `total_cost_usd`, `session_id`) | JSONL: `thread.started` (thread ID), `turn.started`, `item.started`/`item.updated`/`item.completed` (agent_message, reasoning, command_execution, file_change, mcp_tool_call, web_search, todo_list), `turn.completed` (usage), `turn.failed`, `error` |
| Instructions | `--append-system-prompt-file` with a file in the run's folder | written to `~/.codex/AGENTS.md` before the run |
| Skills | synced to `~/.claude/skills/<name>/` | synced to `~/.agents/skills/<name>/` (the folder Codex reads skills from) |
| otomo MCP server | `--mcp-config` JSON in the run's folder pointing at the host bridge URL, with the `X-Otomo-Run` header | `-c mcp_servers.otomo.url=…` and `-c mcp_servers.otomo.http_headers=…` overrides per run (not `config.toml`, §9.1) |

> **Implementer note:** CLI flags and event shapes change between releases (this table: Claude Code 2.1.346, Codex CLI 0.177.4, see §9.1). Before implementing each adapter, read the CLI's current documentation (`claude --help`, Claude Code headless/SDK docs; `codex exec --help`, Codex non-interactive docs) and adjust this table. Keep parsing tolerant: unknown event types become `external.event` entries, never errors.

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

When the agent's browser is on (`browser.mode` not `Off`), otomo's MCP server also offers the browser tools of spec 10 §5.2 to the CLI (D79), and the preamble names them. They run the native tool code against the sandbox browser, with the agent's lease, the live view and the approval rules of spec 10; `browser_screenshot` answers with an MCP image block. Claude Code is started with `--allowedTools mcp__otomo` (except in `bypassPermissions`), because otomo's server approves its own tools.

### 6.6 Terminal fallback
The thread header shows "Open in terminal" for external agents: it opens a terminal session in the sandbox running `claude --resume <sessionId>` / `codex resume <sessionId>` interactively. Work done there is not mirrored into the otomo thread in v1; a notice says so.

## 7. UI

- Agent editor → Harness section: CLI picker, model field, auth mode (Subscription / API key + secret picker), permission mode, status card (Installed vX.Y / Not installed [Install], Signed in / Not signed in [Sign in]), and the **terms-of-service notice** (§8).
- Agent editor → Model section, while the draft's harness is an external CLI: a notice names the CLI and the model set in the Harness section (or the CLI's default), links there, and says what the section's model is still used for. That is the auto-approver (spec 15 §6.1, when `Approval.AutoApproverModel` is not set) and conversation titles (when the workspace has neither a small task nor a default model). The model picker is labeled "Side-task model"; fallbacks, reasoning effort, temperature and max output tokens are not used by these agents and are collapsed.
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
| EH-01 ✅ | `ExternalCliConfig`, validation (requires sandbox), router branch to `ExternalCliRunTask` | Config round-trips; validation errors per spec 05 §6.1 |
| EH-02 ✅ | Adapter interface, status checks (version, credential existence), install action | Test with `FakeSandboxProvider`: missing file → not signed in; file present → signed in, content never requested |
| EH-03 ✅ | Sign-in flow: open terminal session with the login command, re-check on close | Manual test with a real CLI; automated test asserts the terminal command |
| EH-04 ✅ | `ExternalCliRunTask` phases, process launch, output streaming with offsets, reattach on rerun | Crash test: kill the harness during `stream`; after restart no second process starts and entries continue without duplicates |
| EH-05 ✅ | Claude Code adapter: args, stream-JSON input, event parsing and mapping | Golden tests with recorded stream-JSON transcripts in `tests/fixtures/claude-code/` |
| EH-06 ✅ | Codex adapter: args, JSONL parsing and mapping, `AGENTS.md` + `config.toml` writing | Golden tests with recorded transcripts in `tests/fixtures/codex/` |
| EH-07 ✅ | Skills and otomo MCP config sync into the CLI's folders | Files appear in the sandbox before launch |
| EH-08 ✅ | `permission_prompt` MCP tool → approvals round trip (Claude Code) | Integration test with a fake CLI script that calls the tool |
| EH-09 ✅ | Cancellation, usage records, `ExternalSessionId` resume | Second message in a thread passes `--resume <id>` |
| EH-10 ✅ | UI: harness section, status card, install/sign-in buttons, ToS acknowledgment, terminal fallback button | Playwright with a fake adapter |
| EH-11 ✅ | Browser tools on otomo's MCP server for external CLI agents; `--allowedTools mcp__otomo`; preamble (D79) | Tests: listed only with the browser on; a call drives the sandbox browser with the lease; approval keys and `browser_evaluate` asking apply; screenshot as an image block; Claude Code args |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- **CLI versions.** The adapters, the §5 table and the hand-written fixtures in `tests/fixtures/claude-code/` and `tests/fixtures/codex/` follow the documented flags and event shapes of **Claude Code 2.1.346** and **Codex CLI 0.177.4**. The fixtures are written from the documentation, not recorded from a live CLI (no vendor accounts in development or CI); their READMEs say so.
- **Router seam.** `ThreadSubmissionRouter` starts runs through `IExternalRunStarter` (registered by `Otomo.ExternalHarness`); both run tasks finish through the shared `RunFinalizer` (run projection, run status event, next queued message, notifications, telemetry).
- **Run state.** Instead of `OpenEntrySeqs`, the state holds one `Open` entry (CLI message ID, entry ID, seq, text, reasoning, tool call refs): both CLIs stream one message at a time, and a new message ID seals the previous one. After a crash the seq of an entry committed without its seq in the state is resolved by its entry ID.
- **Launch.** `launch` commits a launch intent before starting the process and the `ProcessId` right after; the process is named `otomo-run-<runId>`, so a rerun that crashed between the two finds it by name instead of starting a second one. stdin is written by sandboxd and then closed.
- **Session ID.** The vendor session ID is saved to `AgentThread.ExternalSessionId` as soon as the CLI reports it (`ExternalSessionSaved`), not only in `finish`, so a run that fails later can still be resumed.
- **Usage.** One `RunStep` per external run; the `UsageRecord` is projected once in `finish` (`ExternalUsageRecorded`). Claude Code's input tokens are `input + cache_creation_input + cache_read_input` (cached = `cache_read_input`). The model ID is `claude-code:<model>` / `codex:<model>` (`default` when the CLI's default model is used).
- **Errors.** Not-ready runs fail in `start` with an `error` entry whose `action` is `install`, `signIn` or `acknowledgeTerms`. A non-zero exit without a result fails with `external_cli_failed` and the stderr tail (at most 4 KB; an API key is redacted); a process that disappears fails with `external_cli_process_lost`. The same CLI error reported twice (e.g. an error event and then the result) gives one `error` entry. Non-JSON output lines and unknown events become `external.event` entries (events over 16 KB are reduced to type and size).
- **Attachments** of the message are copied into the agent's workspace at `uploads/<name>` in `start` (as for native agents, spec 06 §9.1), and the prompt ends with a list of their absolute paths, types and sizes, so the CLI opens them with its own file tools (Claude Code's `Read` shows images). A file that no longer exists, or a copy that fails, gives an `external_cli_attachments` warning notice; the run goes on.
- **Images in tool results** (issue 33). The adapters keep the image blocks of a tool result (Claude Code's `source` blocks, MCP image blocks in Codex's `mcp_tool_call`) and the file Claude Code names in a text block of its own (`[Image: source: <path>]`; right after an image block it is the same image, used when the block has no data). `stream` stores each one as a `FileObject` (origin `ToolOutput`, once per image through `MemoAsync`) before it commits the result, so the entry has image content that `GET /api/files/{id}` serves, also when the sandbox is gone; no endpoint takes a path from tool output. PNG, JPEG, GIF and WebP by their bytes, at most 10 MB each and 20 per result; files are read only from the workspace and `~/.claude/projects/**/tool-results/`, never through a symbolic link. An image that cannot be stored stays its text placeholder.
- **Workspace images in messages** are copied when the CLI's message is sealed, in `stream` or `finish`, by the rules of spec 06 §9.1.
- **Terms acknowledgment** is stored on the agent (`Agent.ExternalCliTermsAcknowledgedAt`); until it is set, runs fail with `external_cli_terms_required` (action `acknowledgeTerms`).
- **Codex MCP config** is passed as `-c` overrides per run instead of writing `~/.codex/config.toml`: the `X-Otomo-Run` header differs per run, and the user's own `config.toml` stays untouched. Codex skills go to `~/.agents/skills/`. Skills of both CLIs are synced with spec 12's skill sync into the CLI's folder, with the manifest `.otomo-skills.json` there, so skills the user put there themselves stay.
- **Permission prompts.** `permission_prompt` is a tool of otomo's MCP server for agent identities. It answers only during a run of an external CLI agent (otherwise it denies). The CLI's tool is described for the approval policy as `cli.<Tool>` (risk: read-only for `Read`, `Glob`, `Grep`, `LS`, `WebSearch`, `WebFetch`, `TodoWrite`, `Task`, …; external for `mcp__*`; write otherwise; approval key: the command of `Bash`, the path of file tools, the host of `WebFetch`). Approval patterns therefore accept `.` in tool names (`cli.Bash(git *)`, `cli.*`). The prompts of a run live in the run-scoped state doc `external.permissions` (tool use ID → request ID and decision): a repeated prompt for the same tool use gets the decision without asking again, or re-links to its open request after a server restart. The run's end cancels prompts that still wait. "Remember" saves the exact key, as for native calls (spec 15 §6.4): `cli.Bash(git status)`, not `cli.Bash`. The answer is `{"behavior":"allow","updatedInput":<input>}` or `{"behavior":"deny","message":…}`, as the result's only content: one text block and no `structuredContent` (Claude Code 2.1.346 rejects any other result as invalid and does not run the tool).
- **API key in output.** With `Auth = ApiKey`, the key is replaced with `[redacted]` in every stdout line before it is mapped and in the stderr tail, so a CLI that echoes it cannot put it into entries, tool results or traces.
- **Active duration.** The run's active time is measured with the injected `TimeProvider` (deterministic in tests, as for native runs).
- **Endpoints.** `POST /api/agents/{id}/external-cli/acknowledge-terms` sets the acknowledgment once (`200`, the status with `termsAcknowledgedAt`). `POST /api/threads/{id}/external-terminal` (`202`, a terminal launch) opens the thread's session (`cd /home/agent/workspace && <resume command>`) in a terminal named `cli-<id suffix>`; it answers `409 run_active` while a run of the thread is queued, running or waiting, so the CLI never runs twice on one session.
- **Feature flag.** `features.externalCli` follows the sandbox engine: external CLI agents are available wherever sandboxes are.
- **UI.** The Harness section, status card (Check, Install with its output, Sign in in a terminal dialog; the card checks again when the dialog closes) and the terms notice are in the agent editor; error entries with an `action` link to that section; `external.event` entries show as a collapsed JSON text block; the thread header's model badge shows `<cli>:<model>`. "Open in terminal" is a header button and an item of the thread menu (the only place on phones).
- **Browser tools (EH-11, D79).** `McpBrowserTools` wraps the native `BrowserTool`s as tools of otomo's MCP server. Unlike the fixed tools, they are offered per call: the list and the call both read the agent's current config, so turning the browser off takes them away at once (`tool_not_available`). Arguments are checked against the tool's schema first (`invalid_arguments`). The call runs outside a durable task: `MemoAsync` just runs, and an interrupted call is not rerun (the CLI sees a failed call). Image results become MCP image blocks with the stored file's bytes. Approval requests carry the approval key. Tests: `McpBrowserToolTests` (offered only with the browser on and never to users; navigate in the agent's mode; screenshot as an image block and a stored file; schema and URL errors; allow rules by host, host block lists for navigate and tabs, `browser_evaluate` asking over an allow rule; `browser_taken_over` while the user drives), the Claude Code args in `ExternalAdapterGoldenTests` and the preamble in `ExternalRunTests`.
- **Fake CLIs.** `tests/fixtures/fake-cli/fake-claude.sh` and `fake-codex.sh` replay transcripts in real (Docker) sandboxes. For Playwright, the fake sandbox emulates both CLIs (`FakeCliEmulator`, enabled by `Otomo:Testing:FakeCliDir`, which only `scripts/e2e-server.sh` sets): the install command creates a marker, `--version` answers, the sign-in terminal writes a placeholder credential file, and a run replays `tests/fixtures/fake-cli/e2e/claude.jsonl` / `codex.jsonl`.
- **Native tools on the bridge (D85).** otomo's MCP server offers these agents the otomo tools a native agent with the same config has (workspace control and home tools, knowledge, the agent's MCP servers, delegation; `McpWorkspaceTools`, `McpRuntimeTools`), minus those the CLI has itself, during their runs. The preamble says so. Both CLIs let otomo's MCP calls run for 24 hours (`MCP_TOOL_TIMEOUT`, `mcp_servers.otomo.tool_timeout_sec`); otomo ends a registry or browser tool that hangs after the tool's own timeout, as a tool task does (`tool_timeout`).

## 10. Tests

- A **fake CLI** (`tests/fixtures/fake-cli/fake-claude.sh`, `fake-codex.sh`) that replays a recorded transcript to stdout, used in sandbox integration tests so CI needs no vendor accounts.
- Live tests against the real CLIs are manual (documented checklist in this spec's folder when implemented).

## 11. Open questions / later

- Codex `app-server` (JSON-RPC) for real approval routing and richer events.
- Gemini CLI and other agents that speak the Agent Client Protocol (ACP) — an ACP adapter would cover several CLIs at once.
- Mirroring interactive terminal sessions back into the thread by reading the CLI's local session logs.
- Signing in once for many agents, plan limits and costs: spec 28 (CLI accounts, D80, D81).
- Mistral's Vibe CLI as a third CLI (`ExternalCliKind.Vibe`), key only, `AskOtomo` as for Codex: spec 33 §6.5–6.11 (D93).
