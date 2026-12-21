# 17 — Orchestration & workspace status

## 1. Goal & scope

Make the workspace aware of its agents: collect live status, let agents ask about other agents, delegate work to them (subagents), run commands in another agent's sandbox when allowed, and — when the user enables it — change the workspace itself (create agents, jobs, skills, layout) through approval-gated workspace-control tools.

**In scope:** the agent status registry and workspace status API/events, `get_agent_status`, `delegate_to_agent` (wait and async), child runs and threads, depth and cycle limits, `exec_in_agent_sandbox`, workspace-control tools (also served by the otomo MCP server), and the workspace overview UI.

**Out of scope:** multi-step workflow engines (graphs of agents); Microsoft Agent Framework orchestration patterns may be evaluated later behind these tools (D3).

## 2. Depends on

- 05 (`Delegation`, `WorkspaceControl` settings), 06 (runtime, sleeping tools, projections), 07 (children/signals), 09 (sandbox sessions), 13 (otomo MCP server), 15 (approvals).

## 3. Concepts

- **Agent status** (`AgentStatus`, projected in `AgentRuntimeState` by spec 06 §6.5).
- **Delegation**: a parent run starts a **child run** on another agent in a new child thread (`Origin = Delegation`, `ParentThreadId`). `Mode = Wait` sleeps until the child finishes and returns its final answer; `Async` returns immediately with IDs.
- **Workspace control**: tools that change otomo's configuration. Always approval-gated when called by an agent (D16).

## 4. Data model

No new tables. Uses `AgentRuntimeState`, `Run.ParentRunId`, `AgentThread.ParentThreadId`. Delegation depth is computed by walking `ParentRunId` (max `Delegation.MaxDepth`, hard cap 5).

## 5. Contracts

### 5.1 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/workspace/status` | `{ agents: AgentSummaryDto[] (with status, active runs, pending inputs, sandbox status, current activity), runningRuns: RunDto[], pendingInputCount, jobs: { nextRuns[] }, sandboxEngine }` — one call for the overview page; then kept live by events |

`AgentSummaryDto.currentActivity`: short text derived from the latest entry of an active run (e.g. "Running shell: npm test", "Waiting for approval", "Thinking…").

### 5.2 Agent-facing tools

| Tool | Args | Risk | Notes |
|---|---|---|---|
| `get_agent_status` | `{ agent?: slug }` | ReadOnly | omitted → list all delegatable agents with name, slug, description, status |
| `delegate_to_agent` | `{ agent: slug, task: string, mode: "wait" \| "async", attachments?: sandboxPath[] }` | External | sleeping tool in `wait` mode; result = child's final assistant message + artifact refs |
| `get_delegation_result` | `{ runId }` | ReadOnly | for `async` delegations: status and result if finished |
| `exec_in_agent_sandbox` | `{ agent: slug, command, timeoutSeconds? }` | Destructive | requires `Delegation.Enabled` and the target in `AllowedAgentIds` (explicitly, not "any"); always asks |

Tool descriptions list the delegatable agents (slug + description) so the model can choose.

### 5.3 Workspace-control tools (`ToolSource.Workspace`)
Available to agents with `WorkspaceControl.Enabled`, and to user identities on `/mcp` (spec 13). For agents, every call requires approval (spec 15 §6.1 rule 2).

| Tool | Effect |
|---|---|
| `list_agents`, `get_agent_config` | read |
| `create_agent` | `{ name, description, config (partial, defaults applied), templateKey? }` |
| `update_agent_config` | `{ agent, patch (JSON merge patch on AgentConfig), changeNote }` — new version |
| `list_jobs`, `create_job`, `update_job`, `set_job_enabled` | jobs |
| `create_skill`, `update_skill_file` | skills (spec 12) |
| `list_knowledge_bases`, `create_knowledge_base` | knowledge |
| `get_layout`, `update_layout` | UI layout (spec 20) |
| `get_home`, `read_home_files`, `validate_home_files`, `write_home_files`, `edit_home_file`, `upload_home_asset`, `set_home_design`, `install_home_pack` | Home designs (spec 26 §6.10); drafts in the local pack need no approval (D71) |
| `send_message` | `{ agent, text, threadId? }` — start work on another agent without waiting (like a user message, `Origin = Delegation`) |

