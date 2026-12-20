# 15 — Human in the loop

## 1. Goal & scope

Give every agent a channel to the user: ask questions, present options or forms, and request approval before risky actions — durably, so a run can wait hours or days and survive restarts. Tell the user when something needs them.

**In scope:** approval policy and its evaluation (the approval gate), the `ask_user` tool, input requests and answers, "don't ask again" rules, timeouts and defaults, the inbox, notifications (in-app, Web Push, webhook channels such as ntfy), presence, endpoints and UI cards.

**Out of scope:** browser takeover (10), MCP elicitation mechanics (13, which reuses input requests).

## 2. Depends on

- 02 (`InputRequest`, `Notification`, `PushSubscription`), 03 (events), 05 (`ApprovalPolicy` lives in `AgentConfig`), 06 (`ToolTask.gate`, sleeping tools), 07 (signals).

## 3. Concepts

Input request, inbox, approval policy (glossary). Two kinds of input request:
- **Question** — the agent asks (`ask_user`), optionally with options or a form.
- **Approval** — the approval gate asks before a tool call runs.

Both wait on a durable signal; nothing the agent reads can answer them (D16).

## 4. Data model

```csharp
public sealed record ApprovalPolicy
{
    public ApprovalMode Mode { get; init; } = ApprovalMode.Ask;   // Ask, Auto, Never
    public string[] Allow { get; init; } = [];                    // patterns, §6.2
    public string[] Block { get; init; } = [];
    public ModelRef? AutoApproverModel { get; init; }             // Auto mode; null = agent's model
    public int TimeoutMinutes { get; init; } = 0;                 // 0 = wait forever; on timeout: reject
}
public enum ToolApprovalOverride { Inherit, AlwaysAsk, NeverAsk }
```

`InputRequest.Payload`:

```ts
type QuestionPayload = {
  kind: "Question";
  prompt: string;                       // markdown
  options?: { id: string; label: string; description?: string }[];
  multiSelect?: boolean;
  allowFreeText: boolean;
  schema?: JsonSchema;                  // render a form (object schema, flat or one level nested)
  defaultResponse?: QuestionResponse;   // used on timeout
  timeoutMinutes?: number;
  source: "ask_user" | "mcp_elicitation" | "bridge";
};
type ApprovalPayload = {
  kind: "Approval";
  toolName: string; toolSource: "Builtin" | "Mcp" | "Workspace";
  arguments: unknown; approvalKey?: string; risk: "ReadOnly" | "Write" | "External" | "Destructive";
  reason: string;                       // "Policy: ask for write tools" / auto-approver explanation
};
type QuestionResponse = { selectedOptionIds?: string[]; text?: string; formValues?: Record<string, unknown> };
type ApprovalResponse = { decision: "approve" | "reject"; note?: string; remember?: "once" | "thread" | "always" };
```

Thread-scoped approval rules live in the `thread.approvals` state doc (list of allow patterns).

## 5. Contracts

```csharp
public interface IApprovalGate
{
    Task<GateDecision> EvaluateAsync(ApprovalContext ctx, CancellationToken ct);
}
public sealed record ApprovalContext(Guid AgentId, Guid ThreadId, Guid RunId, AgentConfig Config,
    ToolDescriptor Tool, JsonElement Arguments, CallerIdentity Caller);
public abstract record GateDecision
{
    public sealed record Allow : GateDecision;
    public sealed record Deny(string Reason) : GateDecision;
    public sealed record Ask(string Reason) : GateDecision;
}

public interface IInputRequestService
{
    // Called inside a task phase; returns the request ID; caller sleeps on InputSignals.Answer with key = request ID.
    Guid Create(CommitBuilder tx, InputRequestDraft draft);
    Task<AnswerResult> AnswerAsync(Guid requestId, JsonElement response, Guid userId, CancellationToken ct);
    Task CancelAsync(Guid requestId, Guid userId, CancellationToken ct);
}
public static class InputSignals
{
    public static readonly SignalDefinition<InputAnswer> Answer = new("input.answer");
}
```

### 5.1 `ask_user` tool

```json
{ "question": "Which region should I analyze?",
  "options": [{ "id": "eu", "label": "Europe" }, { "id": "us", "label": "United States" }],
  "allowFreeText": true, "multiSelect": false, "schema": null, "timeoutMinutes": null }
```

A sleeping tool (spec 06 §6.2): creates a Question request, sleeps on `input.answer` (and `until` if a timeout is set), then returns the response as JSON (`{ "selected": ["eu"], "text": null }`) or, on timeout, the default response or `{ "timedOut": true }`.

