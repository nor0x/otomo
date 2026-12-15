using Microsoft.Extensions.DependencyInjection;
using Otomo.Core.Agents;
using Otomo.Runtime;
using Otomo.Runtime.Outputs;
using Otomo.Runtime.Skills;
using Otomo.Sandbox;

namespace Otomo.ExternalHarness;

/// <summary>Files an external CLI reads besides its own: the agent's skills in the CLI's skills folder (spec 08 §5, EH-07).</summary>
public static class ExternalCliFiles
{
    /// <summary>The sync manifest otomo keeps in the CLI's skills folder; skills the user added there themselves stay.</summary>
    public const string ManifestName = ".otomo-skills.json";

    /// <summary>Copies the agent's enabled skills into the CLI's skills folder (<c>~/.claude/skills</c>, <c>~/.agents/skills</c>).</summary>
    public static async Task<SkillSyncResult> SyncSkillsAsync(ISandboxSession sandbox, IServiceProvider services, AgentConfig config, IExternalCliAdapter adapter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(adapter);
        var root = adapter.Install.SkillsRoot;
        var store = services.GetRequiredService<IRuntimeStore>();
        return await SkillSync.SyncAsync(sandbox, services, await EffectiveSkills.IdsAsync(store, config, ct), root, $"{root}/{ManifestName}", ct);
    }
}
