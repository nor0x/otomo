# 06 — Native agent runtime

## 1. Goal & scope

Make native agents work: threads, submissions, the agent loop (model call → tool calls → model call ...), context assembly, the tool registry and the core built-in tools, streaming to the UI, steering, cancellation, limits, model fallback, compaction and thread titles. Everything runs as durable tasks (spec 07).

**In scope:** thread and run endpoints, `RunTask` and `ToolTask` definitions, `ISubmissionRouter` for threads, `ContextBuilder`, `IAgentTool` + `IToolRegistry`, built-in tools that need no other spec (`ask_user` hooks into 15, file/shell tools call 09's client), projections to `runs`/`run_steps`/`tool_calls`/`agent_runtime_states`, the run event stream.

**Out of scope:** the approval gate rules (15), sandbox internals (09), browser tools (10), knowledge retrieval (11), skills loading (12), MCP tools (13), artifacts (14), delegation (17), external CLI agents (08). Each of those plugs into the registry defined here.

## 2. Depends on

- 02, 03, 04, 05, 07 (`DH-01`–`DH-09`).

## 3. Concepts

Thread, entry, submission, run, step, tool, tool call (glossary). A **run** is one `RunTask`; each tool call is one child `ToolTask`.

## 4. Data model

Uses `AgentThread`, `Run`, `RunStep`, `ToolCall`, `AgentRuntimeState`, entry payloads from spec 02. Durable state:

```csharp
public sealed class RunState
{
    public Guid RunId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid AgentId { get; set; }
    public Guid AgentVersionId { get; set; }
    public int StepIndex { get; set; }
    public Guid? CurrentStepId { get; set; }
    public long? StreamingEntrySeq { get; set; }       // assistant entry being streamed in this step
    public List<Guid> PendingToolTaskIds { get; set; } = [];
    public int ModelAttempt { get; set; }               // index into [primary, ...fallbacks]
    public int OutputValidationAttempts { get; set; }
    public TimeSpan ActiveDuration { get; set; }        // excludes sleeping time
    public long CostMicroUsd { get; set; }
}

public sealed class ToolTaskState
{
    public Guid ToolCallId { get; set; }
    public Guid RunId { get; set; }
    public string ToolName { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";
    public bool ExecutionStarted { get; set; }          // intent committed
    public Guid? ApprovalRequestId { get; set; }
}
```

Conversation state docs used by the runtime: `thread.plan` (from `update_plan`), `thread.inbox` (steering messages not yet seen by the model).

## 5. Contracts

### 5.1 Endpoints

| Method & path | Request | Response |
|---|---|---|
| `GET /api/agents/{agentId}/threads` | `?archived=false&cursor=&limit=` | `ThreadDto[]` (`id, agentId, title, origin, pinned, lastEntryAt, activeRunId, archived`) |
| `POST /api/agents/{agentId}/threads` | `{ title? }` | `201 ThreadDto` |
| `POST /api/agents/{agentId}/submissions` | `{ requestId, text, attachments: fileId[], title? }` | `202 { threadId, submissionId, runId }` — creates a thread and submits |
| `GET /api/threads/{id}` | | `ThreadDto` + `activeRun` + `plan` |
| `PATCH /api/threads/{id}` | `{ title?, pinned? }` | `ThreadDto` |
| `POST /api/threads/{id}/archive`, `DELETE /api/threads/{id}` | | `204` (delete only when no active run) |
| `GET /api/threads/{id}/entries` | `?afterSeq=&beforeSeq=&limit=100` | `{ items: EntryDto[], hasMore }`; `EntryDto = { id, seq, type, state, runId, createdAt, payload }` |
| `POST /api/threads/{id}/submissions` | `{ requestId, text, attachments: fileId[], mode: "steer" \| "queue" }` | `202 { submissionId, runId, attachedToActiveRun }` |
| `GET /api/runs/{id}` | | `RunDto` with `steps[]` and `toolCalls[]` |
| `POST /api/runs/{id}/cancel` | `{ reason? }` | `202` |
| `POST /api/runs/{id}/retry` | `{ requestId }` | `202 { runId }` — resubmits the user message that started the run |
| `GET /api/agents/{agentId}/runs` | `?status=&cursor=` | `RunDto[]` (without steps) |

### 5.2 Submission routing (`ThreadSubmissionRouter : ISubmissionRouter`)

Submission types: `user.message`, `job.prompt`, `delegation.prompt`, `webhook.prompt`. For each:

1. Reject if the agent is disabled or archived (`agent_disabled`).
2. Append a `user.message` entry (with `SubmittedBy`).
3. If the thread has an active run (`thread.activeRun` state doc):
   - `mode = steer` (default for user messages): add the entry seq to the `thread.inbox` state doc; the active run picks it up before its next model call → `Attached`.
   - `mode = queue`: store in `thread.queue` state doc; started when the active run ends → `Attached`.
4. Otherwise: start a `RunTask` (`Tx.StartTask`), set `thread.activeRun`, project `Run(Status = Queued)` → `StartTask`.

Only one run is active per thread at any time. Different threads (also of the same agent) run in parallel.

Spec 23 §6.4 extends routing for mentions: a `user.message` submitted with `parseMentions: true` may address other agents as guests (`mention.prompt` submissions on their guest threads, run by the mention task, §6.5), and a host run addressed together with guests is deferred until they answered (`host.resume`).

### 5.3 Tools

```csharp
public interface IAgentTool
{
    ToolDescriptor Descriptor { get; }
    ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct);
}

public sealed record ToolDescriptor(
    string Name,                          // [a-z0-9_]{1,64}; MCP tools: mcp__<server>__<tool>
    string Description,
    JsonElement InputSchema,              // JSON Schema object
    ToolSource Source,
    ToolRisk Risk,                        // ReadOnly, Write, External, Destructive — used by spec 15
    ToolReplay Replay,                    // Safe, Interrupted
    ToolNeeds Needs,                      // flags: Sandbox, Browser, Knowledge, None
    Func<JsonElement, string?>? ApprovalKey = null); // e.g. the shell command, for allow/block patterns

public sealed record ToolInvocation(
    Guid ToolCallId, Guid RunId, Guid ThreadId, Guid AgentId, AgentConfig Config,
    JsonElement Arguments, IToolHost Host);

public interface IToolHost                // what a tool may use
{
    IServiceProvider Services { get; }
    Task<ISandboxSession> GetSandboxAsync(CancellationToken ct);   // spec 09; ensures running
    Task<T> MemoAsync<T>(string key, Func<CancellationToken, Task<T>> compute, CancellationToken ct);
    void ReportProgress(string message);                           // ephemeral event to UI
}

public sealed record ToolResult(ToolResultStatus Status, IReadOnlyList<ToolContent> Content)
{
    public static ToolResult Text(string text);
    public static ToolResult Json(object value);
    public static ToolResult Error(string code, string message);
}

public interface IToolProvider            // contributes tools for an agent; one per area (builtin, mcp, skills, ...)
{
    ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct);
}

public interface IToolRegistry
{
    /// Merges all IToolProviders, filters by config, environment (sandbox available?) and overrides.
    ValueTask<ToolSet> ResolveAsync(Guid agentId, AgentConfig config, CancellationToken ct);
}
```

Tools are exposed to the model with `AIFunctionFactory.CreateDeclaration(name, description, schema)` — declarations only, the runtime executes them (D3).

### 5.4 Built-in tool catalog

Defined in `Otomo.Runtime/Tools/Builtin`. `BuiltinTools.DefaultSet` = `ask_user`, `update_plan`, `wait`, `web_fetch`, `publish_artifact`, `request_secret` (spec 30). `BuiltinTools.SandboxSet` = `shell`, `read_file`, `write_file`, `edit_file`, `list_files`, `search_files`; the agent editor adds it to `EnabledBuiltins` when the user enables the sandbox. `ask_user` is always available, even if removed from the list.

| Tool | Args | Risk | Replay | Needs | Owner |
|---|---|---|---|---|---|
| `ask_user` | `{ question, options?: [{label, description?}], allowFreeText?, schema? }` | ReadOnly | Safe | — | 15 |
| `update_plan` | `{ items: [{ text, status: pending\|in_progress\|done }] }` | ReadOnly | Safe | — | 06 |
| `wait` | `{ minutes (1–10080), reason }` | ReadOnly | Safe | — | 06 |
| `web_fetch` | `{ url, format?: markdown\|text\|html, maxChars?, headers? }` | External | Safe | — | 06, 30 |
| `shell` | `{ command, cwd?, timeoutSeconds? (≤ 3600), background? }` | Write | Interrupted | Sandbox | 06 → 09 |
| `read_file` | `{ path, offset?, limit? }` | ReadOnly | Safe | Sandbox | 06 → 09 |
| `write_file` | `{ path, content }` | Write | Safe | Sandbox | 06 → 09 |
| `edit_file` | `{ path, oldText, newText, replaceAll? }` | Write | Interrupted | Sandbox | 06 → 09 |
| `list_files` | `{ path?, glob?, depth? }` | ReadOnly | Safe | Sandbox | 06 → 09 |
| `search_files` | `{ pattern, path?, glob?, maxResults? }` | ReadOnly | Safe | Sandbox | 06 → 09 |
| `publish_artifact` | spec 14 | ReadOnly (only creates an otomo artifact) | Safe | — | 14 |
| `request_secret` | spec 30 §5.1 | ReadOnly (asks the user; not gated) | Safe | — | 30 |
| `knowledge_search`, `knowledge_add` | spec 11 | ReadOnly / Write | Safe | Knowledge | 11 |
| `memory_recall`, `memory_remember`, `memory_update`, `memory_forget` | spec 31 | ReadOnly / Write (allowed by default) | Safe | — (the `Memory` config section) | 31 |
| `load_skill` | spec 12 | ReadOnly | Safe | — | 12 |
| `browser_*` | spec 10 | External | varies | Browser | 10 |
| `delegate_to_agent`, `get_agent_status` | spec 17 | External / ReadOnly | Safe | — | 17 |
| workspace-control tools | spec 17 | Destructive | Interrupted | — | 17 |

Built-in tool behaviors owned here:
- **`update_plan`** replaces the `thread.plan` state doc and emits `thread.updated`; the chat shows it as a checklist.
- **`wait`** ends the tool phase with `Sleep(until = now + minutes)`; the tool result is "waited N minutes". Lets agents poll slow things without holding resources.
- **`web_fetch`** runs in the server with `HttpClient`: only `http`/`https`, blocks private, loopback and link-local destinations after DNS resolution (SSRF guard), max 10 MB, 30 s timeout, converts HTML to markdown through xberg (`XbergConverter`), truncates to `maxChars` (default 20,000) with a note. `headers` (≤ 20) may use `{{secret:NAME}}` placeholders for session secrets (spec 30 §6.5).
- **File tools** resolve relative paths against `/home/agent/workspace`; outputs over `MaxToolResultChars` are truncated with `[truncated: N more characters; use offset/limit]`.
- **`shell`** returns `{ exitCode, stdout, stderr, durationMs, truncated }`; `background = true` returns a process ID immediately (the agent can read its output later with `shell` + `cat` of the log file sandboxd writes, documented in the tool description).

### 5.5 Context builder

```csharp
public interface IContextBuilder
{
    Task<ModelContext> BuildAsync(RunContext run, CancellationToken ct);
}
public sealed record ModelContext(IList<ChatMessage> Messages, ChatOptions Options, int EstimatedTokens);
```

Message layout (stable prefix first, for prompt caching):

1. **System message**, assembled from sections in this order, each wrapped in a markdown heading:
   1. otomo preamble (constant text in `Otomo.Runtime/Prompts/preamble.md`): role, how tools work, the untrusted-content rule (D16), how to ask the user, how to publish artifacts.
   2. Environment: date (day precision, in the workspace time zone), agent name, whether a sandbox exists and its workspace path `/home/agent/workspace`, browser mode, attached knowledge bases (name + description).
   3. Agent instructions, rendered with variables: `{{date}}`, `{{time}}`, `{{agent.name}}`, `{{user.name}}`, `{{workspace.name}}` and `AgentConfig.Variables`.
   4. Output contract of the output type (spec 14), if any.
   5. Skills index (spec 12): `- <name>: <description>` lines + "call load_skill to use one".
2. **History**: entries after the latest `compaction` entry, mapped:
   - `compaction` → a user message `[Summary of earlier conversation]\n<summary>` at the start.
   - `user.message` → user message. Image attachments become `DataContent` if the model supports vision; other attachments are copied into the sandbox at `uploads/<fileName>` (if any) and referenced by path, or inlined as text if they are text files under 100 KB and there is no sandbox.
   - `assistant.message` → assistant message with `TextContent` and `FunctionCallContent`s.
   - `tool.result` → tool message with `FunctionResultContent`, content wrapped as `<tool_output tool="name">…</tool_output>`, truncated to `MaxToolResultChars`.
   - `notice` → user message `[otomo] <text>`.
   - `input.request`/`input.response` → already represented by the `ask_user` call/result pair; skipped.
3. **Auto-retrieved knowledge** (if `Knowledge.AutoRetrieve`): one user message before the latest user message: `<knowledge source="...">…</knowledge>` blocks (spec 11).
4. **Plan**: if `thread.plan` exists, appended to the last user turn as `[Current plan]` checklist.

Spec 23 adds to this layout: a colleagues section after the skills index (§6.7), guest answers as `<agent_message>` blocks and a guest thread's `mention.context` in the history (§6.6), and one preamble paragraph on `<agent_message>`.

Spec 27 adds the "Interactive UI" section after the output contract when `AgentConfig.Ui.Inline` is on or the output kind is `openui` (§5.2), UI action messages as `<ui_action>` blocks in the history, and one preamble paragraph on `<ui_action>` (§6.4).

Spec 31 adds the `<memory>` block when `AgentConfig.Memory.Enabled`: one context message before the latest user message, next to auto-retrieved knowledge (§6.4 there), and lists `<memory>` in the preamble's untrusted-content rule with one paragraph on what to remember.

`ChatOptions`: tools from the `ToolSet`, `ToolMode = Auto`, model settings from `ModelSelection`, `AllowMultipleToolCalls = true`.

Token estimation: `Microsoft.ML.Tokenizers` (`o200k_base`) for all models (close enough for budgeting) plus 4 tokens per message overhead.

## 6. Behavior

### 6.1 `RunTask` (`otomo.run`, version 1)

Phases:

**`start`**
- Load agent version; project `Run(Status = Running, StartedAt)`, `AgentRuntimeState.ActiveRunCount + 1`.
- If the previous run on this thread used another agent version → append `notice(agent_config_changed)`.
- → `generate`.

**`generate`**
1. If `IsRerun` and `StreamingEntrySeq` is set: seal that entry as `Aborted` (keep its text), mark the step failed with `interrupted`, clear it.
2. Check cancellation and limits (§6.4). Exceeded → `finish` with the limit's error code.
3. Move `thread.inbox` messages into context (they are already entries; clear the inbox doc).
4. Build context. If `EstimatedTokens > CompactAtPercent` of the model's context window → `compact` phase first (then back to `generate`).
5. Create `RunStep` (project), open a `StreamingEntryWriter` for `assistant.message` (state `Streaming`), store its seq in state, `CommitNowAsync`.
6. Call `GetStreamingResponseAsync`. For each update: text/reasoning deltas → `writer.OnDelta` + `writer.Update`; function-call updates are accumulated.
7. On success: seal the entry (`Complete`), project `RunStep` usage, create one `ToolCall` row per function call (`Pending`), and start one child `ToolTask` per call (`Tx.StartChildTask`, priority = parent priority). Tool calls of one step run **sequentially in the order the model gave them**, so the run starts only the first child and keeps the rest in `PendingToolTaskIds`; `ReadOnly` + `Safe` calls are the exception and start together.
   - No tool calls → `finish`.
   - Otherwise → `WaitForChildren(tools)`.
8. On `ModelCallException`:
   - `ContextTooLong` → `compact` (once per step; second time → fail `context_too_long`).
   - `RateLimited` / `Unavailable` after retries → next model in `[Primary, ...Fallbacks]` (`ModelAttempt + 1`), append `notice(model_fallback)`, rerun `generate`; none left → fail `provider_unavailable`.
   - `QuotaExceeded` (the budget or credits behind the key are used up, spec 33 §6.4) → like `RateLimited` after retries, with its own notice text; none left → fail `provider_quota_exceeded` (not retryable).
   - `AuthFailed` → fail `provider_auth_failed`.
   - other → fail `model_error`.

**`tools`** (woken when the started children finish)
- Start the next pending tool task(s), or, when all of the step's tool calls are terminal → `generate` with `StepIndex + 1`.

**`compact`**
- Summarize all history entries except the last `KeepRecentTurns` user turns with the agent's model (purpose `Compaction`, prompt `Prompts/compaction.md`). Append a `compaction` entry. → `generate`.

**`finish`**
- If an output type is configured and validation (spec 14) fails and `OutputValidationAttempts < 2` → append `notice(output_invalid)` with the validator message as feedback, → `generate`.
- Project `Run(Status = Completed | Failed, CompletedAt, totals)`, update `AgentRuntimeState`, clear `thread.activeRun`.
- If `thread.queue` has messages → start the next `RunTask` for the first one.
- If this was the thread's first completed run and the title is empty → start a `TitleTask`.
- If the run had a user, added user messages and the agent has memory capture on → start `otomo.memory.capture` (spec 31 §6.5).
- Emit `run.status`, `agent.status`, `thread.updated`. Create a `RunCompleted`/`RunFailed` notification if the user is not watching (spec 15).

**Cancel** (`OnAbortAsync`): seal a streaming entry as `Aborted`, cancel children, mark pending tool calls `Cancelled`, project `Run(Status = Cancelled)`, clear `thread.activeRun`, start the next queued message.

### 6.2 `ToolTask` (`otomo.tool`, version 1)

**`gate`** — ask the approval gate (spec 15, `IApprovalGate.EvaluateAsync`):
- `Allow` → `execute`.
- `Deny(reason)` → append `tool.result(Denied, reason)`, project `ToolCall(Denied)` → complete.
- `Ask` → create `InputRequest(Approval)` (project + `input.request` entry + emit), project `ToolCall(AwaitingApproval)`, project `Run(WaitingForInput)`, → `Sleep(nextPhase: "decide", waits: new SignalWait("input.answer", <requestId>))` (spec 15 §5).

**`decide`** — read the `input.answer` signal from `ctx.WakeSignals` (or a timeout wake, spec 15 §6.4): approved → `execute`; rejected → `tool.result(Denied, user note)` → complete. Project `Run(Running)` again.

**`execute`**
1. If `ExecutionStarted` (this is a rerun after a crash during execution):
   - tool `Replay = Safe` → execute again.
   - `Interrupted` → append `tool.result(Interrupted, "The tool call was interrupted by a server restart; its effects are unknown. Check the state before retrying.")` → complete.
2. Else set `ExecutionStarted = true`, project `ToolCall(Running)`, `CommitNowAsync`.
3. Resolve the tool from the registry; missing → `tool.result(Error, tool_not_available)`.
4. Validate arguments against the input schema (`JsonSchema.Net`); invalid → `tool.result(Error, invalid_arguments, details)` (the model can correct itself).
5. Execute with a timeout (tool-specific, default 10 minutes) and the phase token. Exceptions → `tool.result(Error, tool_failed, message)`.
6. Append `tool.result`, project `ToolCall(Succeeded | Failed)` with `ResultPreview` → complete.

Special tools that sleep (`ask_user`, `wait`, `delegate_to_agent` with `Mode = Wait`) implement `ISleepingTool` and return a sleep request instead of a result; the tool task sleeps and a follow-up phase `resume` produces the result.

### 6.3 Thread titles
`TitleTask` (`otomo.title`): uses the workspace small task model, else its default model, else the agent's, with purpose `Title` and a short prompt: "Write a title of at most 6 words for this conversation." on the first user message and first assistant reply. Updates `AgentThread.Title` and emits `thread.updated`. The call asks for low reasoning effort (dropped for models without reasoning) and allows 200 output tokens, so reasoning models still have room for the title; only its first line is kept. **Fallback:** without any of these models, when the call fails or when the model answers with no title, the title is the first user message with its whitespace collapsed, cut at a word boundary to at most 60 characters, with "…" when cut, so a thread never stays untitled. A missing model is logged once as a warning (set a small task model); failed and empty calls are logged as warnings. A thread the user named keeps its name. The task runs once per thread, after its first completed run.

### 6.4 Limits
Checked at the start of each `generate`: `StepIndex >= MaxSteps` → fail `step_limit`; `ActiveDuration > MaxDurationMinutes` → fail `duration_limit`; `CostMicroUsd > MaxCostUsd` → fail `cost_limit`. Each failure appends an `error` entry explaining which limit was hit and how to raise it.

### 6.5 Agent status projection
`AgentRuntimeState.Status`: `Disabled` if the agent is disabled; `WaitingForInput` if `PendingInputCount > 0`; `Running` if `ActiveRunCount > 0`; `Error` if the last run failed within the last hour and no run succeeded since; else `Idle`. Recomputed in each projection that touches the counters.

## 7. UI

The chat UI is specified in spec 19 §6.3. This spec requires these behaviors from it:
- Render entries by type, live-update streaming entries from `entry.delta`, replace on `entry.updated`.
- Show tool calls as collapsible cards with status (from `toolCall.status`), arguments and result.
- A "Stop" button while a run is active (`POST /runs/{id}/cancel`).
- The composer stays enabled during a run: Enter = steer, a menu option = queue.
- Show the plan checklist from `update_plan`.
- On reconnect, refetch entries after the last seen seq.

## 8. Configuration & security

| Key | Default |
|---|---|
| `Otomo:Runtime:DefaultToolTimeoutMinutes` | 10 |
| `Otomo:Runtime:WebFetch:MaxBytes` | 10485760 |
| `Otomo:Runtime:WebFetch:AllowPrivateNetworks` | false |

Untrusted content (tool results, fetched pages, files) is wrapped in delimiters and the preamble tells the model it is data (D16). Tool arguments are validated against schemas before execution. File tool paths are resolved inside the sandbox only.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| RT-01 ✅ | Thread endpoints + `ThreadDto`/`EntryDto`, entries read API with paging | Integration tests |
| RT-02 ✅ | Projection handler for `Run`, `RunStep`, `ToolCall`, `AgentRuntimeState`, `AgentThread.LastEntryAt` | Projected rows match durable state after a scripted run |
| RT-03 ✅ | `ThreadSubmissionRouter` (steer / queue / start), submissions endpoints, idempotency | Test: same `requestId` twice → one entry, one run; steer during a run reaches the next model call |
| RT-04 ✅ | `IAgentTool`, `ToolDescriptor`, `IToolProvider`, `IToolRegistry` with filtering by config and environment | Test: sandbox tools are absent when the sandbox provider is `None` |
| RT-05 ✅ | `ContextBuilder` with all sections, variables, attachment handling, token estimate | Golden-file tests of rendered context for fixture threads |
| RT-06 ✅ | `RunTask` phases `start`, `generate`, `tools`, `finish` with streaming writer and `FakeChatClient` | Test: text-only run; run with two tool calls; tool calls run in order |
| RT-07 ✅ | `ToolTask` phases `gate` (with an always-allow gate stub until spec 15), `execute`, replay rules, argument validation, sleeping-tool support | Crash test: an `Interrupted` tool killed mid-execution yields an interrupted result; a `Safe` one reruns |
| RT-08 ✅ | Model errors: fallback chain, compaction on context-too-long, auth failure | Tests with `FakeChatClient` error scripts |
| RT-09 ✅ | Cancellation and limits | Test: cancel during streaming seals the entry as aborted and cancels tools |
| RT-10 ✅ | `compact` phase + `compaction` entry handling in context | Test: long fixture thread triggers compaction and the next context starts with the summary |
| RT-11 ✅ | Built-in tools: `update_plan`, `wait`, `web_fetch` (SSRF guard) | Tests incl. blocked `http://127.0.0.1` and DNS-rebinding style hostname resolving to a private IP |
| RT-12 ✅ | File and shell tools on top of the sandbox client (after 09 `SB-05`) | Tests with `FakeSandboxProvider` |
| RT-13 ✅ | `TitleTask`, notifications on completion/failure | Thread gets a title after the first run |
| RT-14 ✅ | Run endpoints: get, cancel, retry, list by agent | Integration tests |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- **IDs:** a run's ID is also its `otomo.run` task ID and its `Run.DurableTaskId`. The API generates it and sends it in the submission payload, so `POST …/submissions` can return it. A thread's conversation ID is the thread ID (spec 02).
- **Submission payload** (all four types): `{ text, attachments: FileRef[], mode?: Steer | Queue, runId, userId?, parentRunId? }`. Without `mode`, user messages steer and the other types queue. The type sets the run's origin and the message's `SubmittedBy`.
- **Routing:**
  - With an active run, `Steer` appends the `user.message` with the active run's ID and adds the entry ID to the `thread.inbox` doc; the result is `Attached`.
  - `Queue` (with an active run) appends the message with a new run ID, projects that `Run` as `Queued` and adds it to the `thread.queue` doc (`{ items: [{ runId, submissionId, entryId, origin, userId?, parentRunId? }] }`). `finish` starts the next queued run with that same ID.
  - Without an active run, the router starts the run task; the `thread.activeRun` doc names the running run.
  - Inbox and queue changes are guarded by the doc's version. A conflicting submission is rejected by the storage and retried by the API (up to 3 times).
  - Agents whose harness is not `Native` are rejected with `harness_not_supported` until spec 08.
- **Rejections:** `thread_not_found` (404), `agent_disabled` (409, also for archived agents), `unknown_submission_type`, `harness_not_supported`.
- **New thread with a message** (`POST /api/agents/{id}/submissions`): idempotent through a `thread.request:<requestId>` state doc in the agent's scope, created with "must not exist".
- **Context:**
  - Entries of runs queued behind the current run are left out. So is the `user.message` of a run that was cancelled before it started: another run's message that produced no entry.
  - A run's `user.message` is placed right before that run's first other entry. A steering message that arrived between a tool call and its result is moved after the results.
  - A tool call without a result gets the placeholder result `[no result: the call did not finish]`. A result whose call is not in the context is dropped.
  - `notice` entries are sent as `[otomo] <text>` user messages. `error`, `input.*`, `delegation` and `artifact.published` entries are not sent.
  - Tool output is wrapped as `<tool_output tool="name">…</tool_output>`. A result that is not `Ok` starts with `[status]`.
  - Tool call IDs sent to the model are otomo `ToolCall` IDs; the provider's ID is stored in `ProviderCallId`.
- **Steps:**
  - `generate` first appends the streaming `assistant.message` (and clears the inbox) in one commit, then commits the step state with `RunStepStarted`.
  - On a rerun, streaming entries of this task are sealed `Aborted` and the step is completed with finish reason `interrupted`.
  - Every step that got a `RunStep` row advances `StepIndex`, failed and interrupted ones too, so `(RunId, Index)` stays unique.
  - Finish reasons other than the model's: `error`, `interrupted`, `cancelled`.
- **Failed runs:** a run that fails (limits, model errors, `agent_not_found`) appends an `error` entry, ends its `Run` as `Failed` and *completes* its durable task. Only cancellation ends the task as `Cancelled`.
- **Model errors:**
  - `RateLimited` and `Unavailable` move to the next model in `[primary ?? workspace default, …fallbacks]` and append a `model_fallback` notice. When no model is left, the run fails with `provider_unavailable` (retryable).
  - `ContextTooLong` compacts once per step, then fails with `context_too_long`.
  - `AuthFailed` fails with `provider_auth_failed`; other errors fail with `model_error`.
- **Workspace images in messages** (`MessageImages`): an answer's markdown can show an image of the agent's workspace, as `![chart](chart.png)`, `/home/agent/workspace/chart.png` or its `file://` URL.
  - When the message is sealed `Complete`, the images are copied from the sandbox into otomo's files (`FileObject`, origin `ToolOutput`) and named in the payload's `Images`: the destination as the text has it, and the `FileRef`. The text itself does not change. The UI loads the copy from `/api/files/{id}` with its normal authorization, so showing a chat never starts a sandbox, and the image stays when the file changes or the sandbox is deleted.
  - The text is untrusted (D16). URLs, absolute paths outside the workspace, `~` and `..` (also percent-encoded) are never looked up, and a path that is or passes through a symbolic link is refused before the file is read. Images in code are left out.
  - The type comes from the bytes: PNG, JPEG, GIF or WebP, at most 10 MB each and 20 per message. What is missing, too large or something else is not copied and stays text. A sandbox that fails or takes longer than 30 seconds does not fail the run.
  - The copies are memoized per message, so a rerun stores no second file. External CLI agents do the same (spec 08), and a `guest.message` takes over the images of the guest's answer (spec 23).
- **Compaction:** the `thread.compaction` doc (`{ entryId, replacesThroughSeq }`) points at the latest `compaction` entry. Context loading starts after `replacesThroughSeq`. The summary call is memoized by its cut seq.
- **Tools:**
  - The gate's `Ask` decision results in `approval_unavailable` until spec 15 (HL-04).
  - Output contracts are not validated yet (spec 14). Knowledge is retrieved automatically since spec 11 (KN-07), memoized per step as `knowledge:<stepIndex>`.
  - Attachments are copied into the sandbox at `uploads/<file name>` (relative to the workspace; folders in the name are dropped) whenever a tool gets the sandbox (`IToolHost.GetSandboxAsync`); files already there with the same size are kept. The context names that path.
  - `toolCall.progress` (`{ toolCallId, runId, message }`, `thread:<id>`) is published directly, not through the outbox (see spec 03 §5.7).
  - Tool timeouts and active time use the injected `TimeProvider`.
- **`web_fetch`:**
  - Resolves names itself and blocks the host if *any* resolved address is private, loopback, link-local, CGNAT, benchmark, multicast or reserved (IPv4-mapped included). It connects only to the checked addresses, with no proxy, and follows at most 5 redirects, each checked again.
  - Error codes: `invalid_url`, `blocked_destination`, `fetch_timeout`, `fetch_failed`, `response_too_large`, `unsupported_content_type`, `html_conversion_unavailable`.
  - HTML is converted with xberg.
- **File and shell tools** (RT-12):
  - Sandbox errors (`file_not_found`, `ambiguous`, `not_found`, `cwd_not_found`, `sandbox_unavailable`, ...) become error results with sandboxd's error code, so the model can react.
  - `read_file`: `offset` is the first line (1-based) and `limit` a number of lines; files are read up to 10 MB; files with a NUL byte in the first 8 KB return `binary_file`. A partial read ends with `[lines a–b of n]`.
  - `shell`: stdout is cut to `MaxToolResultChars` and stderr to half of that, keeping the **end** (`[truncated: N earlier characters]` first), since errors and results come last; `timedOut` is added when the timeout killed the command. The tool timeout is 62 minutes, so sandboxd's command timeout (max 3600 s) always answers first. `background = true` returns `{ processId, pid, stdoutPath, stderrPath }` (`~/.otomo/proc/<processId>/stdout`).
  - `list_files` prints folders with `/` and files with their size, relative to the listed folder; `search_files` prints `path:line: text`. Both note truncation with a hint to narrow the query.
  - `write_file`'s and `edit_file`'s approval key is the path; `shell`'s is the command.
- **Notifications:** a failed run always notifies the workspace's members. A completed run notifies them when it was not started by a user, or when it was active for at least 1 minute.
- **Agent status:** the projection recomputes `AgentRuntimeState` and marks the agent. `AgentStatusBroadcaster` publishes `agent.status` after commits; each marked agent is published on two consecutive commit notifications, so the event always reflects the committed state.
- **Thread endpoints:**
  - `PATCH /api/threads/{id}` has no ETag (`AgentThread` has no concurrency stamp; title and pin are last-writer-wins).
  - Extra endpoint: `POST /api/threads/{id}/unarchive`.
  - `DELETE` returns `409 thread_busy` while a run or other task of the thread is open.
- **Thread list:** sorted by `lastEntryAt ?? createdAt`, newest first. `activeRunId` is the earliest run that has not ended.
- **Entries API:** `GET /api/threads/{id}/entries?afterSeq=&beforeSeq=&limit=` (default 100, max 500) returns `{ items, hasMore }`. Without `afterSeq` or `beforeSeq` it returns the latest page.
- **Run endpoints:**
  - Cancelling a queued run removes it from `thread.queue` and ends it `Cancelled`.
  - `POST /api/runs/{id}/retry` (`{ requestId }`) resubmits the run's `user.message` in `Queue` mode → `202 { runId }`.
- **UI (§7)** is built by spec 19; the endpoints and events it needs exist.

## 10. Tests

- `FakeChatClient` (spec 04) scripts: text chunks, tool calls, usage, errors.
- `FakeSandboxProvider` (spec 09) records exec calls and returns scripted output.
- End-to-end test: create agent → submit → stream → tool call → result → final answer, all against SQLite storage, then restart the harness mid-run and verify completion.

## 11. Open questions / later

- Parallel execution of independent write tools (opt-in per tool).
- Editing a past user message and branching the thread.
