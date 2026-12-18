using Otomo.Core.Entities;

namespace Otomo.Runtime.Skills;

/// <summary>A file of a skill as the runtime sees it.</summary>
public sealed record SkillFileContent(byte[] Content, bool Executable);

/// <summary>Reads the files of a stored skill (spec 12 §4: the folder is kept as a zip); implemented by the server.</summary>
public interface ISkillContent
{
    /// <summary>The skill's files by relative path, for the skill's current <see cref="Skill.ContentHash"/>.</summary>
    Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(Skill skill, CancellationToken ct);
}

/// <summary>Where skills live inside a sandbox (spec 12 §6).</summary>
public static class SkillPaths
{
    /// <summary>In the sandbox user's home (sandboxd expands <c>~</c>).</summary>
    public const string Root = "~/.otomo/skills";

    /// <summary>The sync manifest: skill name → content hash.</summary>
    public const string Manifest = Root + "/.manifest.json";

    /// <summary>A skill's folder as the agent sees it (in prompts and tool results).</summary>
    public static string Folder(string name) => $"{Root}/{name}";
}
