# 05 — Agent definition & configuration

## 1. Goal & scope

Define what an agent **is** in data: every per-agent setting from the original idea list, how settings are validated and versioned, how agents are imported and exported, and the agent editor UI.

**In scope:** `AgentConfig` and all nested records, CRUD and versioning endpoints, reference validation, capability requirements (what needs a sandbox), agent packages (import/export), built-in agent templates, the agent editor.

**Out of scope:** what happens at runtime with these settings (06, 08–17 each consume their part).

## 2. Depends on

- 02 (`Agent`, `AgentVersion`), 03, 04 (model refs and catalog).

## 3. Concepts

An agent = identity (`Agent` row) + a current immutable configuration (`AgentVersion.Config`). Each idea-list item maps to a config section:

| Idea-list item | Config section | Runtime spec |
|---|---|---|
| sandbox, sandbox scripts | `Sandbox` | 09 |
| own knowledge (RAG) | `Knowledge` | 11 |
| skills | `SkillIds` | 12 |
| MCPs | `McpServers` | 13 |
| instructions | `Instructions`, `Variables` | 06 |
| predefined output type | `OutputTypeId` | 14 |
| browser headful/headless | `Browser` | 10 |
| human in the loop | `Approval` (+ the always-available `ask_user`) | 15 |
| jobs / automations | (separate `Job` entities pointing at the agent) | 16 |
| conversation history, threads | (separate `AgentThread` entities) | 06 |
| durable harness | always on (D3); `Limits` | 07 |
| logs | always on | 18 |
| model provider connection | `Model` | 04 |
| existing subscription | `Harness` with `Kind = ExternalCli` | 08 |
| subagents / orchestration | `Delegation`, `WorkspaceControl` | 17 |

## 4. Data model

```csharp
public sealed record AgentConfig
{
    public string Instructions { get; init; } = "";                 // markdown, supports {{variables}}
    public Dictionary<string, string> Variables { get; init; } = []; // user-defined template variables
    public ModelSelection Model { get; init; } = new();
    public HarnessConfig Harness { get; init; } = new();
    public ToolSettings Tools { get; init; } = new();
    public Guid[] SkillIds { get; init; } = [];
    public McpBinding[] McpServers { get; init; } = [];
    public KnowledgeSettings Knowledge { get; init; } = new();
    public Guid? OutputTypeId { get; init; }
    public SandboxSettings Sandbox { get; init; } = new();
    public BrowserSettings Browser { get; init; } = new();
    public ApprovalPolicy Approval { get; init; } = new();          // spec 15 §4
    public ContextSettings Context { get; init; } = new();
    public RunLimits Limits { get; init; } = new();
    public DelegationSettings Delegation { get; init; } = new();
    public WorkspaceControlSettings WorkspaceControl { get; init; } = new();
}

public sealed record ModelSelection
{
    public ModelRef? Primary { get; init; }                 // null = workspace default
    public ModelRef[] Fallbacks { get; init; } = [];        // tried in order on RateLimited/Unavailable
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    public ReasoningEffort ReasoningEffort { get; init; } = ReasoningEffort.Default; // Default, None, Low, Medium, High
}

public sealed record HarnessConfig
{
    public HarnessKind Kind { get; init; } = HarnessKind.Native;
    public ExternalCliConfig? ExternalCli { get; init; }    // required when Kind = ExternalCli (spec 08 §4)
}

public sealed record ToolSettings
{
    public string[] EnabledBuiltins { get; init; } = BuiltinTools.DefaultSet;  // spec 06 §5.4
    public Dictionary<string, ToolApprovalOverride> Overrides { get; init; } = []; // per tool name
}

public sealed record McpBinding(Guid McpServerId, string[]? AllowedTools = null); // null = all tools

public sealed record KnowledgeSettings
{
    public Guid[] KnowledgeBaseIds { get; init; } = [];
    public bool AutoRetrieve { get; init; } = false;        // inject top-K chunks for each user message
    public int AutoRetrieveTopK { get; init; } = 5;
    public bool AllowWrite { get; init; } = false;          // enables knowledge_add
}

public sealed record SandboxSettings
{
    public bool Enabled { get; init; } = false;
    public Guid? TemplateId { get; init; }                  // null = workspace default template
    public SandboxResources Resources { get; init; } = new(); // CpuLimit 2, MemoryMb 4096, PidsLimit 1024
    public int IdleSuspendMinutes { get; init; } = 30;
}

public sealed record BrowserSettings
{
    public BrowserMode Mode { get; init; } = BrowserMode.Off;  // Off, Headless, Headful
}

public sealed record ContextSettings
{
    public int CompactAtPercent { get; init; } = 80;        // of the model's context window
    public int KeepRecentTurns { get; init; } = 6;
    public int MaxToolResultChars { get; init; } = 30_000;
}

public sealed record RunLimits
{
    public int MaxSteps { get; init; } = 50;
    public int MaxDurationMinutes { get; init; } = 120;     // wall clock excluding time asleep
    public decimal? MaxCostUsd { get; init; }               // null = unlimited
}

public sealed record DelegationSettings
{
    public bool Enabled { get; init; } = false;
    public Guid[] AllowedAgentIds { get; init; } = [];      // empty + Enabled = any agent
    public int MaxDepth { get; init; } = 2;
}

public sealed record WorkspaceControlSettings
{
    public bool Enabled { get; init; } = false;             // gives workspace-control tools (spec 17); always approval-gated
}
```

