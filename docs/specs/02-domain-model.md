# 02 — Domain model & persistence

## 1. Goal & scope

Define every persistent entity in otomo, how it is stored, and the shared storage services (database, blob store, secret store). All other specs use these names. If a spec needs a new field, it adds it here.

**In scope:** entities and fields, relations, indexes, EF Core setup for SQLite and PostgreSQL, migrations, workspace scoping, timestamps, JSON columns, the content-addressed blob store, the encrypted secret store, seed data, and the shared entry payload types.

**Out of scope:** the durable harness tables (`durable_*`), which spec 07 owns; LiteGraph's own schema (spec 11); ASP.NET Identity tables beyond the `User` entity (spec 03).

## 2. Depends on

- 01 tasks `RD-01`–`RD-03` (solution and projects exist).

## 3. Concepts

All terms are in the [glossary](../glossary.md). Three storage areas exist:

| Area | Technology | Owner spec |
|---|---|---|
| Relational data | EF Core → SQLite (default) or PostgreSQL | this spec, 07 for `durable_*` |
| Blobs (files) | Content-addressed files under `DataDir/blobs` | this spec |
| Knowledge graph + vectors | LiteGraph (embedded) | 11 |

## 4. Data model

### 4.1 Conventions

- **Base class.** Every workspace-owned entity inherits:
  ```csharp
  public abstract class WorkspaceEntity
  {
      public Guid Id { get; set; } = Guid.CreateVersion7();
      public Guid WorkspaceId { get; set; }
      public DateTimeOffset CreatedAt { get; set; }
      public DateTimeOffset UpdatedAt { get; set; }
      public Guid? CreatedByUserId { get; set; }   // null when created by the system or an agent
  }
  ```
  `WorkspaceId`, `CreatedAt`, `UpdatedAt` and `CreatedByUserId` are stamped by a `SaveChanges` interceptor (task `DM-05`); application code never sets them by hand.
- **Child entities** (`AgentVersion`, `RunStep`, `ArtifactVersion`, ...) carry only `Id`, their parent ID and `CreatedAt`. They are scoped through their parent.
- **Concurrency.** Entities edited by users (`Agent`, `Job`, `SandboxTemplate`, `McpServer`, `OutputType`, `KnowledgeBase`, `ProviderConnection`) have `int ConcurrencyStamp`, configured as a concurrency token and incremented by the interceptor. The API exposes it as an ETag (spec 03).
- **Naming.** Tables and columns are `snake_case` (`EFCore.NamingConventions`), table names plural (`agents`, `agent_versions`).
- **Enums** are stored as strings (`HasConversion<string>()`), max length 32.
- **JSON columns.** Values typed `...Json` below are C# records serialized with `System.Text.Json` through a shared `JsonValueConverter<T>`: `TEXT` on SQLite, `jsonb` on PostgreSQL. v1 never queries inside JSON.
- **Money** is stored as `long` micro-USD (`CostMicroUsd`; 1 USD = 1,000,000) so sums work on SQLite.
- **Archive, don't delete.** `Agent`, `AgentThread`, `Job` and `Artifact` have `DateTimeOffset? ArchivedAt`. Lists hide archived rows by default. Hard delete exists only for archived rows.

### 4.2 Workspace & identity

**Workspace** (`workspaces`, not a `WorkspaceEntity`)

| Field | Type | Notes |
|---|---|---|
| Id | Guid | |
| Name | string(100) | "My workspace" by default |
| Slug | string(64) | unique |
| Settings | `WorkspaceSettingsJson` | `DefaultModel` (`ModelRef?`), `SmallTaskModel` (`ModelRef?`, small background tasks, falls back to `DefaultModel`), `DefaultEmbeddingModel` (`ModelRef?`), `DefaultSandboxTemplateId`, `TimeZone` (IANA, default server TZ), `RetentionDays` (logs, default 30) |
| CreatedAt | DateTimeOffset | |

**User** (`users`): derives from `IdentityUser<Guid>`. Extra fields: `DisplayName` string(100), `CreatedAt`, `LastLoginAt?`.

**WorkspaceMember** (`workspace_members`): `WorkspaceId`, `UserId`, `Role` (enum `WorkspaceRole { Owner }` in v1), `CreatedAt`. Primary key `(WorkspaceId, UserId)`. Created for the owner during setup, so adding team roles later needs no table change.

**Device** (`devices`, `WorkspaceEntity`)

| Field | Type | Notes |
|---|---|---|
| UserId | Guid | |
| Name | string(100) | "Pixel 9", "Work laptop" |
| Platform | enum `DevicePlatform` | `Web`, `Windows`, `MacOS`, `Linux`, `IOS`, `Android` |
| TokenHash | string(128) | SHA-256 of the device token; the token itself is shown once |
| LastSeenAt | DateTimeOffset? | |
| RevokedAt | DateTimeOffset? | |

