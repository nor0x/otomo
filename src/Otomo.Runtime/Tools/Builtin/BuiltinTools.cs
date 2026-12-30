using System.Text.Json;
using Otomo.Core.Agents;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>The built-in tool catalog (spec 06 §5.4).</summary>
public static class BuiltinTools
{
    public const string AskUser = BuiltinToolNames.AskUser;
    public const string UpdatePlan = "update_plan";
    public const string Wait = "wait";
    public const string WebFetch = "web_fetch";
    public const string PublishArtifact = "publish_artifact";
    public const string Shell = "shell";
    public const string ReadFile = "read_file";
    public const string WriteFile = "write_file";
    public const string EditFile = "edit_file";
    public const string ListFiles = "list_files";
    public const string SearchFiles = "search_files";
    public const string RequestSecret = BuiltinToolNames.RequestSecret;

    public static string[] DefaultSet => BuiltinToolNames.DefaultSet;

    public static string[] SandboxSet => BuiltinToolNames.SandboxSet;

    internal static JsonElement Schema(string json) => JsonElement.Parse(json);
}

/// <summary>
/// The built-in tools owned by spec 06: <c>update_plan</c>, <c>wait</c>, <c>web_fetch</c> and the file and shell tools on
/// top of the sandbox client (RT-12), <c>ask_user</c> (spec 15), <c>publish_artifact</c> (spec 14) and <c>request_secret</c>
/// (spec 30).
/// </summary>
public sealed class BuiltinToolProvider(UpdatePlanTool updatePlan, WaitTool wait, WebFetchTool webFetch, AskUserTool askUser, RequestSecretTool requestSecret) : IToolProvider
{
    private readonly IReadOnlyList<IAgentTool> _tools =
        [askUser, updatePlan, wait, webFetch, new PublishArtifactTool(), requestSecret, new ShellTool(), new ReadFileTool(), new WriteFileTool(), new EditFileTool(), new ListFilesTool(), new SearchFilesTool()];

    public ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct) => ValueTask.FromResult(_tools);
}