Not available to agents at all: secrets, provider connections, devices, deleting anything, changing approval policies of the calling agent itself (`update_agent_config` rejects patches to the caller's own `Approval` and `WorkspaceControl` sections).

## 6. Behavior

### 6.1 Status registry
`AgentRuntimeState` is updated by run/input projections (spec 06/15) and sandbox status changes (spec 09). Every change emits `agent.status` on the workspace topic. `currentActivity` is computed in the projection from the last entry type and tool name, and included in `agent.status`.

### 6.2 Delegation flow
1. Validate: delegation enabled; target allowed, enabled, not archived; depth < `MaxDepth`; no cycle (target is not an ancestor in the run chain).
2. Create a child thread on the target (`Origin = Delegation`, `ParentThreadId`, title "From <parent agent>: <task, 60 chars>").
3. Submit `delegation.prompt` with `requestId = deleg:<toolCallId>` (idempotent on rerun) and the parent run ID; the router starts the child `RunTask` with `ParentRunId`. The submission text includes: the task, who delegated, and "Your final answer is returned to the delegating agent."
4. Attachments: files are copied from the parent's sandbox to the child's sandbox under `workspace/from-<parent-slug>/`.
5. Append a `delegation` entry in the parent thread (shows a link card in the UI).
6. `wait` mode: the tool task sleeps on the child run's completion signal (the router registers the child run task as a child of the tool task so `durable.child` fires). On wake: result = final assistant text (truncated to 20,000 characters) + list of published artifacts. Child failure → tool error with the child's error.
7. `async` mode: returns `{ runId, threadId }` immediately.
8. Cancelling the parent run cancels `wait`-mode children (harness recursive cancel); `async` children keep running.
9. Input requests raised by children appear in the inbox like any other (labelled with the child agent and "delegated by <parent>").

### 6.3 Cross-agent sandbox exec
Runs `ExecAsync` on the target agent's sandbox session; the approval card clearly names both agents; result as `shell`.

## 7. UI

- **Workspace overview** (home page, spec 19): grid of agent cards (avatar, name, status dot, current activity, pending inputs badge, sandbox state, last activity, quick actions: open chat, new thread, stop all runs); a "Running now" list; inbox summary; upcoming jobs.
- Delegation entries render as cards linking to the child thread; child threads show a breadcrumb back to the parent.
- Agent editor → Delegation & workspace control (spec 05).

## 8. Configuration & security

- Delegation and workspace control are off by default.
- Workspace-control calls from agents always require approval, regardless of approval mode, and the approval card shows the full patch.
- An agent can never raise its own permissions (§5.3).
- Hard caps: depth 5, max 10 concurrent child runs per parent run.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| OR-01 ✅ | `currentActivity` projection + `agent.status` events + `GET /api/workspace/status` | Integration test with a scripted run shows activity changes |
| OR-02 ✅ | `get_agent_status` tool | Lists only delegatable agents |
| OR-03 ✅ | `delegate_to_agent` wait/async with child threads, idempotency, depth/cycle checks, attachment copy | Tests: wait returns the child's answer; cycle A→B→A rejected; rerun of the tool phase does not start a second child |
| OR-04 ✅ | `get_delegation_result`, cancellation semantics | Cancel parent → wait-mode child cancelled, async child continues |
| OR-05 ✅ | `exec_in_agent_sandbox` with explicit allowlist | Denied unless target listed explicitly |
| OR-06 ✅ | Workspace-control tools + self-escalation guard; expose via `/mcp` for user identity | Test: agent patching its own `Approval` → rejected; user identity can call without approval |
| OR-07 ✅ | Workspace overview UI + delegation cards + breadcrumbs | Playwright with two agents and a delegation |

### 9.1 Implementation notes

Clarifications made while implementing spec 17. None changes the behavior above unless it names a decision.

- **Where it lives.** The delegation and workspace-control tools are server code in `src/Otomo.Server/Orchestration/` (they use `OtomoDbContext` with its workspace filter and the server's services) and are registered as tool providers. The delegation tools are offered when `Delegation.Enabled`; `exec_in_agent_sandbox` only when `AllowedAgentIds` lists agents; the workspace-control tools when `WorkspaceControl.Enabled`. Tool descriptions list up to 30 delegatable agents (slug, name, description cut at 200 characters).
- **Current activity.** "Thinking…" while the model works, "Running <tool>: <key>" while a tool runs (key: the first line of the first string argument among `command`, `path`, `url`, `agent`, `query`, `pattern`, `name`), "Waiting for approval", "Waiting for an answer"; at most 120 characters, cleared when the agent has no active run.
- **Workspace status.** `agents`: not archived, oldest first, with `currentActivity` only for enabled agents; `runningRuns`: `Queued`, `Running` and `WaitingForInput` runs, newest first, at most 100; `jobs.nextRuns`: the next 10 cron fires of enabled, unarchived jobs; `sandboxEngine` as `GET /api/sandboxes/engine`. The page stays live with `agent.status`, `run.status` and `sandbox.status` events.
- **Delegation limits (D30).** The delegatable agents are enabled, not archived, native-harness agents other than the caller, in `AllowedAgentIds` (empty = any). Refusals are tool errors: `agent_not_found`, `delegation_cycle`, `delegation_depth_exceeded`, `too_many_delegations`, `attachments_need_sandbox`, `attachment_not_found`, `attachments_too_large`, `delegation_rejected`.
- **Delegation steps.** `delegate_to_agent` is a sleeping tool (`External`, replay `Safe`). Its plan (checks, child thread ID and run ID) is memoized; the attachment copy is memoized; the child thread is created only if it does not exist; the submission is `delegation.prompt` with `requestId = deleg:<toolCallId N>`, `ParentRunId` = the parent run and, in `wait` mode, `ParentTaskId` = the tool task. The `delegation` entry is committed with the tool's outcome. A rerun of the phase therefore starts no second child, thread or card.
- **Child thread and prompt.** Title: `From <parent agent name>: <task, cut at 60 characters>` (cut at 200 in all). The prompt is the task, then `---` and "Delegated by <name> (@<slug>). Your final answer is returned to the delegating agent.", then the copied paths. The submission source is `Agent`.
- **Attachments.** Copied from the parent's sandbox into `/home/agent/workspace/from-<parent-slug>/`: a file keeps its name there, a folder becomes a subfolder. Both agents need a sandbox; at most 20 paths and 50 MB together.
- **Results.** `wait` returns `{ status: "completed", agent, runId, threadId, answer, truncated?, artifacts?, note }`; `answer` is the last assistant text of the child run, cut at 20,000 characters; `artifacts` are the versions the child run published (`artifactId`, `versionId`, `number`, `kind`, `title`); `note` reminds the model that the answer is data, not instructions (D16). A failed child is the tool error `delegation_failed` with the child's error; a cancelled one `delegation_cancelled`. `async` returns `{ status: "started", agent, runId, threadId, note }`. `get_delegation_result` answers the same JSON with the status `queued`, `running`, `waitingforinput`, `completed`, `failed` (with `error`) or `cancelled`, only for delegations whose parent run belongs to the caller (`delegation_not_found` otherwise).
- **Cancellation.** A `wait` child is a child task of the tool task, so cancelling the parent run cancels it (recursive cancel); an `async` child has no parent task and keeps running.
- **Entry and breadcrumb data.** The `delegation` entry payload also carries the task (`task`, cut at 500 characters). `ThreadDto.parentThreadId` and `ThreadDetailDto.parent { threadId, title, agentId, agentName, agentSlug }` give the breadcrumb.
- **exec_in_agent_sandbox (D32).** Risk `Destructive`, replay `Interrupted`, approval key = the command (split like `shell` for block patterns). The target must be listed in `AllowedAgentIds` (enabled, not archived, not the caller, with a sandbox); otherwise `exec_not_allowed`. The approval summary is "<caller> (@slug) wants to run a command in the sandbox of <target> (@slug)." (and says when the call will fail). The result is the `shell` result (`ShellTool.ExecAsync`).
- **Workspace-control tools.** Arguments name agents by slug or ID (`agent`), jobs by `jobId`, skills by name or ID. Calls that change something are replay `Interrupted` (a crashed call is not repeated); reads are `Safe`. Every agent call asks (spec 15 rule 2) with the full arguments and a summary on the card, and offers no "remember" patterns. `create_agent` merges `config` as a JSON merge patch on the defaults (or uses `templateKey`); `update_agent_config` merges `patch` on the current config (keys match ignoring case) and saves a new version with `changeNote`; an agent's own approval, per-tool approval overrides, workspace control and delegation stay unchanged or the call fails with `self_escalation` (D31). `create_job` takes an optional `cron` (and `timeZone`) and adds a cron trigger; webhook triggers are not offered because their token is a secret. `update_job` changes only the given fields. `create_knowledge_base` uses the workspace's default embedding model. An agent's `send_message` starts a run on another agent in a new thread (`Origin = Delegation`, `ParentThreadId`) or in one of that agent's threads, as `delegation.prompt` with `ParentRunId`, and does not wait.
- **get_layout / update_layout** are not built here: the layout store is spec 20 (ST-05 adds them to `WorkspaceControl.Tools`).
- **MCP (D33).** Users on `/mcp` get the workspace-control tools next to spec 13's tools, whose `list_agents` and `send_message` stay as they are; user calls need no approval. Agent identities on the bridge (external CLI agents, spec 08) with workspace control get the same tools from otomo's MCP server, as spec 13 §6.5 lists (`McpWorkspaceTools`): the gate sees the native descriptor (source `Workspace`), so the same calls ask, D71's exemptions apply, and the card has the same summary and preview and no "remember" patterns. A call needs one of the agent's active runs (`X-Otomo-Run`), else `run_required`: the approval is asked there and `send_message` names it as parent. `install_home_pack` installs the zip of the preview the user approved, which the server keeps with the call because a bridge call has no tool call to find its approval by. Delegation and the other native tools on the bridge: D85.
- **Inbox label.** `InputRequestDto.delegatedByAgentName` names the agent whose run started the request's run (`ParentRunId`), for delegations and `send_message` runs.
- **UI.** The overview (D18 fixed layout) reads `GET /api/workspace/status` once, lays `agent.status` events over it, and refetches on `run.status`, `sandbox.status`, `agent.updated`, `inputRequest.*` and `job.run`. Agent cards show the sandbox state, the last activity and a "stop all runs" button (it cancels the agent's running runs); the side column has the inbox summary, "Running now" (delegated runs are marked) and the next scheduled job runs; the footer names the sandbox engine. A `delegation` entry renders as a card linking to the child thread with the child agent, the mode, the task and the child run's live status. A child thread shows a breadcrumb "Delegated by <agent> · <thread>" under the header. Approval cards show `summary` above the full arguments. The agent editor's "Delegation & workspace control" section has the delegation switch, the allowed agents (none ticked = any), the maximum depth (1–5) and the workspace-control switch.

## 10. Tests

- Multi-agent scenario test with `FakeChatClient` scripts for parent and child.
- Restart during a `wait` delegation: parent resumes when the child completes.

## 11. Open questions / later

- Declarative workflows (DAGs of agents) built on durable tasks.
- Agent teams in a shared group chat with @mentions (Rakazo-style), building on `send_message`. Spec 23 (§6.4, §6.5) delivers the first part: the user's `@mentions` bring agents into a thread as guests with their own guest threads; hostless group threads remain later work (spec 23 §11).
