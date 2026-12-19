using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core.Entities;
using Otomo.Runtime.Skills;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>Offers <c>load_skill</c> to agents with skills, the output type's skill included (spec 12 §5.1, spec 14 §3).</summary>
public sealed class SkillToolProvider(LoadSkillTool loadSkill, IRuntimeStore? store = null) : IToolProvider
{
    public async ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Config.SkillIds.Length > 0 || ctx.Config.WorkspaceControl.Enabled)
        {
            return [loadSkill];
        }
        var ids = store is null ? [] : await Outputs.EffectiveSkills.IdsAsync(store, ctx.Config, ct);
        return ids.Length > 0 ? [loadSkill] : [];
    }
}

/// <summary>
/// <c>load_skill { name, file? }</c> (spec 12 §5.1): returns a skill's <c>SKILL.md</c> and its files with their sandbox paths,
/// or one file's text. Without a sandbox the scripts cannot run, so reference text files are included inline instead.
/// Skill content is untrusted data (D16): it is returned as a tool result and changes no decision of the runtime.
/// </summary>
public sealed class LoadSkillTool : IAgentTool
{
    public const string Name = "load_skill";

    /// <summary>Inline text of reference files when the agent has no sandbox (spec 12 §5.1).</summary>
    public const int MaxInlineBytes = 50 * 1024;

    /// <summary>One file returned with <c>file</c>.</summary>
    public const int MaxFileBytes = 200 * 1024;

    public ToolDescriptor Descriptor { get; } = new(
        Name,
        "Load one of your skills: returns its instructions (SKILL.md) and its files. Call it before a task that matches the skill. "
            + "With `file`, returns the text of one file of the skill (e.g. references/style.md).",
        BuiltinTools.Schema("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "The skill's name from the Skills list." },
            "file": { "type": "string", "description": "Optional: a file of the skill to read, relative to its folder." }
          },
          "required": ["name"],
          "additionalProperties": false
        }
        """),
        Otomo.Core.ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None,
        args => args.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null);

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var args = invocation.Arguments;
        var name = args.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;
        var file = args.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString()?.Trim().TrimStart('/') : null;
        if (string.IsNullOrEmpty(name))
        {
            return ToolResult.Error("invalid_arguments", "Give the skill's name.");
        }

        var services = invocation.Host.Services;
        var store = services.GetRequiredService<IRuntimeStore>();
        var skills = await store.GetSkillsAsync(await Outputs.EffectiveSkills.IdsAsync(store, invocation.Config, ct), ct);
        var skill = skills.FirstOrDefault(s => s.Name == name);
        if (skill is null)
        {
            return ToolResult.Error("skill_not_found",
                skills.Count == 0 ? $"There is no skill named '{name}'." : $"There is no skill named '{name}'. Your skills: {string.Join(", ", skills.Select(s => s.Name))}.");
        }
        var files = await services.GetRequiredService<ISkillContent>().ReadFilesAsync(skill, ct);
        return string.IsNullOrEmpty(file) ? Overview(skill, files, invocation.Config.Sandbox.Enabled) : ReadFile(skill, files, file);
    }

    private static ToolResult ReadFile(Skill skill, IReadOnlyDictionary<string, SkillFileContent> files, string path)
    {
        if (!files.TryGetValue(path, out var content))
        {
            return ToolResult.Error("skill_file_not_found", $"The skill '{skill.Name}' has no file '{path}'. Its files: {string.Join(", ", files.Keys)}.");
        }
        if (!IsText(content.Content))
        {
            return ToolResult.Error("binary_file", $"{path} is a binary file; use it from the sandbox at {SkillPaths.Folder(skill.Name)}/{path}.");
        }
        var text = Encoding.UTF8.GetString(content.Content);
        if (content.Content.Length > MaxFileBytes)
        {
            text = Encoding.UTF8.GetString(content.Content, 0, MaxFileBytes) + $"\n\n[Cut at {MaxFileBytes / 1024} KB.]";
        }
        return ToolResult.Text($"# {skill.Name}/{path}\n\n{text}");
    }

    private static ToolResult Overview(Skill skill, IReadOnlyDictionary<string, SkillFileContent> files, bool sandbox)
    {
        var folder = SkillPaths.Folder(skill.Name);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# Skill: {skill.Name}\n\n");
        if (files.TryGetValue("SKILL.md", out var md))
        {
            sb.Append(Encoding.UTF8.GetString(md.Content).TrimEnd()).Append("\n\n");
        }
        var others = files.Where(p => p.Key != "SKILL.md").OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        if (sandbox)
        {
            sb.Append(CultureInfo.InvariantCulture, $"## Files\n\nThe skill's folder in your sandbox is {folder}. Run its scripts with the shell tool.\n");
            foreach (var (path, content) in others)
            {
                sb.Append(CultureInfo.InvariantCulture, $"- {folder}/{path} ({Size(content.Content.Length)}{(content.Executable ? ", executable" : "")})\n");
            }
            if (others.Count == 0)
            {
                sb.Append("- (no other files)\n");
            }
        }
        else
        {
            sb.Append("## Files\n\nYou have no sandbox, so the skill's scripts cannot run. Follow the instructions without them.\n");
            var budget = MaxInlineBytes;
            var inline = new List<(string Path, string Text)>();
            foreach (var (path, content) in others)
            {
                var text = !path.StartsWith("scripts/", StringComparison.Ordinal) && IsText(content.Content) && content.Content.Length <= budget;
                sb.Append(CultureInfo.InvariantCulture, $"- {path} ({Size(content.Content.Length)}{(text ? ", included below" : "")})\n");
                if (text)
                {
                    budget -= content.Content.Length;
                    inline.Add((path, Encoding.UTF8.GetString(content.Content)));
                }
            }
            foreach (var (path, text) in inline)
            {
                sb.Append(CultureInfo.InvariantCulture, $"\n## {path}\n\n{text.TrimEnd()}\n");
            }
        }
        if (others.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\nTo read a file, call load_skill with {{\"name\": \"{skill.Name}\", \"file\": \"<path>\"}}.");
        }
        return ToolResult.Text(sb.ToString().TrimEnd());
    }

    private static string Size(int bytes) =>
        bytes < 1024 ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B") : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB");

    private static bool IsText(byte[] content)
    {
        if (Array.IndexOf(content, (byte)0) >= 0)
        {
            return false;
        }
        try
        {
            _ = new UTF8Encoding(false, true).GetString(content);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