**UserPreference** (`user_preferences`, `WorkspaceEntity`): `UserId`, `Key` string(64) (`layout`, `theme`, `chat`, ...), `Value` JSON (free-form, validated by spec 20). Unique `(WorkspaceId, UserId, Key)`.

### 4.3 Agents

**Agent** (`agents`)

| Field | Type | Notes |
|---|---|---|
| Name | string(100) | |
| Slug | string(64) | unique per workspace; used in `@mentions` and URLs |
| Description | string(500) | |
| Appearance | `AgentAppearanceJson` | `Emoji`, `Color` (hex), `AvatarBlobHash?` |
| HarnessKind | enum `HarnessKind` | `Native`, `ExternalCli` |
| CurrentVersionId | Guid | → `AgentVersion` |
| SandboxId | Guid? | → `Sandbox` (1:1) |
| Enabled | bool | disabled agents reject submissions and job triggers; status shows `Disabled` |
| SourceTemplateKey | string(64)? | built-in agent template it was created from (spec 05 §6.6) |
| ArchivedAt | DateTimeOffset? | |
| ConcurrencyStamp | int | |

**AgentVersion** (`agent_versions`)

| Field | Type | Notes |
|---|---|---|
| Id | Guid | |
| AgentId | Guid | |
| Number | int | 1, 2, 3 ... unique per agent |
| Config | `AgentConfig` (JSON) | full definition, spec 05 §4 |
| ChangeNote | string(500)? | |
| CreatedAt, CreatedByUserId | | |

Versions are immutable. Saving an agent's config inserts a new version and moves `CurrentVersionId` in one transaction.

**AgentRuntimeState** (`agent_runtime_states`, PK `AgentId`): `Status` (enum `AgentStatus`: `Idle`, `Running`, `WaitingForInput`, `Error`, `Disabled`), `ActiveRunCount` int, `PendingInputCount` int, `CurrentActivity` string(200)? (e.g. "Running shell: npm test", spec 17 §6.1), `LastActivityAt?`, `LastErrorCode?`, `LastErrorMessage?`, `UpdatedAt`. Written by commit projections (spec 07 §5.6) and read by spec 17.

### 4.4 Threads, entries, runs

**AgentThread** (`threads`)

| Field | Type | Notes |
|---|---|---|
| AgentId | Guid | |
| Title | string(200) | auto-generated after the first run (spec 06), editable |
| Origin | enum `ThreadOrigin` | `User`, `Job`, `Delegation`, `Webhook` |
| ParentThreadId | Guid? | set for delegation child threads |
| JobId | Guid? | set for job threads |
| Pinned | bool | |
| LastEntryAt | DateTimeOffset? | for sorting |
| ExternalSessionId | string(200)? | vendor CLI session ID for `ExternalCli` agents (spec 08) |
| ArchivedAt | DateTimeOffset? | |

The thread's durable conversation has the same ID as the thread (`ConversationId == ThreadId`). Index: `(WorkspaceId, AgentId, ArchivedAt, LastEntryAt DESC)`.

**Entry.** Entries are stored by the durable harness in `durable_entries` (spec 07 §4). Each has `ConversationId`, `Seq` (long, gapless per conversation), `Id`, `Type`, `Payload` (JSON), `RunId?`, `CreatedAt`. The payload types are domain types defined here, in `Otomo.Core/Entries/`:

| Type string | Payload record | Fields |
|---|---|---|
| `user.message` | `UserMessagePayload` | `Text`, `Attachments: FileRef[]`, `SubmittedBy: SubmissionSource` (`User`, `Job`, `Agent`, `Webhook`) |
| `assistant.message` | `AssistantMessagePayload` | `Text`, `Reasoning?`, `ToolCalls: ToolCallRef[]` (`ToolCallId`, `Name`, `ArgumentsJson`), `State` (`Streaming`, `Complete`, `Aborted`), `Model: ModelRef`, `StepId`, `Images: MessageImage[]` (`Source`, `File: FileRef`; copies of the workspace images the text shows, spec 06 §9.1) |
| `tool.result` | `ToolResultPayload` | `ToolCallId`, `Status` (enum `ToolResultStatus`: `Ok`, `Error`, `Denied`, `Interrupted`, `Cancelled`), `Content: ToolContent[]` (text, JSON, image `FileRef`), `IsTruncated` |
| `input.request` | `InputRequestPayload` | `InputRequestId`, `Kind`, snapshot of the question or approval |
| `input.response` | `InputResponsePayload` | `InputRequestId`, `Response` JSON, `AnsweredBy` (`User`, `Timeout`, `Cancelled`) |
| `artifact.published` | `ArtifactPublishedPayload` | `ArtifactId`, `ArtifactVersionId`, `Title`, `Kind` |
| `delegation` | `DelegationPayload` | `ChildAgentId`, `ChildThreadId`, `ChildRunId`, `Mode` (`Wait`, `Async`) |
| `compaction` | `CompactionPayload` | `Summary`, `ReplacesThroughSeq` |
| `notice` | `NoticePayload` | `Level` (`Info`, `Warning`), `Code` (`agent_config_changed`, `sandbox_started`, ...), `Text` |
| `error` | `ErrorPayload` | `Code`, `Message`, `Retryable` |
| `external.event` | `ExternalEventPayload` | raw event from an external CLI that has no better mapping (spec 08) |

