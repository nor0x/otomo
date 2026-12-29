using System.Text.RegularExpressions;
using Otomo.Core;
using Otomo.ExternalHarness;
using Otomo.Server.Updates;

namespace Otomo.Server.CliAccounts;

/// <summary>
/// An account's CLI version against the npm registry's newest one and the adapter's tested range (spec 28 §6.12).
/// Versions come as the CLI prints them (<c>2.1.346 (Claude Code)</c>, <c>codex-cli 0.177.4</c>).
/// </summary>
public static partial class CliVersions
{
    /// <summary>The SemVer part of a CLI's <c>--version</c> line; null when there is none.</summary>
    public static SemanticVersion? Parse(string? text) =>
        text is not null && VersionPattern().Match(text) is { Success: true } match ? SemanticVersion.TryParse(match.Value) : null;

    /// <summary>Where the installed version stands against the tested range; <c>Unknown</c> without an installed version.</summary>
    public static CliCompatibility Compatibility(string? installed, CliVersionRange tested)
    {
        ArgumentNullException.ThrowIfNull(tested);
        if (Parse(installed) is not { } version)
        {
            return CliCompatibility.Unknown;
        }
        if (SemanticVersion.TryParse(tested.Min) is { } min && version < min)
        {
            return CliCompatibility.OlderThanSupported;
        }
        return SemanticVersion.TryParse(tested.Max) is { } max && version > max ? CliCompatibility.NewerThanTested : CliCompatibility.Tested;
    }

    /// <summary>Whether the registry's newest version is newer than the installed one.</summary>
    public static bool UpdateAvailable(string? installed, string? latest) =>
        Parse(installed) is { } current && SemanticVersion.TryParse(latest) is { } newest && newest > current;

    [GeneratedRegex(@"(?<![0-9.])(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?")]
    private static partial Regex VersionPattern();
}
