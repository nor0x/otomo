using System.Text;
using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.ExternalHarness;

/// <summary>
/// One vendor CLI (spec 08 §5): how it is installed and checked, how a run starts, and how its output becomes entries.
/// Adapters are pure apart from <see cref="GetStatusAsync"/>: they never read credentials and never act on what the
/// CLI prints (D16).
/// </summary>
public interface IExternalCliAdapter
{
    ExternalCliKind Kind { get; }

    /// <summary>npm package, binary, credential paths, sign-in command.</summary>
    CliInstallSpec Install { get; }

    /// <summary>
    /// The CLI versions this adapter's arguments and event mapping were checked against (spec 28 §6.12). Bumped when the
    /// fixtures are checked against a new release.
    /// </summary>
    CliVersionRange TestedVersions { get; }

    /// <summary>Installed? Which version? Signed in? The credential file is only checked for existence (stat), never read.</summary>
    Task<CliStatus> GetStatusAsync(ISandboxSession sandbox, CancellationToken ct);

    /// <summary>Command, arguments, environment (the API key only here), working folder and stdin of one CLI turn.</summary>
    ProcessStartSpec BuildStart(ExternalRunContext ctx);

    /// <summary>Files the CLI reads at launch (instructions, MCP config), by path in the sandbox; written before <see cref="BuildStart"/>'s process starts.</summary>
    IReadOnlyList<CliFile> BuildFiles(ExternalRunContext ctx);

    /// <summary>The command a terminal runs to continue a vendor session interactively (spec 08 §6.6).</summary>
    IReadOnlyList<string> ResumeCommand(string? sessionId);

    /// <summary>
    /// Limits the CLI wrote outside its output, read after the turn (spec 28 §6.7: Codex's session log); null when there
    /// are none. Reads only the CLI's own session files, never a credential.
    /// </summary>
    Task<IReadOnlyList<Otomo.Core.Entities.LimitWindow>?> ReadLimitsAsync(ISandboxSession sandbox, string? sessionId, DateTimeOffset now, CancellationToken ct);

    /// <summary>How a run uses a CLI account (spec 28 §6.4): links to create and env files for the CLI process.</summary>
    CliAccountSpec AccountSpec(CliAccountAuth auth);

    /// <summary>One JSON object per line; lines that are not JSON become <see cref="CliEvent.Text"/> events.</summary>
    IAsyncEnumerable<CliEvent> ParseAsync(Stream stdout, CancellationToken ct);

    /// <summary>Maps one event to entries, usage, the session ID and the turn's end. Unknown events become <c>external.event</c> entries.</summary>
    void Map(CliEvent evt, ExternalMappingContext map);
}

/// <summary>The oldest and newest CLI version an adapter is known to work with (spec 28 §6.12); SemVer strings.</summary>
public sealed record CliVersionRange(string Min, string Max);

/// <summary>
/// How a CLI is installed and signed in. <paramref name="Package"/> is the package's name in its
/// <see cref="PackageIndex"/>, installed by <see cref="Manager"/> (spec 33 §4, D93). <paramref name="CredentialPaths"/> are
/// checked for existence only. <paramref name="SkillsRoot"/> is where the CLI looks for personal skills;
/// <paramref name="ApiKeyEnv"/> are the variables that carry the API key into the CLI process.
/// </summary>
public sealed record CliInstallSpec(
    string Package,
    string Binary,
    IReadOnlyList<string> CredentialPaths,
    IReadOnlyList<string> ApiKeyEnv,
    IReadOnlyList<string> LoginCommand,
    string SkillsRoot)
{
    /// <summary>The tool that installs <see cref="Package"/>: <c>npm install -g</c> or <c>uv tool install</c>.</summary>
    public CliInstallManager Manager { get; init; } = CliInstallManager.Npm;

    /// <summary>Where release checks look for the newest version (spec 28 §6.12).</summary>
    public CliPackageIndex PackageIndex { get; init; } = CliPackageIndex.Npm;
}

/// <summary>How a CLI is installed (spec 33 §4, D93).</summary>
public enum CliInstallManager { Npm, Uv }

/// <summary>Where a CLI's releases are published (spec 33 §4, D93).</summary>
public enum CliPackageIndex { Npm, PyPI }