`FileRef` = `{ FileId, FileName, MimeType, SizeBytes }` → `FileObject`.

**Run** (`runs`)

| Field | Type | Notes |
|---|---|---|
| AgentId, AgentVersionId, ThreadId | Guid | |
| SubmissionId | Guid | durable submission that started it |
| Origin | enum `RunOrigin` | `User`, `Job`, `Delegation`, `Webhook` |
| ParentRunId | Guid? | delegation parent |
| JobRunId | Guid? | |
| Status | enum `RunStatus` | `Queued`, `Running`, `WaitingForInput`, `Completed`, `Failed`, `Cancelled`, `Interrupted` |
| StartedAt, CompletedAt | DateTimeOffset? | |
| ErrorCode, ErrorMessage | string? | |
| StepCount | int | |
| InputTokens, OutputTokens, CachedInputTokens | long | totals |
| CostMicroUsd | long | total |
| DurableTaskId | Guid | |
| TraceId | string(32)? | OpenTelemetry trace ID of the run's root activity (spec 18) |

Indexes: `(WorkspaceId, AgentId, CreatedAt DESC)`, `(ThreadId, CreatedAt)`, `(Status)`.

**RunStep** (`run_steps`): `Id`, `RunId`, `Index` int, `ConnectionId`, `ModelId`, `StartedAt`, `CompletedAt?`, `InputTokens`, `OutputTokens`, `CachedInputTokens`, `CostMicroUsd`, `FinishReason` string(32)?, `AssistantEntrySeq` long?.

**ToolCall** (`tool_calls`)

| Field | Type | Notes |
|---|---|---|
| Id | Guid | otomo's ID |
| ProviderCallId | string(128) | the model's tool-call ID |
| RunId, StepId | Guid | |
| ToolName | string(128) | as exposed to the model, e.g. `shell`, `mcp__github__create_issue` |
| Source | enum `ToolSource` | `Builtin`, `Mcp`, `Workspace` |
| ArgumentsJson | JSON | |
| Status | enum `ToolCallStatus` | `Pending`, `AwaitingApproval`, `Running`, `Succeeded`, `Failed`, `Denied`, `Interrupted`, `Cancelled` |
| ApprovalRequestId | Guid? | → `InputRequest` |
| StartedAt, CompletedAt | DateTimeOffset? | |
| ResultPreview | string(1000)? | truncated text for lists |
| ResultEntrySeq | long? | |
| DurableTaskId | Guid | |

**InputRequest** (`input_requests`)

| Field | Type | Notes |
|---|---|---|
| AgentId, ThreadId, RunId | Guid | |
| ToolCallId | Guid? | the `ask_user` call, or the call awaiting approval |
| Kind | enum `InputRequestKind` | `Question`, `Approval` |
| Status | enum `InputRequestStatus` | `Pending`, `Answered`, `Expired`, `Cancelled` |
| Payload | `InputRequestPayloadJson` | spec 15 §4 |
| Response | JSON? | |
| AnsweredByUserId | Guid? | |
| AnsweredAt, ExpiresAt | DateTimeOffset? | |

Index: `(WorkspaceId, Status, CreatedAt)` for the inbox.

### 4.5 Files & artifacts

**FileObject** (`files`): a user-visible file backed by a blob.

| Field | Type | Notes |
|---|---|---|
| BlobHash | string(64) | SHA-256 hex |
| FileName | string(255) | |
| MimeType | string(127) | |
| SizeBytes | long | |
| Origin | enum `FileOrigin` | `ChatUpload`, `ToolOutput`, `Artifact`, `Knowledge`, `Skill`, `Avatar`, `OutputTemplate`, `HomePack` (spec 26) |

**Artifact** (`artifacts`)

| Field | Type | Notes |
|---|---|---|
| AgentId | Guid | producer |
| ThreadId, RunId | Guid? | where it was produced |
| OutputTypeId | Guid? | |
| Kind | enum `OutputKind` | spec 14 §4 |
| Title | string(200) | |
| CurrentVersionId | Guid | |
| Pinned | bool | |
| ArchivedAt | DateTimeOffset? | |