All records live in `Otomo.Core/Agents/AgentConfig.cs` and are serialized into `AgentVersion.Config`.

### 4.1 Capability requirements

`AgentRequirements.Compute(AgentConfig, lookups)` returns what an agent needs:

| Needs a sandbox when | Needs `SupportsTools` model when | Needs `SupportsVision` when |
|---|---|---|
| any of `shell`, `read_file`, `write_file`, `edit_file`, `list_files`, `search_files` enabled; any skill with files in `scripts/`; any `Stdio` MCP binding; `Browser.Mode != Off`; output type kind `Pdf`, `Docx`, `Xlsx`, `Pptx` or a `Code` type with a template; `Harness.Kind = ExternalCli` | any tool is enabled (always true for Native, since `ask_user` is always on) | `Browser.Mode = Headful` (screenshots), or the user wants image attachments (warning only) |

## 5. Contracts

### 5.1 Endpoints

| Method & path | Request | Response |
|---|---|---|
| `GET /api/agents` | `?archived=false&cursor=&limit=` | `AgentSummaryDto[]`: `id, name, slug, description, appearance, harnessKind, enabled, status, activeRunCount, pendingInputCount, sandboxStatus, lastActivityAt` |
| `POST /api/agents` | `{ name, slug?, description, appearance, config, templateKey? }` | `201 AgentDto` (creates version 1) |
| `GET /api/agents/{id}` | | `AgentDto`: summary + `currentVersion { id, number, config, createdAt }` + `requirements` + `validation` (warnings), `ETag` |
| `PUT /api/agents/{id}` | `{ name, slug, description, appearance }`, If-Match | `AgentDto` |
| `PUT /api/agents/{id}/config` | `{ config, changeNote? }`, If-Match | `AgentDto` with the new version; `422 invalid_config` with field errors |
| `PUT /api/agents/{id}/enabled` | `{ enabled }` | `204` |
| `GET /api/agents/{id}/versions` | | `[{ id, number, changeNote, createdAt, createdBy }]` |
| `GET /api/agents/{id}/versions/{number}` | | `{ number, config }` |
| `POST /api/agents/{id}/versions/{number}/restore` | | `AgentDto` (creates a new version with the old config) |
| `POST /api/agents/{id}/duplicate` | `{ name }` | `201 AgentDto` (no threads, no sandbox volume copied) |
| `POST /api/agents/{id}/archive` / `unarchive` | | `204` |
| `DELETE /api/agents/{id}` | | `204`; only when archived; deletes threads, runs, artifacts, jobs, sandbox and its volume (confirmation in UI) |
| `GET /api/agents/{id}/export` | `?includeSkills=true&includeTemplate=true` | `application/zip` (agent package, §5.2) |
| `POST /api/agents/import` | multipart `package` | `{ agentId, warnings: string[] }` |
| `GET /api/agent-templates` | | built-in templates `[{ key, name, description, appearance, requirements }]` |

