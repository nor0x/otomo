using System.Text.RegularExpressions;

namespace Otomo.Core.Agents;

/// <summary>
/// Environment variable names for secrets: session secrets (spec 30 §6.1) and agent secret variables (spec 32 §4).
/// </summary>
public static partial class SecretEnvNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "PATH", "HOME", "USER", "SHELL", "PWD", "LANG", "TERM" };

    /// <summary>
    /// Loader variables, otomo's own, and those the external CLIs use for their own auth, so a secret never stands in
    /// for the model key path (D5).
    /// </summary>
    private static readonly string[] ReservedPrefixes = ["LD_", "DYLD_", "OTOMO_", "ANTHROPIC_", "CLAUDE_", "OPENAI_", "CODEX_"];

    /// <summary>Null when <paramref name="name"/> is a valid, unreserved environment variable name for a secret.</summary>
    public static string? Problem(string? name)
    {
        if (string.IsNullOrEmpty(name) || !Pattern().IsMatch(name))
        {
            return "A secret name is an environment variable name: an uppercase letter, then up to 63 uppercase letters, digits or underscores.";
        }
        if (Reserved.Contains(name) || ReservedPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
        {
            return $"{name} is reserved; choose another name.";
        }
        return null;
    }

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,63}$")]
    private static partial Regex Pattern();
}