**ArtifactVersion** (`artifact_versions`): `Id`, `ArtifactId`, `Number` int, `Files` (`ArtifactFileJson[]`: `Path`, `FileId`, `MimeType`, `SizeBytes`), `EntryPath` (main file), `PreviewFileId?` (PDF preview), `Metadata` JSON, `CreatedByRunId?`, `CreatedAt`.

### 4.6 Sandboxes

**Sandbox** (`sandboxes`)

| Field | Type | Notes |
|---|---|---|
| AgentId | Guid | unique (one sandbox per agent in v1) |
| TemplateId | Guid | |
| TemplateRevision | string(64) | hash of the template content it was built from |
| ProviderKind | enum `SandboxProviderKind` | `Docker` |
| ProviderRef | string(128)? | container ID; an optimization, never trusted without reconciling |
| ImageTag | string(200)? | built image |
| VolumeName | string(128) | `otomo-sbx-<id>` |
| Status | enum `SandboxStatus` | glossary |
| HostPort | int? | where sandboxd is published on `127.0.0.1` |
| Resources | `SandboxResourcesJson` | `CpuLimit` (cores), `MemoryMb`, `DiskGb?`, `PidsLimit` |
| LastActiveAt | DateTimeOffset? | for idle suspend |
| LastErrorCode, LastErrorMessage | string? | |

The sandboxd token is stored in `DataDir/sandboxes/<id>/token` (mode 0600), never in the database (spec 09).

**SandboxTemplate** (`sandbox_templates`)

| Field | Type | Notes |
|---|---|---|
| Name | string(100) | unique per workspace |
| Description | string(500) | |
| BaseImage | string(200) | default: `Otomo:Sandbox:BaseImage` (spec 09 §8) |
| DockerfileFragment | text? | appended after `FROM` |
| SetupScript | text? | bash, runs once after first provision (as `agent`) |
| StartupScript | text? | bash, runs on every start |
| EnvVars | `Dictionary<string,string>` JSON | |
| SecretEnvVars | `Dictionary<string,Guid>` JSON | env name → `SecretId` |
| Repos | `TemplateRepoJson[]` | `Url`, `Branch?`, `Path`, `SecretId?` |
| Revision | string(64) | SHA-256 of the canonical JSON of the above; recomputed on save |
| IsBuiltIn | bool | built-ins are read-only (copy to edit) |
| ConcurrencyStamp | int | |

### 4.7 Model providers & secrets

**ProviderConnection** (`provider_connections`)

| Field | Type | Notes |
|---|---|---|
| Name | string(100) | |
| Kind | enum `ProviderKind` | `OpenAI`, `Anthropic`, `OpenRouter`, `OpenAICompatible`, `Ollama`; plus `Fake` (tests only, spec 04 §10) |
| BaseUrl | string(500)? | required for `OpenAICompatible`, `Ollama` |
| ApiKeySecretId | Guid? | |
| ExtraHeaders | `Dictionary<string,string>` JSON | |
| Enabled | bool | |
| LastTestedAt | DateTimeOffset? | |
| LastTestError | string? | |
| ConcurrencyStamp | int | |

**ModelInfo** (`model_infos`, PK `(ConnectionId, ModelId)`): `DisplayName`, `ContextWindow` int?, `MaxOutputTokens` int?, `SupportsTools`, `SupportsVision`, `SupportsReasoning`, `IsEmbedding` bools, `EmbeddingDimensions` int?, `InputPricePerMTokMicroUsd` long?, `OutputPricePerMTokMicroUsd` long?, `CachedInputPricePerMTokMicroUsd` long?, `Source` (`Discovered`, `Manual`), `Hidden` bool, `FetchedAt`.

`ModelRef` is a value record `{ Guid ConnectionId, string ModelId }`, stored as JSON wherever used.

**Secret** (`secrets`)

| Field | Type | Notes |
|---|---|---|
| Name | string(100) | unique per workspace, `UPPER_SNAKE` recommended |
| Description | string(500)? | |
| Kind | enum `SecretKind` | `ApiKey`, `Token`, `Password`, `OAuthToken`, `Generic` |
| CipherText | byte[] | Data Protection, purpose `Otomo.Secrets.v1` |
| Hint | string(8) | last 4 characters, for display |
| LastUsedAt | DateTimeOffset? | |

### 4.8 Skills, MCP, knowledge, output types

**Skill** (`skills`)

| Field | Type | Notes |
|---|---|---|
| Name | string(64) | from frontmatter; unique per workspace |
| Description | string(1024) | from frontmatter |
| Source | enum `SkillSource` | `BuiltIn`, `Uploaded`, `Authored` (by user in UI), `AgentAuthored` |
| PackageFileId | Guid | zip of the folder → `FileObject` |
| Manifest | `SkillFileJson[]` | `Path`, `SizeBytes`, `Sha256` |
| SkillMd | text | cached body of `SKILL.md` |
| ContentHash | string(64) | |
| Version | int | incremented on update |
| Enabled | bool | |