### 5.2 Agent package format

A zip (or folder) that recreates an agent on another otomo server. It never contains secrets, threads or sandbox volumes.

```
<slug>/
  agent.yaml
  instructions.md
  skills/<skill-name>/SKILL.md ...        (optional, embedded skills)
  output-type.yaml                        (optional, embedded output type)
  sandbox-template.yaml                   (optional, embedded template)
```

`agent.yaml` (schema version 1):

```yaml
schema: otomo.agent/v1
name: Research Assistant
slug: research
description: Researches topics on the web and writes reports.
appearance: { emoji: "🔎", color: "#4f46e5" }
model:
  primary: { providerKind: Anthropic, modelId: claude-sonnet-5-5 }   # resolved to a connection of that kind on import
  fallbacks: []
  reasoningEffort: Medium
harness: { kind: Native }
tools:
  enabledBuiltins: [shell, read_file, write_file, web_fetch, publish_artifact]
skills: [pdf-report]                 # by name: embedded or existing on the target server
mcpServers: [{ name: github, allowedTools: null }]   # by name; definitions are not exported (they may hold secrets)
knowledge: { autoRetrieve: false, autoRetrieveTopK: 5, allowWrite: false }  # knowledge bases are not exported
outputType: research-report          # by name
sandbox: { enabled: true, template: research-tools, resources: { cpuLimit: 2, memoryMb: 4096 } }
browser: { mode: Headless }
approval: { mode: Ask, allow: ["read_file", "web_fetch"], block: [] }
context: { compactAtPercent: 80, keepRecentTurns: 6 }
limits: { maxSteps: 50, maxDurationMinutes: 120 }
variables: { company: "ACME" }
```

**Import** resolves names: models by `providerKind` (first enabled connection of that kind that offers the model ID, else the workspace default + warning), skills/output types/templates by name (embedded ones are created if no same-name item exists, otherwise the existing one is used + warning), MCP servers by name (missing → binding dropped + warning). The slug gets a numeric suffix if taken.

## 6. Behavior

### 6.1 Validation
`PUT /config` and `POST /agents` validate:
- Referenced IDs exist in the workspace (model, skills, MCP servers, knowledge bases, output type, sandbox template, delegation targets).
- `Harness.Kind = ExternalCli` ⇒ `ExternalCli` config present and `Sandbox.Enabled = true`.
- Requirements (§4.1) need a sandbox but `Sandbox.Enabled = false` ⇒ **error** listing the features that need it.
- Sandbox enabled but the server has no sandbox provider (`features.sandbox != available`) ⇒ **warning** (the agent can be saved; affected tools are hidden at runtime).
- Model lacks `SupportsTools` ⇒ **warning**.
- Instructions longer than 50,000 characters ⇒ error.
Errors block saving (`422`); warnings are returned in `AgentDto.validation`.

### 6.2 Versioning
Saving config inserts `AgentVersion(Number = last + 1)` and updates `Agent.CurrentVersionId` in one transaction, then emits `agent.updated`. **Running runs keep the version they started with.** When a new run starts on a thread whose previous run used another version, the runtime appends a `notice` entry (`agent_config_changed`, "Agent updated to version 7").

### 6.3 Sandbox record
Creating or updating an agent with `Sandbox.Enabled = true` creates the `Sandbox` row (status `None`) if missing; it is provisioned lazily on first use (spec 09). Disabling the sandbox does not delete the volume; the UI offers "Delete sandbox data" separately.

