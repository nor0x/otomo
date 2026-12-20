using System.Text;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;

namespace Otomo.Runtime.Outputs;

/// <summary>
/// The "Output contract" section of the system prompt (spec 14 §6, spec 06 §5.5): what to produce, how to hand it over,
/// the contract text with <c>{{template.path}}</c> rendered, the JSON schema for structured output, and for Artifact
/// delivery the instruction to call <c>publish_artifact</c>.
/// </summary>
public static class OutputContract
{
    public const string TemplatePathVariable = "template.path";

    /// <summary>What <c>{{template.path}}</c> becomes for an output type without a template.</summary>
    public const string NoTemplate = "(no template)";

    public static string Render(OutputType output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var kind = OutputKinds.Name(output.Kind);
        var hasTemplate = output.TemplateFileId is not null;
        var templatePath = hasTemplate ? OutputTemplates.Folder(OutputTemplates.Slug(output)) : NoTemplate;
        var delivery = output.Validation.Delivery;
        var sb = new StringBuilder();
        sb.Append("Produce: ").Append(output.Name).Append(" (").Append(kind).Append("), delivered ")
            .Append(delivery == OutputDelivery.Message ? "in your final answer" : "as a published artifact").Append(".\n\n");

        var contract = Context.ContextBuilder.RenderVariables(output.Contract.Trim(), new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TemplatePathVariable] = templatePath,
        });
        if (contract.Length > 0)
        {
            sb.Append(contract).Append("\n\n");
        }
        if (output.Kind is (OutputKind.Json or OutputKind.Custom) && output.Validation.ValidateJsonSchema && !string.IsNullOrWhiteSpace(output.JsonSchema))
        {
            sb.Append("The JSON must validate against this JSON schema:\n\n```json\n").Append(output.JsonSchema.Trim()).Append("\n```\n\n");
        }
        if (hasTemplate)
        {
            sb.Append("A template for this output is in `").Append(templatePath)
                .Append("/`. Copy it into your workspace and build on it; do not change the template folder itself.\n\n");
        }
        if (delivery == OutputDelivery.Artifact)
        {
            sb.Append("When the output is ready, call publish_artifact with kind \"").Append(kind).Append('"')
                .Append(output.Kind switch
                {
                    OutputKind.Code => " and the project folder in `paths`.",
                    OutputKind.OpenUi => " and the program as `content`, or a folder with index.oui and its data/ files in `paths`.",
                    _ => " and the file in `paths`.",
                })
                .Append(" To change something you already published, publish again with the artifactId it returned: that adds a new version.");
            if (output.Validation.AllowedMimeTypes.Length > 0)
            {
                sb.Append(" The artifact must contain a file of type ").Append(string.Join(" or ", output.Validation.AllowedMimeTypes)).Append('.');
            }
        }
        else if (output.Validation.AutoPublishMessage)
        {
            sb.Append("Your final answer is saved as an artifact automatically; do not call publish_artifact for it.");
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>The skills a run uses: the agent's skills plus the output type's skill (spec 14 §3: "optional template and skill").</summary>
public static class EffectiveSkills
{
    public static async Task<Guid[]> IdsAsync(IRuntimeStore store, AgentConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(config);
        if (config.OutputTypeId is not { } outputTypeId)
        {
            return IdsOf(config, null);
        }
        var output = await store.GetOutputTypeAsync(outputTypeId, ct);
        return IdsOf(config, output);
    }

    /// <summary>
    /// The agent's skills, the output type's skill, and for agents with workspace control the built-in
    /// <c>home-design</c> skill their home tools refer to (spec 26 §6.10).
    /// </summary>
    public static Guid[] IdsOf(AgentConfig config, OutputType? output)
    {
        ArgumentNullException.ThrowIfNull(config);
        var ids = output?.SkillId is { } skillId && !config.SkillIds.Contains(skillId) ? [.. config.SkillIds, skillId] : config.SkillIds;
        return config.WorkspaceControl.Enabled && !ids.Contains(HomeDesignSkill) ? [.. ids, HomeDesignSkill] : ids;
    }

    private static Guid HomeDesignSkill => WellKnownIds.BuiltInSkills["home-design"];
}