**McpServer** (`mcp_servers`)

| Field | Type | Notes |
|---|---|---|
| Name | string(64) | unique; used in tool names `mcp__<name>__<tool>` |
| Transport | enum `McpTransport` | `Stdio`, `Http` |
| Command, Args | string?, string[] JSON | stdio |
| Env, SecretEnv | dict JSON, dict→SecretId JSON | stdio |
| Url | string(500)? | http |
| Headers, SecretHeaders | dict JSON, dict→SecretId JSON | http |
| Auth | enum `McpAuth` | `None`, `Bearer`, `OAuth` |
| OAuthTokenSecretId | Guid? | stored as a `Secret` of kind `OAuthToken` |
| DefaultApproval | enum `ToolApprovalOverride` | `Inherit`, `AlwaysAsk`, `NeverAsk` |
| ToolCache | `McpToolInfoJson[]` | discovered tools: name, description, input schema, annotations |
| ToolCacheUpdatedAt | DateTimeOffset? | |
| Enabled | bool | |
| ConcurrencyStamp | int | |

**KnowledgeBase** (`knowledge_bases`)

| Field | Type | Notes |
|---|---|---|
| Name, Description | string | |
| GraphId | Guid | LiteGraph graph GUID |
| EmbeddingModel | `ModelRef` JSON | |
| EmbeddingDimensions | int | fixed at creation; changing the model requires reindex |
| Chunking | `ChunkingSettingsJson` | spec 11 §4 |
| GraphExtraction | `GraphExtractionSettingsJson` | `Enabled`, `Model: ModelRef?`, `EntityTypes[]` |
| Status | enum `KnowledgeBaseStatus` | `Ready`, `Indexing`, `NeedsReindex`, `Error` |
| PendingEmbeddingModel | `ModelRef` JSON? | model chosen after creation; used from the next reindex on (spec 11 §6.4) |
| PendingEmbeddingDimensions | int? | dimensions of the pending model |
| PendingGraphId | Guid? | the graph a running reindex fills |
| ReindexTaskId | Guid? | the running reindex task |
| DocumentCount, ChunkCount | int | denormalized |
| ConcurrencyStamp | int | |

**KnowledgeDocument** (`knowledge_documents`)

| Field | Type | Notes |
|---|---|---|
| KnowledgeBaseId | Guid | |
| Title | string(300) | |
| SourceKind | enum `KnowledgeSourceKind` | `Upload`, `Url`, `Artifact`, `AgentWritten` |
| SourceUri | string(2000)? | |
| FileId | Guid | → `FileObject` (original) |
| ContentHash | string(64) | dedupe within a knowledge base |
| Status | enum `KnowledgeDocumentStatus` | `Pending`, `Extracting`, `Chunking`, `Embedding`, `ExtractingGraph`, `Ready`, `Failed` |
| ErrorMessage | string? | |
| ChunkCount | int | |
| GraphNodeId | Guid? | LiteGraph node of the document |
| IngestTaskId | Guid? | durable task |
| IndexedAt | DateTimeOffset? | |

Unique `(KnowledgeBaseId, ContentHash)`.

**OutputType** (`output_types`)

| Field | Type | Notes |
|---|---|---|
| Name | string(100) | |
| Kind | enum `OutputKind` | `Markdown`, `Code`, `Chart`, `Html`, `Pdf`, `Docx`, `Xlsx`, `Pptx`, `Json`, `Custom` |
| Description | string(500) | |
| Contract | text | instructions injected into the system prompt |
| JsonSchema | text? | for `Json` and `Chart` (Vega-Lite schema subset) |
| TemplateFileId | Guid? | template package (zip) for `Code`, `Docx`, `Pptx`, ... |
| SkillId | Guid? | skill that knows how to produce this output |
| Validation | `OutputValidationJson` | spec 14 §4 |
| IsBuiltIn | bool | |
| ConcurrencyStamp | int | |

### 4.9 Jobs

**Job** (`jobs`)

| Field | Type | Notes |
|---|---|---|
| AgentId | Guid | |
| Name, Description | string | |
| PromptTemplate | text | `{{variable}}` placeholders, spec 16 §4 |
| ThreadPolicy | enum `JobThreadPolicy` | `NewThreadPerRun`, `FixedThread` |
| FixedThreadId | Guid? | |
| OutputTypeId | Guid? | overrides the agent's output type for job runs |
| ConcurrencyPolicy | enum `JobConcurrencyPolicy` | `Skip`, `Queue`, `Allow` |
| MaxAttempts | int | default 1 |
| TimeoutMinutes | int | default 60 |
| Enabled | bool | |
| ArchivedAt | DateTimeOffset? | |
| ConcurrencyStamp | int | |

