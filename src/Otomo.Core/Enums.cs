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

public enum InputRequestKind { Question, Approval }

public enum InputRequestStatus { Pending, Answered, Expired, Cancelled }

public enum FileOrigin { ChatUpload, ToolOutput, Artifact, Knowledge, Skill, Avatar, OutputTemplate, HomePack }

/// <summary>Where a home pack comes from (spec 26 §3): shipped with the server, the workspace's own, or imported.</summary>
public enum HomePackKind { BuiltIn, Local, Installed }

public enum OutputKind { Markdown, Code, Chart, Html, Pdf, Docx, Xlsx, Pptx, Json, Custom, OpenUi }

public enum SandboxProviderKind { Docker }

public enum SandboxStatus { None, Provisioning, Running, Suspended, Stopped, Failed, Deleting }

public enum ProviderKind { OpenAI, Anthropic, OpenRouter, OpenAICompatible, Ollama, Fake }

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

public enum NotificationKind { InputRequested, RunFailed, RunCompleted, JobFailed, SandboxFailed, System, GuestReplied }

public enum PushSubscriptionKind { WebPush, Native }

public enum ModelPurpose { Chat, Embedding, GraphExtraction, Compaction, Title, Approval, Transcription }

/// <summary>Where speech is turned into text (spec 28 §4.1, D79).</summary>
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

public enum ExternalCliAuth { Subscription, ApiKey }

public enum ExternalPermissionMode { AskOtomo, AcceptEdits, BypassAll }

/// <summary>How a guest turn ended (spec 23 §4.3, <c>guest.message</c>).</summary>
public enum GuestTurnStatus { Completed, Failed, Cancelled }
