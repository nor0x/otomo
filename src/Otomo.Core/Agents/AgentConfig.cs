namespace Otomo.Core.Agents;

// The full agent definition, stored as JSON in AgentVersion.Config (spec 05 §4).

public sealed record AgentConfig
{
    /// <summary>Markdown; supports <c>{{variables}}</c>.</summary>
    public string Instructions { get; init; } = "";
    public Dictionary<string, string> Variables { get; init; } = [];
    public ModelSelection Model { get; init; } = new();
    public HarnessConfig Harness { get; init; } = new();
    public ToolSettings Tools { get; init; } = new();
    public Guid[] SkillIds { get; init; } = [];
    public McpBinding[] McpServers { get; init; } = [];
    public KnowledgeSettings Knowledge { get; init; } = new();
    public Guid? OutputTypeId { get; init; }
    public SandboxSettings Sandbox { get; init; } = new();
    public BrowserSettings Browser { get; init; } = new();
    public ApprovalPolicy Approval { get; init; } = new();
    public ContextSettings Context { get; init; } = new();
    public RunLimits Limits { get; init; } = new();
    public DelegationSettings Delegation { get; init; } = new();
    public WorkspaceControlSettings WorkspaceControl { get; init; } = new();

    /// <summary>The colleagues section of the system prompt (spec 23 §6.7, D67); not a permission.</summary>
    public ColleaguesConfig Colleagues { get; init; } = new();

    /// <summary>Interactive UI in chat (spec 27 §4.1): the "Interactive UI" section and the repair loop of §6.5.</summary>
    public UiSettings Ui { get; init; } = new();

    /// <summary>Agent memory (spec 31 §4, D88); off by default.</summary>
    public MemorySettings Memory { get; init; } = new();
}

/// <summary>Agent memory settings (spec 31 §4).</summary>
public sealed record MemorySettings
{
    public const int MinContextBudgetTokens = 100;
    public const int MaxContextBudgetTokens = 4000;
    public const int MaxAutoRecallTopK = 20;
    public const int MinItems = 50;
    public const int MaxItemsLimit = 5000;
    public const int MaxReflectThreadsLimit = 200;
    public const int MinReflectInputTokens = 4000;
    public const int MaxReflectInputTokensLimit = 500_000;

    /// <summary>With memory off, the items stay but are neither shown to the agent nor written.</summary>
    public bool Enabled { get; init; }

    /// <summary>Offers the four memory tools.</summary>
    public bool Tools { get; init; } = true;
    public MemoryCaptureMode Capture { get; init; } = MemoryCaptureMode.Suggest;
    public bool Reflect { get; init; } = true;

    /// <summary><c>HH:mm</c> in the workspace time zone.</summary>
    public string ReflectAt { get; init; } = "03:00";

    /// <summary>The scope of items written without one.</summary>
    public MemoryScopeDefault DefaultScope { get; init; } = MemoryScopeDefault.User;

    /// <summary>Capture and reflection; null uses the workspace's small-task model, then its default model.</summary>
    public ModelRef? Model { get; init; }

    /// <summary>100–4000: the size of the memory block.</summary>
    public int ContextBudgetTokens { get; init; } = 800;

    /// <summary>0–20; 0 shows pinned items only.</summary>
    public int AutoRecallTopK { get; init; } = 5;

    /// <summary>50–5000 per agent; reflection consolidates toward it.</summary>
    public int MaxItems { get; init; } = 500;

    /// <summary>Deleting a thread deletes the items that came only from it.</summary>
    public bool ForgetWithThread { get; init; } = true;

    /// <summary>Threads read per reflection pass.</summary>
    public int MaxReflectThreads { get; init; } = 30;

    /// <summary>Input tokens per reflection pass, across its model calls.</summary>
    public int MaxReflectInputTokens { get; init; } = 60_000;
}

/// <summary>Generative UI settings (spec 27 §4.1).</summary>
public sealed record UiSettings
{
    public const int MaxRepairsLimit = 3;

    /// <summary>Includes the "Interactive UI" section: the agent may write <c>openui</c> blocks in its answers.</summary>
    public bool Inline { get; init; }

    /// <summary>0–3: feedback loops for invalid blocks in the final answer (§6.5).</summary>
    public int MaxRepairs { get; init; } = 1;
}

public sealed record ModelSelection
{
    /// <summary>Null means the workspace default model.</summary>
    public ModelRef? Primary { get; init; }

    /// <summary>Tried in order when the primary is rate limited or unavailable.</summary>
    public ModelRef[] Fallbacks { get; init; } = [];
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    public ReasoningEffort ReasoningEffort { get; init; } = ReasoningEffort.Default;
}

public sealed record HarnessConfig
{
    public HarnessKind Kind { get; init; } = HarnessKind.Native;

    /// <summary>Required when <see cref="Kind"/> is <see cref="HarnessKind.ExternalCli"/> (spec 08 §4).</summary>
    public ExternalCliConfig? ExternalCli { get; init; }
}