**JobTrigger** (`job_triggers`): `Id`, `JobId`, `Kind` (`Cron`, `Webhook`, `Manual`), `CronExpression?`, `TimeZone?` (IANA), `WebhookTokenHash?`, `Enabled`, `NextFireAt?`, `LastFiredAt?`, `DurableTaskId?`, `CreatedAt`.

**JobRun** (`job_runs`): `Id`, `JobId`, `TriggerId?`, `TriggerKind`, `OccurrenceKey` string(200) (cron instant or webhook delivery ID; unique per job), `Status` (`Queued`, `Running`, `Succeeded`, `Failed`, `Skipped`, `Cancelled`), `Attempt` int, `Input` JSON (variables, webhook payload), `ThreadId?`, `RunId?`, `StartedAt?`, `CompletedAt?`, `ErrorMessage?`, `CreatedAt`.

### 4.10 UI & notifications

**SlashCommand** (`slash_commands`): `Name` string(32) (unique per workspace, `[a-z0-9-]+`), `Description`, `PromptTemplate` text, `AgentId?` (null = all agents), `Enabled`.

**Notification** (`notifications`): `UserId`, `Kind` (enum `NotificationKind`: `InputRequested`, `RunFailed`, `RunCompleted`, `JobFailed`, `SandboxFailed`, `System`), `Title`, `Body`, `Route` (SPA route, e.g. `/agents/{id}/threads/{id}`), `ReadAt?`.

**HomePack** (`home_packs`, spec 26 §4.2): `Key` string(81) (`<author>/<name>`, unique per workspace), `Kind` (enum `HomePackKind`: `BuiltIn` (never stored), `Local`, `Installed`), `Title`, `Author`, `Version` (SemVer of the current manifest), `CurrentVersionNumber`, `Source?` (JSON `{ kind, url?, indexUrl?, sha256 }`), `ConcurrencyStamp`.

**HomePackVersion** (`home_pack_versions`): `PackId` (cascade), `Number` (unique per pack), `Manifest` JSON, `Files` JSON (`{ path, fileId, mediaType, sizeBytes, sha256 }[]`), `ChangeNote?`, `CreatedByUserId?`, `CreatedByAgentId?`, `CreatedAt`. Not workspace-scoped itself: reached through its pack.

**HomeBlockStorage** (`home_block_storage`, spec 26 §5.6): `UserId` (cascade), `Instance` string(200) (`<design ref>/<block id>`, unique per workspace and user), `Value` JSON (at most 64 KB, checked by the service). What a script block keeps with `storage.set`.

**PushSubscription** (`push_subscriptions`): `UserId`, `DeviceId?`, `Kind` (`WebPush`, `Native`), `Endpoint`, `P256dh?`, `Auth?`, `NativeToken?`, `LastUsedAt?`.

### 4.11 Observability

**UsageRecord** (`usage_records`): `AgentId?`, `RunId?`, `StepId?`, `ConnectionId`, `ModelId`, `Purpose` (enum `ModelPurpose`: `Chat`, `Embedding`, `GraphExtraction`, `Compaction`, `Title`, `Approval`), `InputTokens`, `OutputTokens`, `CachedInputTokens`, `CostMicroUsd`, `CreatedAt`. Index `(WorkspaceId, CreatedAt)`, `(AgentId, CreatedAt)`.

**LogEvent** (`log_events`, `long` identity key, not a `WorkspaceEntity`): `WorkspaceId?`, `Timestamp`, `Level`, `Category`, `Message`, `Exception?`, `AgentId?`, `RunId?`, `SandboxId?`, `TraceId?`, `Properties` JSON. Index `(AgentId, Timestamp)`, `(RunId)`, `(Timestamp)`. Written in batches by spec 18's sink.

### 4.12 Relations overview

```mermaid
erDiagram
  Workspace ||--o{ Agent : has
  Agent ||--|{ AgentVersion : versions
  Agent ||--o| Sandbox : owns
  Sandbox }o--|| SandboxTemplate : built_from
  Agent ||--o{ AgentThread : has
  AgentThread ||--o{ Run : has
  Run ||--o{ RunStep : has
  RunStep ||--o{ ToolCall : requests
  Run ||--o{ InputRequest : raises
  Agent ||--o{ Artifact : produces
  Artifact ||--|{ ArtifactVersion : versions
  Agent ||--o{ Job : runs
  Job ||--o{ JobTrigger : has
  Job ||--o{ JobRun : has
  KnowledgeBase ||--o{ KnowledgeDocument : contains
  ProviderConnection ||--o{ ModelInfo : offers
```

References from `AgentConfig` to skills, MCP servers, knowledge bases, output types and models are IDs inside JSON, not foreign keys. Deleting a referenced item is blocked while any agent's **current** version references it (`409 Conflict` with the list of agents).

## 5. Contracts

### 5.1 DbContext