### 6.4 Disable / archive
Disabled: submissions return `409 agent_disabled`, job triggers are skipped (`JobRun.Status = Skipped`). Archived: also hidden from lists, jobs paused. Running runs are not interrupted by either; the UI offers "Cancel running work".

### 6.5 Slug
Lowercase `[a-z0-9-]{2,64}`, unique per workspace, generated from the name if omitted. Used for `@mentions` in chat (spec 19) and in delegation tool descriptions.

### 6.6 Built-in agent templates
Shipped as agent packages under `src/Otomo.Server/AgentTemplates/<key>/` (embedded resources) and instantiated through the import path. v1 set:

| Key | Purpose | Notable settings |
|---|---|---|
| `assistant` | General chat assistant | no sandbox, `web_fetch`, `ask_user` |
| `researcher` | Web research and reports | sandbox, headless browser, markdown report output type |
| `coder` | Works in a repo in its sandbox | sandbox, shell + file tools, code artifact output |
| `analyst` | Data analysis with charts | sandbox (Python), chart output type |
| `writer` | Documents | sandbox, docx output type |
| `claude-code` | External CLI (spec 08) | `Harness.Kind = ExternalCli`, Claude Code |

## 7. UI

**Agent editor** (`/agents/{id}/settings`, also used for "New agent"): a two-column page — section nav on the left, form on the right, sticky "Save" with change note, "unsaved changes" guard, validation messages inline. Sections:

1. **General** — name, slug, description, emoji, color, enabled. Spec 23 replaces emoji and color with the avatomo avatar (§4.1, §7.5: the avatar picker) and adds the Profile tab beside the editor (§7.4); the Delegation section gains "Knows its colleagues" (§4.4, §6.7).
2. **Instructions** — markdown editor with preview, variable chips (`{{date}}`, `{{agent.name}}`, user variables), variables table.
3. **Model** — model picker (spec 04), fallbacks list, reasoning effort, temperature, max output tokens.
4. **Harness** — Native / External CLI; for external: CLI picker, terms-of-service notice (spec 08 §8), sign-in status.
5. **Tools & approvals** — built-in tool toggles grouped (Files, Shell, Web, Knowledge, Output, Agents), approval mode, allow/block lists editor, per-tool overrides.
6. **Skills** — pick from the library, "create skill" shortcut.
7. **MCP servers** — pick servers, per-server tool allowlist (checkboxes from the tool cache).
8. **Knowledge** — attach knowledge bases, auto-retrieve toggle and top-K, allow write.
9. **Output** — output type picker with preview of its contract.
10. **Sandbox & browser** — enable, template picker, resources, idle suspend, browser mode, sandbox status + actions (start, stop, rebuild, delete data, open terminal).
11. **Delegation & workspace control** — toggles, allowed agents.
12. **Limits & context** — max steps, duration, cost, compaction settings.
13. **History** — version list, side-by-side JSON/YAML diff between two versions, restore.

"New agent" first shows the template gallery (§6.6) plus "Blank agent" and "Import package".

## 8. Configuration & security

