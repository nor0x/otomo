using System.Net;
using System.Text.RegularExpressions;
using Otomo.Runtime.Tools.Builtin;

namespace Otomo.Runtime.SessionSecrets;

/// <summary>Names of session secrets (spec 30 §6.1): environment variable names that are not reserved.</summary>
public static partial class SessionSecretNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "PATH", "HOME", "USER", "SHELL", "PWD", "LANG", "TERM" };

    /// <summary>
    /// Loader variables, otomo's own, and those the external CLIs use for their own auth, so a session secret never
    /// stands in for the model key path (D5).
    /// </summary>
    private static readonly string[] ReservedPrefixes = ["LD_", "DYLD_", "OTOMO_", "ANTHROPIC_", "CLAUDE_", "OPENAI_", "CODEX_"];

    /// <summary>
    /// Null when <paramref name="name"/> can be a session secret. <paramref name="templateEnvNames"/> are the sandbox
    /// template's variables, which a session secret must never shadow.
    /// </summary>
    public static string? Problem(string? name, IReadOnlyCollection<string> templateEnvNames)
    {
        ArgumentNullException.ThrowIfNull(templateEnvNames);
        if (string.IsNullOrEmpty(name) || !Pattern().IsMatch(name))
        {
            return "A secret name is an environment variable name: an uppercase letter, then up to 63 uppercase letters, digits or underscores.";
        }
        if (Reserved.Contains(name) || ReservedPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
        {
            return $"{name} is reserved; choose another name.";
        }
        if (templateEnvNames.Contains(name, StringComparer.Ordinal))
        {
            return $"{name} is already set by the sandbox template; choose another name.";
        }
        return null;
    }

    /// <summary><c>$NAME</c> and <c>${NAME}</c> references in a command (the approval card's chips, spec 30 §6.3).</summary>
    public static IReadOnlyList<string> ReferencedIn(string text, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Reference().Matches(text))
        {
            found.Add(match.Groups["braced"].Success ? match.Groups["braced"].Value : match.Groups["plain"].Value);
        }
        return [.. names.Where(found.Contains).Order(StringComparer.Ordinal)];
    }

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,63}$")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"\$(?:\{(?<braced>[A-Z][A-Z0-9_]*)\}|(?<plain>[A-Z][A-Z0-9_]*))")]
    private static partial Regex Reference();
}

/// <summary>The hosts a session secret may be sent to by <c>web_fetch</c> (spec 30 §5.1, §6.5).</summary>
public static partial class SessionSecretHosts
{
    public const int MaxHosts = 10;

    /// <summary>
    /// Lowercased hosts, or a problem: at most <see cref="MaxHosts"/>; each a host name, a <c>*.</c> wildcard over one
    /// domain, or an IP address (private ranges only with <paramref name="allowPrivateNetworks"/>). No scheme, port or path.
    /// </summary>
    public static (string[] Hosts, string? Problem) Normalize(IReadOnlyList<string>? hosts, bool allowPrivateNetworks)
    {
        if (hosts is null || hosts.Count == 0)
        {
            return ([], null);
        }
        if (hosts.Count > MaxHosts)
        {
            return ([], $"At most {MaxHosts} allowed hosts.");
        }
        var result = new List<string>();
        foreach (var raw in hosts)
        {
            var host = (raw ?? "").Trim().ToLowerInvariant();
            if (IPAddress.TryParse(host.Trim('[', ']'), out var address))
            {
                if (!allowPrivateNetworks && PublicHttpFetcher.IsPrivate(address))
                {
                    return ([], $"{raw} is a private network address.");
                }
            }
            else if (!HostPattern().IsMatch(host))
            {
                return ([], $"'{raw}' is not a host name like api.github.com or *.example.com (no scheme, port or path).");
            }
            else if (host.StartsWith("*.", StringComparison.Ordinal) && !host[2..].Contains('.', StringComparison.Ordinal))
            {
                return ([], $"'{raw}' is too broad: a wildcard needs a domain such as *.example.com.");
            }
            if (!result.Contains(host, StringComparer.Ordinal))
            {
                result.Add(host);
            }
        }
        return ([.. result], null);
    }

    /// <summary>
    /// The request host matches one of the allowed hosts: exactly, or below the domain of a <c>*.</c> pattern
    /// (<c>*.example.com</c> matches <c>api.example.com</c>, not <c>example.com</c>).
    /// </summary>
    public static bool Matches(string host, IEnumerable<string> allowed)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(allowed);
        var normalized = host.Trim().TrimEnd('.').Trim('[', ']').ToLowerInvariant();
        foreach (var pattern in allowed)
        {
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                if (normalized.EndsWith(pattern[1..], StringComparison.Ordinal) && normalized.Length > pattern.Length - 1)
                {
                    return true;
                }
            }
            else if (string.Equals(normalized, pattern.Trim('[', ']'), StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    // A host name of letters, digits and hyphens per label, optionally starting with one "*." label.
    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)*[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex HostPattern();
}
