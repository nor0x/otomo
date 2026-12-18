using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>
/// A reference to an item of a pack (spec 26 §4.1): <c>&lt;author&gt;/&lt;pack&gt;#&lt;name&gt;</c>. Inside a pack, a bare
/// <c>name</c> refers to the same pack.
/// </summary>
public sealed partial record HomeRef(string PackKey, string Name)
{
    /// <summary>The key of the built-in pack.</summary>
    public const string BuiltInKey = "otomo/otomo";

    /// <summary>The key of the workspace's local pack.</summary>
    public const string LocalKey = "local/local";

    /// <summary>The design the home page shows when nothing else is chosen.</summary>
    public static readonly HomeRef DefaultDesign = new(BuiltInKey, "room");

    public override string ToString() => $"{PackKey}#{Name}";

    /// <summary>A full reference, or <c>400 invalid_ref</c>.</summary>
    public static HomeRef Parse(string value) =>
        TryParse(value, null, out var reference)
            ? reference
            : throw OtomoException.Validation("invalid_ref", $"'{value}' is not a reference of the form <author>/<pack>#<name>.");

    /// <summary>A full reference, or a bare name resolved against <paramref name="currentPack"/> when one is given.</summary>
    public static bool TryParse(string? value, string? currentPack, [NotNullWhen(true)] out HomeRef? reference)
    {
        reference = null;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        var full = FullPattern().Match(value);
        if (full.Success)
        {
            reference = new HomeRef(full.Groups["pack"].Value, full.Groups["name"].Value);
            return true;
        }
        if (currentPack is not null && IsName(value))
        {
            reference = new HomeRef(currentPack, value);
            return true;
        }
        return false;
    }

    /// <summary>A pack, item or author name: <c>[a-z0-9][a-z0-9-]{0,39}</c>.</summary>
    public static bool IsName(string? value) => value is not null && NamePattern().IsMatch(value);

    /// <summary>A pack key: <c>&lt;author&gt;/&lt;name&gt;</c>.</summary>
    public static bool IsPackKey(string? value) => value is not null && KeyPattern().IsMatch(value);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}/[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^(?<pack>[a-z0-9][a-z0-9-]{0,39}/[a-z0-9][a-z0-9-]{0,39})#(?<name>[a-z0-9][a-z0-9-]{0,39})$")]
    private static partial Regex FullPattern();
}
