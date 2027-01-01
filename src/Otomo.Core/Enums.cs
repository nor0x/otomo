namespace Otomo.Core;

// Every enum is stored as a string (max 32 characters) and serialized as a string in JSON.

public enum WorkspaceRole { Owner }

public enum DevicePlatform { Web, Windows, MacOS, Linux, IOS, Android }

public enum HarnessKind { Native, ExternalCli }

public enum AgentStatus { Idle, Running, WaitingForInput, Error, Disabled }

public enum ThreadOrigin { User, Job, Delegation, Webhook, Mention }

public enum RunOrigin { User, Job, Delegation, Webhook, Mention }

public enum RunStatus { Queued, Running, WaitingForInput, Completed, Failed, Cancelled, Interrupted }

public enum ToolSource { Builtin, Mcp, Workspace }

public enum ToolCallStatus { Pending, AwaitingApproval, Running, Succeeded, Failed, Denied, Interrupted, Cancelled }

public enum InputRequestKind { Question, Approval, Secret }

public enum InputRequestStatus { Pending, Answered, Expired, Cancelled }

public enum FileOrigin { ChatUpload, ToolOutput, Artifact, Knowledge, Skill, Avatar, OutputTemplate, HomePack }

/// <summary>Where a home pack comes from (spec 26 §3): shipped with the server, the workspace's own, or imported.</summary>
public enum HomePackKind { BuiltIn, Local, Installed }

public enum OutputKind { Markdown, Code, Chart, Html, Pdf, Docx, Xlsx, Pptx, Json, Custom, OpenUi }

public enum SandboxProviderKind { Docker }

public enum SandboxStatus { None, Provisioning, Running, Suspended, Stopped, Failed, Deleting }

public enum ProviderKind { OpenAI, Anthropic, OpenRouter, OpenAICompatible, Ollama, Fake, Mistral }

public enum ModelInfoSource { Discovered, Manual }

public enum SecretKind { ApiKey, Token, Password, OAuthToken, Generic }

public enum SkillSource { BuiltIn, Uploaded, Authored, AgentAuthored }

public enum McpTransport { Stdio, Http }

public enum McpAuth { None, Bearer, OAuth }

public enum ToolApprovalOverride { Inherit, AlwaysAsk, NeverAsk }

public enum KnowledgeBaseStatus { Ready, Indexing, NeedsReindex, Error }

public enum KnowledgeSourceKind { Upload, Url, Artifact, AgentWritten }

public enum KnowledgeDocumentStatus { Pending, Extracting, Chunking, Embedding, ExtractingGraph, Ready, Failed }

public enum OutputDelivery { Message, Artifact }

public enum JobThreadPolicy { NewThreadPerRun, FixedThread }

public enum JobConcurrencyPolicy { Skip, Queue, Allow }

public enum JobTriggerKind { Cron, Webhook, Manual }

public enum JobRunStatus { Queued, Running, Succeeded, Failed, Skipped, Cancelled }

public enum NotificationKind { InputRequested, RunFailed, RunCompleted, JobFailed, SandboxFailed, System, GuestReplied, CliLimit, MemoryReflected, CliUpdate }

public enum PushSubscriptionKind { WebPush, Native }

public enum ModelPurpose { Chat, Embedding, GraphExtraction, Compaction, Title, Approval, Transcription, Memory }

/// <summary>Where speech is turned into text (spec 29 §4.1, D83).</summary>
public enum SpeechMode { Off, Local, Hosted }

public enum LogLevelName { Trace, Debug, Information, Warning, Error, Critical }

// Entry payload enums (§4.4)

public enum SubmissionSource { User, Job, Agent, Webhook }

public enum AssistantMessageState { Streaming, Complete, Aborted }

public enum ToolResultStatus { Ok, Error, Denied, Interrupted, Cancelled }

public enum InputAnsweredBy { User, Timeout, Cancelled }

public enum DelegationMode { Wait, Async }

public enum NoticeLevel { Info, Warning }

// Agent configuration enums (spec 05 §4, spec 08 §4, spec 15 §4)

public enum ReasoningEffort { Default, None, Low, Medium, High }

public enum BrowserMode { Off, Headless, Headful }

public enum ApprovalMode { Ask, Auto, Never }

public enum ExternalCliKind { ClaudeCode, Codex }

/// <summary>
/// <c>Account</c>: a CLI account of the workspace (spec 28), the default for new agents; <c>Subscription</c>: signed in
/// inside the agent's own sandbox (spec 08); <c>ApiKey</c>: an otomo secret injected into the CLI process.
/// </summary>
public enum ExternalCliAuth { Subscription, ApiKey, Account }

/// <summary>How a CLI account signs in (spec 28 §4.1).</summary>
public enum CliAccountAuth { Subscription, ApiKey }

public enum CliAccountStatus { NotSignedIn, SignedIn, Expired, Error }

/// <summary>How an account's installed CLI version relates to its adapter's tested range (spec 28 §6.12).</summary>
public enum CliCompatibility { Unknown, Tested, NewerThanTested, OlderThanSupported }

/// <summary>Whose CLI an external agent runs: its own install in the sandbox or a mounted account's (spec 28 §6.14).</summary>
public enum CliVersionSource { Agent, Account }

/// <summary>
/// How a CLI account's CLI is kept current (spec 28 §6.13): up to the adapter's tested version (the default), to the
/// newest release, only by hand, or held at a pinned version.
/// </summary>
public enum CliUpdatePolicy { AutomaticTested, Automatic, Manual, Pinned }

/// <summary>What a sandbox is for: an agent's computer, or the small container of a CLI account (spec 28 §6.6).</summary>
public enum SandboxPurpose { Agent, CliAccount }

/// <summary>State of a plan limit window or of a whole limit snapshot (spec 28 §4.2).</summary>
public enum LimitState { Ok, Warning, Reached }

/// <summary>Where a limit report came from: an agent's run or a check in the account sandbox.</summary>
public enum LimitSource { Run, Check }

public enum ExternalPermissionMode { AskOtomo, AcceptEdits, BypassAll }

/// <summary>How a guest turn ended (spec 23 §4.3, <c>guest.message</c>).</summary>
public enum GuestTurnStatus { Completed, Failed, Cancelled }

// Agent memory (spec 31 §3, §4)

public enum MemoryScope { User, Agent }

public enum MemoryType { User, Preference, Project, Fact, Reference, Feedback }

public enum MemoryStatus { Active, Suggested, Stale }

public enum MemorySource { Tool, Capture, Reflect, User }

public enum MemoryTrust { Stated, Inferred }

public enum MemoryReflectionStatus { Running, Completed, Failed, Skipped }

public enum MemoryCaptureMode { Off, Suggest, Auto }

/// <summary>The scope of memory items written without one (spec 31 §4).</summary>
public enum MemoryScopeDefault { User, Agent }