```csharp
public sealed class OtomoDbContext(
    DbContextOptions<OtomoDbContext> options,
    IWorkspaceContext workspace)
    : IdentityDbContext<User, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<Agent> Agents => Set<Agent>();
    // ... one DbSet per entity in §4
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.ApplyConfigurationsFromAssembly(typeof(OtomoDbContext).Assembly);
        b.ApplyDurableModel();            // spec 07: durable_* tables
        b.ApplyWorkspaceFilters(workspace); // global filter on every WorkspaceEntity
    }
}
```

### 5.2 Workspace context

```csharp
public interface IWorkspaceContext
{
    Guid WorkspaceId { get; }
    Guid? UserId { get; }          // null for system work (scheduler, jobs)
}
```

In v1, `WorkspaceId` is always the default workspace. Background code that must see every workspace uses `IgnoreQueryFilters()` explicitly and is limited to the scheduler, reaper and retention jobs.

### 5.3 Blob store

```csharp
public interface IBlobStore
{
    Task<BlobRef> PutAsync(Stream content, CancellationToken ct);       // hashes while writing; dedupes
    Task<Stream> OpenReadAsync(string sha256, CancellationToken ct);   // throws OtomoException("blob_not_found")
    Task<bool> ExistsAsync(string sha256, CancellationToken ct);
    Task DeleteAsync(string sha256, CancellationToken ct);
}
public sealed record BlobRef(string Sha256, long SizeBytes);
```

`LocalDiskBlobStore` writes to a temp file under `blobs/.tmp`, hashes with SHA-256 while streaming, then moves atomically to `blobs/<first two hex chars>/<hash>`. Existing hash → delete temp, return the existing ref.

`IFileService` sits on top: `CreateAsync(stream, fileName, mimeType, origin)` → `FileObject`; `OpenAsync(fileId)`. A daily `BlobGarbageCollector` deletes blobs not referenced by any `FileObject` and older than 24 hours.

### 5.4 Secret store

```csharp
public interface ISecretStore
{
    Task<Secret> CreateAsync(string name, string value, SecretKind kind, string? description, CancellationToken ct);
    Task UpdateValueAsync(Guid secretId, string value, CancellationToken ct);
    Task<string> RevealAsync(Guid secretId, string purpose, CancellationToken ct); // purpose is logged, value never is
    Task DeleteAsync(Guid secretId, CancellationToken ct);                         // 409 if referenced
}
```

Uses `IDataProtectionProvider.CreateProtector("Otomo.Secrets.v1")`. The key ring is persisted to `DataDir/keys` (`PersistKeysToFileSystem`). The docs must warn: **losing `DataDir/keys` makes all secrets unreadable.** `RevealAsync` updates `LastUsedAt` (debounced to once per minute).

## 6. Behavior

- **Provider selection.** `Otomo:Database:Provider` picks `UseSqlite` or `UseNpgsql` and the migrations assembly (`Otomo.Persistence.Sqlite` or `Otomo.Persistence.Postgres`). SQLite connections run `PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;` on open.
- **Migrations** run automatically at startup (`Database.MigrateAsync()`), before anything else touches the database. A failed migration stops startup with a clear log message. Before migrating a SQLite database that has pending migrations, the server copies `otomo.db` to `backups/otomo-<timestamp>-pre-migration.db`.
- **Timestamps.** The save interceptor sets `CreatedAt` on insert and `UpdatedAt` on insert and update, using `TimeProvider`.
- **Seeding** (idempotent, runs after migration):
  - the default workspace (if none),
  - built-in sandbox template `default` (spec 09),
  - built-in output types (spec 14),
  - built-in skills (spec 12).
  Built-in rows are matched by a stable well-known ID (`Guid` constants in `Otomo.Core/WellKnownIds.cs`) and updated in place when their content changes between versions.

### 6.1 Implementation notes (M0)

Clarifications made while implementing; they do not change behavior:
- **SQLite timestamps.** SQLite cannot compare or order `DateTimeOffset`, so on SQLite every `DateTimeOffset` column is stored as UTC ticks (`INTEGER`). PostgreSQL uses `timestamp with time zone`. All values are UTC anyway (D13).
- **Raw JSON columns** (`UserPreference.Value`, `ToolCall.ArgumentsJson`, `InputRequest.Payload`/`Response`, `ArtifactVersion.Metadata`, `JobRun.Input`, `LogEvent.Properties`) are `System.Text.Json.JsonElement`. `InputRequest.Payload` gets typed records in spec 15.
- **`ToolCall`** is a child of its run (no `WorkspaceId`), like `RunStep`.
- **Foreign keys** exist for parent → child relations and `WorkspaceId`. `Agent.CurrentVersionId`, `Agent.SandboxId` and `Artifact.CurrentVersionId` are plain columns, because agent and version would otherwise depend on each other.
- **`IBlobStore.ListAsync`** enumerates blobs for the garbage collector. The collector's logic is `BlobGarbageCollector.CollectAsync`; the daily schedule is a hosted service in `Otomo.Server`.
- **Secret hint**: only values of 12 or more characters get a hint (their last 4 characters); a hint would give away most of a shorter value.
- **Seeding** goes through `ISeedContributor` (ordered; the default workspace has order 0) and `SeedHelpers.UpsertBuiltInAsync`. The default workspace uses `WellKnownIds.DefaultWorkspace`. Specs 09, 12 and 14 add contributors for their built-ins.
- **Reference guard kinds**: `Skill`, `McpServer`, `KnowledgeBase`, `OutputType`, `ProviderConnection` (primary, fallback and auto-approver models), `SandboxTemplate`, `Secret` (external CLI API key; the secret store also checks connections, MCP servers and templates and answers `secret_in_use`), `Agent` (delegation allow list).
- **Design-time factories**: each migrations project has a `DesignTimeFactory` that delegates to `Otomo.Persistence.DesignTimeDbContextFactory` with its own `--provider`.

