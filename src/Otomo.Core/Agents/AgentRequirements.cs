namespace Otomo.Core.Agents;

/// <summary>Facts about a skill that agent validation needs.</summary>
public sealed record SkillFacts(string Name, bool HasScripts)
{
    /// <summary>Whether a skill ships scripts (files under <c>scripts/</c>), which need a sandbox to run.</summary>
    public static bool ShipsScripts(IEnumerable<SkillFile> manifest) =>
        manifest.Any(f => f.Path.StartsWith("scripts/", StringComparison.Ordinal));
}

/// <summary>Facts about an MCP server that agent validation needs.</summary>
public sealed record McpServerFacts(string Name, McpTransport Transport);

/// <summary>Facts about an output type that agent validation needs.</summary>
public sealed record OutputTypeFacts(string Name, OutputKind Kind, bool HasTemplate);

/// <summary>Facts about a catalog model that agent validation needs.</summary>
public sealed record ModelFacts(bool SupportsTools, bool SupportsVision, bool Hidden);

/// <summary>
/// What exists in the workspace for the IDs an <see cref="AgentConfig"/> references (spec 05 §4.1, §6.1).
/// Loaded by the server for one config, so <see cref="AgentRequirements"/> and <see cref="AgentConfigValidator"/>
/// stay pure.
/// </summary>
public sealed record AgentReferenceFacts
{
    public IReadOnlyDictionary<Guid, SkillFacts> Skills { get; init; } = new Dictionary<Guid, SkillFacts>();
    public IReadOnlyDictionary<Guid, McpServerFacts> McpServers { get; init; } = new Dictionary<Guid, McpServerFacts>();
    public IReadOnlySet<Guid> KnowledgeBases { get; init; } = new HashSet<Guid>();
    public IReadOnlyDictionary<Guid, OutputTypeFacts> OutputTypes { get; init; } = new Dictionary<Guid, OutputTypeFacts>();
    public IReadOnlySet<Guid> SandboxTemplates { get; init; } = new HashSet<Guid>();
    public IReadOnlySet<Guid> Agents { get; init; } = new HashSet<Guid>();
    public IReadOnlySet<Guid> Secrets { get; init; } = new HashSet<Guid>();

    /// <summary>Secrets that are a model provider connection's API key: never in a sandbox (D5, spec 32 §4).</summary>
    public IReadOnlySet<Guid> ModelKeySecrets { get; init; } = new HashSet<Guid>();

    /// <summary>CLI accounts that exist, with their CLI (spec 28).</summary>
    public IReadOnlyDictionary<Guid, ExternalCliKind> CliAccounts { get; init; } = new Dictionary<Guid, ExternalCliKind>();

    /// <summary>Provider connections that exist (enabled or not).</summary>
    public IReadOnlySet<Guid> Connections { get; init; } = new HashSet<Guid>();

    /// <summary>Catalog entries of the referenced models; missing means the catalog does not list the model.</summary>
    public IReadOnlyDictionary<ModelRef, ModelFacts> Models { get; init; } = new Dictionary<ModelRef, ModelFacts>();
    public ModelRef? WorkspaceDefaultModel { get; init; }

    /// <summary><c>features.sandbox == available</c> (spec 03).</summary>
    public bool SandboxAvailable { get; init; }
}

/// <summary>What an agent's configuration needs to work (spec 05 §4.1).</summary>
public sealed record AgentRequirements(
    bool NeedsSandbox,
    IReadOnlyList<string> SandboxReasons,
    bool NeedsToolModel,
    bool NeedsVisionModel)
{
    private static readonly OutputKind[] SandboxOutputKinds = [OutputKind.Pdf, OutputKind.Docx, OutputKind.Xlsx, OutputKind.Pptx];

    public static AgentRequirements Compute(AgentConfig config, AgentReferenceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(facts);
        var reasons = new List<string>();
        foreach (var tool in config.Tools.EnabledBuiltins.Where(BuiltinToolNames.NeedsSandbox).Distinct(StringComparer.Ordinal))
        {
            reasons.Add($"the {tool} tool");
        }
        foreach (var id in config.SkillIds)
        {
            if (facts.Skills.TryGetValue(id, out var skill) && skill.HasScripts)
            {
                reasons.Add($"skill '{skill.Name}' (has scripts)");
            }
        }
        foreach (var binding in config.McpServers)
        {
            if (facts.McpServers.TryGetValue(binding.McpServerId, out var server) && server.Transport == McpTransport.Stdio)
            {
                reasons.Add($"stdio MCP server '{server.Name}'");
            }
        }
        if (config.Browser.Mode != BrowserMode.Off)
        {
            reasons.Add($"the {config.Browser.Mode.ToString().ToLowerInvariant()} browser");
        }
        if (config.OutputTypeId is { } outputTypeId && facts.OutputTypes.TryGetValue(outputTypeId, out var output)
            && (SandboxOutputKinds.Contains(output.Kind) || (output.Kind == OutputKind.Code && output.HasTemplate)))
        {
            reasons.Add($"output type '{output.Name}'");
        }
        if (config.Harness.Kind == HarnessKind.ExternalCli)
        {
            reasons.Add("the external CLI harness");
        }
        if (config.Sandbox.SecretEnv.Count > 0)
        {
            reasons.Add("secret environment variables");
        }

        // Native agents always have ask_user, so they always need a model that can call tools. External CLIs bring
        // their own model.
        var needsTools = config.Harness.Kind == HarnessKind.Native;
        return new AgentRequirements(reasons.Count > 0, reasons, needsTools, config.Browser.Mode == BrowserMode.Headful);
    }
}
