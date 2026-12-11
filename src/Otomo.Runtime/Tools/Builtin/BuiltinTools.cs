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

    public static string[] DefaultSet => BuiltinToolNames.DefaultSet;

    public static string[] SandboxSet => BuiltinToolNames.SandboxSet;

    internal static JsonElement Schema(string json) => JsonElement.Parse(json);
}

/// <summary>
/// The built-in tools owned by spec 06 that need no other spec: <c>update_plan</c>, <c>wait</c> and <c>web_fetch</c>.
/// File and shell tools come with the sandbox client (RT-12); <c>ask_user</c> and <c>publish_artifact</c> with specs 15 and 14.
/// </summary>
public sealed class BuiltinToolProvider(UpdatePlanTool updatePlan, WaitTool wait, WebFetchTool webFetch) : IToolProvider
{
    private readonly IReadOnlyList<IAgentTool> _tools = [updatePlan, wait, webFetch];

    public ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct) => ValueTask.FromResult(_tools);
}