## 7. UI

None directly. Settings → Storage (spec 20) shows data directory, database provider, sizes and backup actions.

## 8. Configuration & security

- `Otomo:Database:*` keys (spec 00 §6).
- Secrets are only decrypted in memory at the point of use. API responses return `Secret` metadata only (`Hint`, never `CipherText`).
- `DataDir` permissions: the server creates it with mode `0700` on Unix.
- PostgreSQL connection strings may contain passwords; they are read from config/env only, never stored in the database.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| ✅ DM-01 | Create `Otomo.Core` base types: `WorkspaceEntity`, all enums from §4, `ModelRef`, `FileRef`, entry payload records (§4.4), `WellKnownIds`, `OtomoException` | Builds with no warnings; every enum and record in §4 exists with the listed members; payload records round-trip through `System.Text.Json` (test) |
| ✅ DM-02 | Add entity classes for §4.2–§4.11 in `Otomo.Core/Entities` | One class per table; fields and types match the tables above |
| ✅ DM-03 | `Otomo.Persistence`: `OtomoDbContext`, one `IEntityTypeConfiguration<T>` per entity, snake_case naming, string enums, `JsonValueConverter<T>`, indexes and unique constraints from §4 | `dotnet build` passes; the model builds for both providers (test creates the model for each) |
| ✅ DM-04 | Provider switch + migrations assemblies `Otomo.Persistence.Sqlite` and `.Postgres`, design-time factory that takes `--provider`; initial migration `Initial` for both | `dotnet ef migrations has-pending-model-changes` reports none for both; `scripts/ef.sh add <Name>` adds a migration to both assemblies |
| ✅ DM-05 | `IWorkspaceContext`, global query filters on all `WorkspaceEntity` types, `SaveChanges` interceptor for `WorkspaceId`, timestamps, `CreatedByUserId`, `ConcurrencyStamp` | Test: an entity saved without setting those fields gets them; a query under workspace A cannot see workspace B rows; a stale `ConcurrencyStamp` update throws `DbUpdateConcurrencyException` |
| ✅ DM-06 | `LocalDiskBlobStore`, `IFileService`, `BlobGarbageCollector` | Test: same content twice → one file; concurrent puts of the same content are safe; GC removes only unreferenced blobs older than 24 h |
| ✅ DM-07 | `DataProtectionSecretStore` with key ring in `DataDir/keys` | Test: create → reveal returns the value; ciphertext in the DB does not contain the plaintext; delete of a referenced secret → `409` error code `secret_in_use` |
| ✅ DM-08 | Startup: SQLite pragmas, pre-migration backup, auto-migrate, idempotent seeding with `WellKnownIds` | Fresh start creates the DB and seed rows; second start changes nothing; changing a built-in's content updates it in place |
| ✅ DM-09 | Reference-guard service: `IReferenceGuard.EnsureUnreferencedAsync(kind, id)` scanning current agent versions | Deleting a skill used by an agent's current version returns `409` with `errorCode = in_use` and the agent names |

## 10. Tests

- `Otomo.Persistence.Tests` runs every test against **SQLite** (file in a temp dir) and **PostgreSQL** (Testcontainers `postgres:17`, with pgvector image `pgvector/pgvector:pg17` so spec 11 can reuse it). PostgreSQL tests are skipped with a clear message when Docker is unavailable.
- Migration test: apply all migrations to an empty database for both providers, then assert `HasPendingModelChanges() == false`.
- Round-trip tests for every JSON column type.
- CI runs `dotnet ef migrations has-pending-model-changes` for both providers.

## 11. Open questions / later

- S3-compatible blob store for cloud deployments (interface is ready).
- Passphrase-protected key ring for `DataDir/keys` (for users who back up `DataDir` to untrusted storage).
- Full-text search over entries (thread search) — SQLite FTS5 vs. PostgreSQL `tsvector` behind one interface.