- Exported packages exclude secrets, MCP server definitions (which can contain secret references), knowledge content and sandbox volumes.
- Import treats packages as untrusted input: YAML is parsed with a safe loader (no custom tags), size limit 50 MB, path traversal in zip entries rejected.
- `WorkspaceControl.Enabled` and `Delegation.Enabled` default to off.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| AG-01 ✅ | `AgentConfig` records, defaults, JSON round-trip, `BuiltinTools.DefaultSet` constant | Round-trip test; defaults match §4 |
| AG-02 ✅ | `AgentRequirements` + `AgentConfigValidator` (errors vs warnings) | Unit tests for each rule in §6.1 |
| AG-03 ✅ | Agent CRUD endpoints, versioning transaction, sandbox row creation, `agent.updated` event | Integration tests: config save creates version N+1; stale If-Match → 412 |
| AG-04 ✅ | Versions list/get/restore, duplicate, enable/disable, archive/unarchive/delete | Integration tests incl. delete of a non-archived agent → 409 |
| AG-05 ✅ | Agent package export (zip) and import with name resolution and warnings | Export → import on a fresh server reproduces the config; missing MCP → warning, not failure; zip-slip test |
| AG-06 ✅ | Built-in agent templates + `GET /api/agent-templates` | All six templates import cleanly on a fresh server (with a fake provider) |
| AG-07 ✅ | Agent list + agent editor UI sections 1–13 (sections whose backing spec is not done yet are hidden behind a feature flag from `/api/meta`) | Playwright: create agent from template, change instructions, save, see version 2 in History, restore version 1 |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- The constant class is `BuiltinToolNames` (`DefaultSet`, `SandboxSet`, `Configurable`, `NeedsSandbox(name)`). `ask_user` is always on and is not part of the stored list.
- `AgentConfig.Normalize()` fills null sections and arrays with defaults before validation and storage, so a partial config from a client or package is accepted.
- Validation (§6.1):
  - **Errors (422 `invalid_config`, `errors` keyed by camelCase field path such as `model.fallbacks[0]`):**
    - a model whose connection does not exist;
    - out-of-range numbers (temperature 0–2, resources, top-K 1–50, compact 10–95 %, keep-recent turns 0–100, tool result 1,000–1,000,000 chars, max steps 1–1000, max duration ≤ 7 days, delegation depth 1–5);
    - instructions over 50,000 characters;
    - invalid variable names.
  - **Warnings:** a model missing from the catalog or hidden, and an unknown built-in tool name.
  - `AgentDto.validation` re-validates the stored config on every read, so it can show errors that appeared later (a deleted connection, for example).
- Extra endpoint `POST /api/agents/validate-config` (body: `AgentConfig`, returns errors, warnings and requirements). The editor uses it for inline validation.
- `GET /api/agents` is a cursor page in creation order. `?archived=true` lists archived agents instead.
- `POST /api/agents` with `templateKey` ignores `config`. The slug comes from the given name, not the template's slug.
- `POST …/versions/{n}/restore` needs no `If-Match`, because it always appends a version. It writes the change note "Restored version N".
- Import:
  - A package's slug is kept (suffixed if taken) unless a name is given.
  - An `ExternalCli` harness with `ApiKey` auth is switched to `Subscription` with a warning, because API key secrets are never exported.
  - Agent secret variables (`sandbox.secretEnv`, spec 32) are exported as names only and dropped on import with a warning naming each one.
  - Embedded skills, output types and sandbox templates are reported as warnings ("cannot import … yet") until specs 12, 14 and 09 add their stores. The same goes for templates that name an output type.
- Deleting an agent removes its rows (DB cascades, artifacts explicitly). Sandbox volume cleanup is left to spec 09.
- `GET /api/meta` `features` gained `skills`, `mcp`, `outputTypes`, `externalCli`, `approvals` and `delegation` (spec 03 §5.1). Until their specs are done they report `unavailable`, and the editor hides the matching sections: harness, skills, MCP, knowledge, output, sandbox & browser, delegation, and the approval part of Tools.
- The instructions preview shows plain text with variables filled in. Markdown rendering comes with the shared renderer (UI-07).
- Golden fixture: `tests/fixtures/agent-packages/research/`. Its `futureSetting` key checks that unknown keys are ignored.

## 10. Tests

- Validator unit tests with table-driven cases.
- Import/export golden files in `tests/fixtures/agent-packages/`.

## 11. Open questions / later

- ~~Agent "memory" that the agent writes itself (long-term notes)~~ — specified in spec 31 (`AgentConfig.Memory`, D88). `knowledge_add` into a dedicated knowledge base keeps working for documents.
- Sharing agents between workspaces / users (after D1's team step).