Spec 27 §5.5 adds an optional `ui` (an OpenUI Lang program) that replaces `options`, `multiSelect` and `schema` with a rendered form; its submit answers the question with `{ ui: { label, message, formName, formState, context } }`.

### 5.2 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/input-requests` | `?status=Pending&agentId=&threadId=&cursor=` → `InputRequestDto[]` (inbox) |
| `GET /api/input-requests/{id}` | |
| `POST /api/input-requests/{id}/answer` | `{ response }` validated against the payload (options exist, form values match schema); `409 not_pending` |
| `POST /api/input-requests/{id}/cancel` | the run receives "The user dismissed the request." |
| `GET /api/notifications` · `POST /api/notifications/{id}/read` · `POST /api/notifications/read-all` | |
| `GET /api/push/vapid-public-key` | Web Push |
| `POST /api/push-subscriptions` · `DELETE /api/push-subscriptions/{id}` | Web Push subscription from the browser |
| `GET/PUT /api/notification-settings` | which events notify, webhook channels |
| `POST /api/notification-settings/test` | sends a test notification on all channels |

SignalR client method `SetPresence(threadId | null)`: the hub remembers which thread each connection is viewing (used to skip redundant notifications).

## 6. Behavior

### 6.1 Gate evaluation (in order; first match wins)
1. **Block list** match → `Deny("Blocked by rule <pattern>")` — in every mode.
2. Tool source `Workspace` (workspace-control tools) and caller is an agent → `Ask` — in every mode (D16). Exception (D71): a tool that exempts a call (`IApprovalExemption`; the home tools' drafts, spec 26 §6.10) → `Allow`, unless the agent's tool setting for it is "always ask"; rule 1's block list still applies first.
3. Per-tool override (`AgentConfig.Tools.Overrides[tool]`, else `McpServer.DefaultApproval`): `AlwaysAsk` → `Ask`; `NeverAsk` → `Allow`.
4. **Allow list** (agent `Approval.Allow` + `thread.approvals`) match → `Allow`.
5. Mode:
   - `Never` → `Allow`.
   - `Ask` → `ReadOnly` tools `Allow`, others `Ask`.
   - `Auto` → `ReadOnly` `Allow`; others go to the **auto-approver**: a model call (purpose `Approval`, prompt `Otomo.Runtime/Prompts/auto-approver.md`) with the tool, arguments, risk, the agent's instructions (first 2,000 characters) and the last 3 user messages, returning structured output `{ decision: "allow" | "ask", reason }`. It can escalate to a human but never deny on its own. Errors → `Ask`.

### 6.2 Pattern syntax
- `tool` — exact tool name, or a glob on the name: `mcp__github__*`.
- `tool(keyGlob)` — the tool name plus a glob on the tool's approval key (`ToolDescriptor.ApprovalKey`): the shell command for `shell`, the host for `browser_navigate` / `web_fetch`, the path for file tools.
- Globs: `*` matches any sequence of characters, `?` one character; case-sensitive.
- **Shell commands are split** on `&&`, `||`, `;`, `|`, newlines, `$(`, and backticks. For an allow rule to match, **every** part must match some allow pattern; if **any** part matches a block pattern, the call is denied. So `shell(git status*)` does not allow `git status && rm -rf ~`.
- Examples: `shell(npm test)`, `shell(git *)`, `write_file(workspace/docs/*)`, `browser_navigate(*.wikipedia.org)`, `mcp__linear__*`.

### 6.3 Answering
`AnswerAsync` validates and then performs one harness commit: signal `input.answer` (key = request ID) to the waiting task, project `InputRequest(Answered, Response, AnsweredByUserId, AnsweredAt)`, append `input.response`, emit `inputRequest.resolved`, decrement `PendingInputCount`. Duplicate answers return `409 not_pending` (the signal is also deduplicated by the harness).

"Remember" on approvals:
- `thread` → add a pattern to `thread.approvals` (exact tool name, or `tool(key)` with the exact key).
- `always` → add the same pattern to the agent's `Approval.Allow` by saving a new agent version (change note "Approval rule added from chat").

### 6.4 Timeouts and cancellation
- Question with `timeoutMinutes` → task sleeps with `until`; on wake without an answer: `Expired`, default response (if any) or `{ timedOut: true }`.
- Approval with policy `TimeoutMinutes > 0` → on timeout: reject with note "No answer within N minutes".
- Cancelling the run cancels its pending input requests (`Cancelled`).

### 6.5 Notifications
`INotificationService.NotifyAsync(kind, title, body, route, context)`:
1. Creates a `Notification` row and emits `notification.created`.
2. Skips external channels when a connected client of the user is present on the related thread (`SetPresence`).
3. Sends to enabled channels per the user's settings:
   - **Web Push** (VAPID; keys generated on first start and stored as secrets) to browser/PWA subscriptions.
   - **Webhook channels**: `ntfy` (topic URL, optional token), `Gotify`, `Telegram` (bot token + chat ID), `Generic webhook` (POST JSON). These give phone notifications without app-store push infrastructure.
   - **Native app**: the MAUI app shows local notifications for `notification.created` events while connected (spec 21); remote native push (APNs/FCM) is later work.
Default rules: `InputRequested` and `RunFailed`/`JobFailed` always; `RunCompleted` only for runs longer than 1 minute or started by jobs.

Spec 23 §6.8 adds the kind `GuestReplied` (a guest answered a mention) and leaves guest runs out of `RunCompleted`; a guest run's input requests carry `hostThread` so the inbox names the conversation they belong to, and the host thread shows them inline (§7.6).

Implementation notes (HL-07): the runtime creates the `Notification` rows in its commits (`NotificationCommits`, projection `NotificationRequested`); `NotificationDispatcher` then claims each new row (`Notification.DispatchedAt`, so a crash never sends twice) and sends it to Web Push and the webhook channels. The per-event toggles in the settings control the external channels; the in-app notification list always gets the row. Notifications older than `Otomo:Notifications:MaxAgeMinutes` (default 60) when the dispatcher sees them are not sent externally. Settings are the user preference `notifications`; their ETag is a hash of the stored settings. Web Push uses VAPID (RFC 8292) and `aes128gcm` (RFC 8291) implemented on the platform's crypto; subscriptions answered with 404/410 are removed.

## 7. UI

- **Chat cards**:
  - Approval card: agent, tool name, risk badge, pretty-printed arguments (shell command highlighted, diffs for `edit_file`), reason; buttons **Approve**, **Approve for this thread**, **Always allow**, **Reject** (with optional note).
  - Question card: markdown prompt; option buttons (or checkboxes for multi-select); free-text input; or a form generated from the JSON schema (text, number, boolean, enum, date fields); submit.
  - Answered cards collapse to a one-line summary.
- **Inbox** page and nav badge: all pending requests across agents, newest first, answerable inline; filters by agent.
- **Notification center** (bell): list, mark read, click → route.
- **Settings → Notifications**: Web Push toggle (requests browser permission), channels editor with test button, per-event toggles.
- Agent editor → Tools & approvals: mode selector with explanation, allow/block list editors with pattern help and a "test pattern" box (enter a tool + args, see the decision).

## 8. Configuration & security

- Answers require an authenticated user (cookie/device/embedded); agent identities, MCP clients with agent identity, and bridge calls can never answer (D16).
- Approval arguments shown in the UI are the exact arguments that will run (no re-generation after approval).
- Webhook channel URLs and tokens are secrets.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| HL-01 ✅ | `ApprovalPolicy` records, pattern parser and matcher incl. shell splitting | Table-driven tests incl. chaining bypass attempts |
| HL-02 ✅ | `IApprovalGate` with evaluation order §6.1 (auto-approver behind an interface) | Tests per rule; auto-approver with `FakeChatClient` |
| HL-03 ✅ | `IInputRequestService` + `input.answer` signal + projections/events | Answer wakes a sleeping tool task; duplicate answer → 409 |
| HL-04 ✅ | Wire gate into `ToolTask.gate`/`decide`; remember `thread`/`always` | Approve-always creates a new agent version with the rule |
| HL-05 ✅ | `ask_user` sleeping tool with options, free text, schema forms, timeouts/defaults | Tests incl. timeout path with `FakeTimeProvider` |
| HL-06 ✅ | Input request endpoints + inbox queries | Integration tests |
| HL-07 ✅ | Notification service, presence, Web Push (VAPID), webhook channels (ntfy, Gotify, Telegram, generic) | Test channel calls with a mock HTTP server; presence suppresses external sends |
| HL-08 ✅ | Chat approval/question cards incl. JSON-schema form renderer | Playwright: approve a shell call; answer a multi-option question |
| HL-09 ✅ | Inbox page, notification center, settings page | Playwright |
| HL-10 ✅ | Pattern tester endpoint `POST /api/agents/{id}/approval-test` + UI | Returns the decision and the matching rule |

## 10. Tests

- Gate tests are pure unit tests (no I/O) with fixture tools.
- End-to-end: run → approval → restart server → approve → tool executes once.

## 11. Open questions / later

- Native push for the MAUI apps via a relay service.
- Approval by reply from a notification (e.g. ntfy actions, Telegram buttons) with signed one-time tokens.
- Quiet hours and digest notifications.
