using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Agents;

namespace Otomo.Runtime.Tools;

/// <summary>The tools of one agent for one run: what the model is told about and what the tool tasks execute.</summary>
public sealed class ToolSet
{
    private readonly Dictionary<string, IAgentTool> _byName;

    public ToolSet(IReadOnlyList<IAgentTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        Tools = tools;
        _byName = tools.ToDictionary(t => t.Descriptor.Name, StringComparer.Ordinal);
    }

    public static ToolSet Empty { get; } = new([]);

    public IReadOnlyList<IAgentTool> Tools { get; }

    public IEnumerable<string> Names => Tools.Select(t => t.Descriptor.Name);

    public IAgentTool? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>Declarations only: the model sees the tools, the runtime executes them (D3).</summary>
    /// <param name="ui">The run's context has the "Interactive UI" section: <c>ask_user</c> offers <c>ui</c> (spec 27 §5.5).</param>
    public IList<AITool> ToDeclarations(bool ui = false) =>
        [.. Tools.Select(t => (AITool)AIFunctionFactory.CreateDeclaration(t.Descriptor.Name, t.Descriptor.Description,
            t is Builtin.AskUserTool ask ? ask.DeclarationSchema(ui) : t.Descriptor.InputSchema))];
}

/// <summary>
/// Merges the tools of all <see cref="IToolProvider"/>s and keeps those the agent may use (spec 06 §5.3): configurable
/// built-ins only if listed in <see cref="ToolSettings.EnabledBuiltins"/> (<c>ask_user</c> always), and tools whose
/// <see cref="ToolNeeds"/> the agent's config and the environment meet.
/// </summary>
public sealed class ToolRegistry(IEnumerable<IToolProvider> providers, IRuntimeEnvironment environment, ILogger<ToolRegistry> log) : IToolRegistry
{
    public async ValueTask<ToolSet> ResolveAsync(Guid agentId, AgentConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        var context = new ToolProviderContext(agentId, config, environment);
        var enabled = new HashSet<string>(config.Tools.EnabledBuiltins, StringComparer.Ordinal) { BuiltinToolNames.AskUser };
        var tools = new List<IAgentTool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            foreach (var tool in await provider.GetToolsAsync(context, ct))
            {
                var d = tool.Descriptor;
                if (d.Source == ToolSource.Builtin && BuiltinToolNames.IsConfigurable(d.Name) && !enabled.Contains(d.Name))
                {
                    continue;
                }
                if (!NeedsMet(d.Needs, config))
                {
                    continue;
                }
                if (!names.Add(d.Name))
                {
                    log.LogWarning("Tool {Tool} is offered twice for agent {AgentId}; the first one is used", d.Name, agentId);
                    continue;
                }
                tools.Add(tool);
            }
        }
        return new ToolSet(tools);
    }

    private bool NeedsMet(ToolNeeds needs, AgentConfig config)
    {
        var sandbox = config.Sandbox.Enabled && environment.SandboxAvailable;
        if (needs.HasFlag(ToolNeeds.Sandbox) && !sandbox)
        {
            return false;
        }
        if (needs.HasFlag(ToolNeeds.Browser) && (config.Browser.Mode == BrowserMode.Off || !environment.SandboxAvailable))
        {
            return false;
        }
        return !needs.HasFlag(ToolNeeds.Knowledge) || config.Knowledge.KnowledgeBaseIds.Length > 0;
    }
}