/// <summary>
/// How a run uses a CLI account (spec 28 §6.4, D82): symbolic links in the agent's sandbox (path → target on the mounted
/// account volume) and env files (variable → file on the account volume) for the CLI process. Neither holds a credential.
/// </summary>
public sealed record CliAccountSpec(IReadOnlyList<CliLink> Links, IReadOnlyDictionary<string, string> EnvFiles)
{
    public static readonly CliAccountSpec None = new([], new Dictionary<string, string>());
}

/// <summary>A symbolic link at <paramref name="Path"/> to <paramref name="Target"/>.</summary>
public sealed record CliLink(string Path, string Target);

/// <summary>The CLI account a run resolved to (spec 28 §6.11).</summary>
public sealed record RunAccount(
    Guid Id,
    string Name,
    ExternalCliKind Cli,
    CliAccountAuth Auth,
    CliAccountStatus Status,
    Guid? ApiKeySecretId,
    DateTimeOffset? TermsAcknowledgedAt);

/// <summary>CLI accounts as external runs see them (spec 28); the server implements it.</summary>
public interface ICliAccountRuntime
{
    /// <summary>The agent's account (its <c>AccountId</c>, else the CLI's default); null when there is none.</summary>
    Task<RunAccount?> ResolveAsync(ExternalCliConfig cli, CancellationToken ct);

    /// <summary>The account by ID; null when it was deleted.</summary>
    Task<RunAccount?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The agent's sandbox with its current account mounts (spec 28 §6.5): a running container with other mounts is
    /// recreated when no other run uses it.
    /// </summary>
    Task<ISandboxSession> PrepareSandboxAsync(Guid agentId, Guid runId, CancellationToken ct);

    /// <summary>Merges limit windows a run reported into the account's snapshot (newer wins, so a rerun changes nothing).</summary>
    Task ObserveLimitsAsync(Guid accountId, IReadOnlyList<Otomo.Core.Entities.LimitWindow> windows, CancellationToken ct);

    /// <summary>The CLI rejected the account's credential (spec 28 §6.11 step 5).</summary>
    Task MarkExpiredAsync(Guid accountId, CancellationToken ct);
}

/// <summary>What a status check found. <paramref name="SignedIn"/>: a credential file exists.</summary>
/// <summary>
/// What a status check found; <see cref="Path"/> is the binary <c>PATH</c> resolves (the agent's own install or a mounted
/// account's, spec 28 §6.5), when known.
/// </summary>
public sealed record CliStatus(bool Installed, string? Version, bool SignedIn, string? Path = null);

/// <summary>A file to write into the sandbox before the CLI starts.</summary>
public sealed record CliFile(string Path, string Content, string Mode = "0644");

/// <summary>Everything an adapter needs to start one turn of the CLI.</summary>
public sealed record ExternalRunContext
{
    public required Guid RunId { get; init; }
    public required Guid AgentId { get; init; }
    public required ExternalCliConfig Config { get; init; }

    /// <summary>The user's message for this turn.</summary>
    public required string Prompt { get; init; }

    /// <summary>The agent's instructions plus otomo's preamble.</summary>
    public required string Instructions { get; init; }

    /// <summary>The vendor session to resume; null starts a new one.</summary>
    public string? SessionId { get; init; }

    /// <summary>Where the run's own files go (<c>~/.otomo/cli/&lt;runId&gt;</c>).</summary>
    public required string RunDirectory { get; init; }

    /// <summary>The otomo MCP server inside the sandbox (the host bridge, spec 09 §5.4).</summary>
    public string McpUrl { get; init; } = $"http://127.0.0.1:{SandboxdApi.BridgePort}/mcp";

    /// <summary>
    /// With <see cref="ExternalCliAuth.ApiKey"/> or an API-key account; goes into the CLI process's environment and
    /// nowhere else.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>Env files of a CLI account (spec 28 §5.2): read by sandboxd when the process starts, never by otomo.</summary>
    public IReadOnlyDictionary<string, string>? EnvFiles { get; init; }

    /// <summary>Never prints the API key.</summary>
    public override string ToString() => $"ExternalRunContext {{ RunId = {RunId}, Cli = {Config.Cli}, ApiKey = {(ApiKey is null ? "none" : "***")} }}";
}

/// <summary>One line of CLI output. <see cref="Json"/> is undefined for <see cref="Text"/> lines.</summary>
public sealed record CliEvent(string Type, JsonElement Json, string? Line = null)
{
    public const string Text = "text";