/// <summary>Spec 08 §4.</summary>
public sealed record ExternalCliConfig
{
    public ExternalCliKind Cli { get; init; }
    public string? Model { get; init; }
    public string? CliVersion { get; init; }
    public ExternalCliAuth Auth { get; init; } = ExternalCliAuth.Subscription;
    public Guid? ApiKeySecretId { get; init; }

    /// <summary>With <see cref="ExternalCliAuth.Account"/>: the CLI account; null uses the CLI's default account (spec 28).</summary>
    public Guid? AccountId { get; init; }
    public ExternalPermissionMode PermissionMode { get; init; } = ExternalPermissionMode.AskOtomo;
    public string[] ExtraArgs { get; init; } = [];
}

public sealed record ToolSettings
{
    public string[] EnabledBuiltins { get; init; } = BuiltinToolNames.DefaultSet;
    public Dictionary<string, ToolApprovalOverride> Overrides { get; init; } = [];
}

/// <summary>An MCP server attached to an agent; <paramref name="AllowedTools"/> null means all tools.</summary>
public sealed record McpBinding(Guid McpServerId, string[]? AllowedTools = null);

public sealed record KnowledgeSettings
{
    public Guid[] KnowledgeBaseIds { get; init; } = [];
    public bool AutoRetrieve { get; init; }
    public int AutoRetrieveTopK { get; init; } = 5;
    public bool AllowWrite { get; init; }
}

public sealed record SandboxSettings
{
    public bool Enabled { get; init; }

    /// <summary>Null means the workspace default template.</summary>
    public Guid? TemplateId { get; init; }
    public SandboxResources Resources { get; init; } = new();
    public int IdleSuspendMinutes { get; init; } = 30;

    /// <summary>
    /// Agent secret variables (spec 32): environment variable name → workspace <c>Secret</c> ID, decrypted for each of
    /// the agent's shell commands and CLI launches. References only, never values.
    /// </summary>
    public Dictionary<string, Guid> SecretEnv { get; init; } = [];
}

public sealed record BrowserSettings
{
    public BrowserMode Mode { get; init; } = BrowserMode.Off;
}

/// <summary>Spec 15 §4.</summary>
public sealed record ApprovalPolicy
{
    public ApprovalMode Mode { get; init; } = ApprovalMode.Ask;
    public string[] Allow { get; init; } = [];
    public string[] Block { get; init; } = [];

    /// <summary>Auto mode; null means the agent's own model.</summary>
    public ModelRef? AutoApproverModel { get; init; }

    /// <summary>0 waits forever; on timeout the request is rejected.</summary>
    public int TimeoutMinutes { get; init; }
}

public sealed record ContextSettings
{
    public int CompactAtPercent { get; init; } = 80;
    public int KeepRecentTurns { get; init; } = 6;
    public int MaxToolResultChars { get; init; } = 30_000;
}

public sealed record RunLimits
{
    public int MaxSteps { get; init; } = 50;
    public int MaxDurationMinutes { get; init; } = 120;
    public decimal? MaxCostUsd { get; init; }
}

public sealed record DelegationSettings
{
    public bool Enabled { get; init; }

    /// <summary>Empty with <see cref="Enabled"/> means any agent.</summary>
    public Guid[] AllowedAgentIds { get; init; } = [];
    public int MaxDepth { get; init; } = 2;
}

/// <summary>Spec 23 §6.7: whether the agent's system prompt lists its colleagues (other mentionable agents).</summary>
public sealed record ColleaguesConfig
{
    public bool Enabled { get; init; } = true;
}

public sealed record WorkspaceControlSettings
{
    /// <summary>Gives the workspace-control tools (spec 17); always approval-gated.</summary>
    public bool Enabled { get; init; }
}

/// <summary>
/// Names of the built-in tool sets (spec 06 §5.4). The tools themselves live in <c>Otomo.Runtime</c>;
/// the names are here so <see cref="AgentConfig"/> defaults do not depend on the runtime.
/// </summary>
public static class BuiltinToolNames
{
    public const string AskUser = "ask_user";

    public const string RequestSecret = "request_secret";

    public static string[] DefaultSet => [AskUser, "update_plan", "wait", "web_fetch", "publish_artifact", RequestSecret];

    public static string[] SandboxSet => ["shell", "read_file", "write_file", "edit_file", "list_files", "search_files"];

    /// <summary>
    /// Tools switched on through <see cref="ToolSettings.EnabledBuiltins"/>. Knowledge, skill, browser and delegation
    /// tools follow their own config sections instead (spec 06 §5.4).
    /// </summary>
    public static string[] Configurable => [.. DefaultSet, .. SandboxSet];

    public static bool IsConfigurable(string name) => Configurable.Contains(name, StringComparer.Ordinal);

    public static bool NeedsSandbox(string name) => SandboxSet.Contains(name, StringComparer.Ordinal);
}
