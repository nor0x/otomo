namespace Otomo.Core.Agents;

/// <summary>
/// Replaces sections and lists that arrived as JSON <c>null</c> with their defaults, so code reading a config
/// never meets a null where the records declare a default (spec 05 §4).
/// </summary>
public static class AgentConfigNormalizer
{
    public static AgentConfig Normalize(this AgentConfig? config)
    {
        if (config is null)
        {
            return new AgentConfig();
        }
        var model = config.Model ?? new ModelSelection();
        var tools = config.Tools ?? new ToolSettings();
        var knowledge = config.Knowledge ?? new KnowledgeSettings();
        var sandbox = config.Sandbox ?? new SandboxSettings();
        var approval = config.Approval ?? new ApprovalPolicy();
        var delegation = config.Delegation ?? new DelegationSettings();
        var harness = config.Harness ?? new HarnessConfig();
        var memory = config.Memory ?? new MemorySettings();
        return config with
        {
            Instructions = config.Instructions ?? "",
            Variables = config.Variables ?? [],
            Model = model with { Fallbacks = model.Fallbacks ?? [] },
            Harness = harness.ExternalCli is { } cli ? harness with { ExternalCli = cli with { ExtraArgs = cli.ExtraArgs ?? [] } } : harness,
            Tools = tools with { EnabledBuiltins = tools.EnabledBuiltins ?? BuiltinToolNames.DefaultSet, Overrides = tools.Overrides ?? [] },
            SkillIds = config.SkillIds ?? [],
            McpServers = config.McpServers ?? [],
            Knowledge = knowledge with { KnowledgeBaseIds = knowledge.KnowledgeBaseIds ?? [] },
            Sandbox = sandbox with { Resources = sandbox.Resources ?? new SandboxResources(), SecretEnv = sandbox.SecretEnv ?? [] },
            Browser = config.Browser ?? new BrowserSettings(),
            Approval = approval with { Allow = approval.Allow ?? [], Block = approval.Block ?? [] },
            Context = config.Context ?? new ContextSettings(),
            Limits = config.Limits ?? new RunLimits(),
            Delegation = delegation with { AllowedAgentIds = delegation.AllowedAgentIds ?? [] },
            WorkspaceControl = config.WorkspaceControl ?? new WorkspaceControlSettings(),
            Colleagues = config.Colleagues ?? new ColleaguesConfig(),
            Ui = config.Ui ?? new UiSettings(),
            Memory = memory with { ReflectAt = memory.ReflectAt ?? new MemorySettings().ReflectAt },
        };
    }
}