    public static CliEvent FromLine(ReadOnlySpan<byte> line)
    {
        var trimmed = line.Trim("\r\n \t"u8);
        if (trimmed.IsEmpty)
        {
            return new CliEvent(Text, default, "");
        }
        try
        {
            using var doc = JsonDocument.Parse(trimmed.ToArray());
            var root = doc.RootElement.Clone();
            if (root.ValueKind == JsonValueKind.Object)
            {
                var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                return new CliEvent(type, root);
            }
            return new CliEvent("", root);
        }
        catch (JsonException)
        {
            return new CliEvent(Text, default, Encoding.UTF8.GetString(trimmed));
        }
    }

    public string? String(string name) => Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>A todo item of the CLI's plan.</summary>
public sealed record CliPlanItem(string Text, PlanItemStatus Status);

/// <summary>
/// One piece of a CLI tool result. For an image, <paramref name="Text"/> is the placeholder shown when it cannot be stored.
/// </summary>
public sealed record CliToolContent(string Text, CliImage? Image = null);

/// <summary>
/// An image of a CLI tool result: its bytes, or the file in the sandbox the CLI says it is in. Both come from tool output
/// and are untrusted: <see cref="CliToolImages"/> checks them.
/// </summary>
public sealed record CliImage(byte[]? Data, string? Path);

/// <summary>
/// The sink adapters map events into (spec 08 §6.3). The durable implementation turns the calls into entries, tool call
/// rows, the plan doc and run totals in the stream phase's commits; tests record them for golden files.
/// A message ID groups text, reasoning and tool calls of one CLI message into one assistant entry.
/// </summary>
public abstract class ExternalMappingContext
{
    public abstract void SessionStarted(string sessionId, string? model);

    public abstract void Text(string messageId, string text);

    public abstract void Reasoning(string messageId, string text);

    /// <summary>The CLI called a tool; <paramref name="name"/> is the CLI's name (stored as <c>cli.&lt;name&gt;</c>).</summary>
    public abstract void ToolCall(string messageId, string callId, string name, JsonElement arguments);

    /// <summary>The tool call's result, in the CLI's order; <paramref name="isError"/> marks a failed call.</summary>
    public abstract void ToolResult(string callId, bool isError, IReadOnlyList<CliToolContent> content);

    /// <summary>A tool call's result that is only text.</summary>
    public void ToolResult(string callId, bool isError, string content) => ToolResult(callId, isError, [new CliToolContent(content)]);

    public abstract void Plan(IReadOnlyList<CliPlanItem> items);

    public abstract void Error(string code, string message);

    /// <summary>Token counts of the turn so far (they replace earlier ones); cost in USD when the CLI reports it.</summary>
    public abstract void Usage(long inputTokens, long outputTokens, long cachedInputTokens, decimal? costUsd);

    /// <summary>The CLI reported the end of the turn.</summary>
    public abstract void Completed(bool success, string? errorMessage);

    /// <summary>An event with no better mapping.</summary>
    public abstract void Unmapped(string source, JsonElement evt);

    /// <summary>The time of a report that carries none of its own (spec 28 §6.7).</summary>
    public abstract DateTimeOffset Now { get; }

    /// <summary>Plan-limit windows the CLI reported (spec 28 §6.7); ignored for runs without a CLI account.</summary>
    public abstract void Limit(IReadOnlyList<Otomo.Core.Entities.LimitWindow> windows);
}

/// <summary>Error codes of external CLI runs (spec 08).</summary>
public static class ExternalCliErrors
{
    public const string NotInstalled = "external_cli_not_installed";
    public const string NotSignedIn = "external_cli_not_signed_in";
    public const string TermsNotAcknowledged = "external_cli_terms_required";
    public const string NotExternal = "external_cli_not_configured";
    public const string SandboxUnavailable = "sandbox_unavailable";
    public const string CliFailed = "external_cli_failed";
    public const string CliError = "external_cli_error";
    public const string ProcessLost = "external_cli_process_lost";
    public const string ApiKeyMissing = "external_cli_api_key_missing";
    public const string NoAccount = "external_cli_no_account";
    public const string AccountMismatch = "cli_account_mismatch";
    public const string LimitReached = "external_cli_limit_reached";
    public const string AccountNotMounted = "cli_account_not_mounted";
}

/// <summary>What the UI offers next to an error entry of an external run (spec 08 §6.2 <c>start</c>).</summary>
public static class ExternalCliActions
{
    public const string Install = "install";
    public const string SignIn = "signIn";
    public const string AcknowledgeTerms = "acknowledgeTerms";
    public const string ChooseAccount = "chooseAccount";
    public const string SignInAccount = "signInAccount";
    public const string Limits = "limits";
}
