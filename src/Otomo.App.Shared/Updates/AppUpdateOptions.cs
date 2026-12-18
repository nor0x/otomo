using System.Reflection;
using System.Text.RegularExpressions;

namespace Otomo.App.Shared.Updates;

/// <summary>
/// Where app updates come from (spec 24 §5.3, D68): the GitHub repository the build names (<c>OtomoUpdateRepository</c>,
/// assembly metadata of this library), or a feed at a URL or in a folder from <c>OTOMO_UPDATE_URL</c>.
/// </summary>
public sealed partial record AppUpdateOptions
{
    /// <summary>The environment variable that replaces the source with a feed (the update test, mirrors).</summary>
    public const string FeedVariable = "OTOMO_UPDATE_URL";

    /// <summary>The assembly metadata key MSBuild's <c>OtomoUpdateRepository</c> becomes.</summary>
    public const string RepositoryMetadataKey = "OtomoUpdateRepository";

    /// <summary><c>https://github.com/&lt;owner&gt;/&lt;repo&gt;</c>, or null: no repository (updates disabled unless <see cref="Feed"/> is set).</summary>
    public string? Repository { get; init; }

    /// <summary>An <c>http(s)</c> URL or an absolute folder that holds <c>releases.&lt;rid&gt;.json</c> and its packages.</summary>
    public string? Feed { get; init; }

    /// <summary>The app runs from a package Windows updates (the MSIX).</summary>
    public bool ManagedElsewhere { get; init; }

    /// <summary>No progress window while the updater swaps the files (Linux: a single file move, spec 24 §6.3).</summary>
    public bool SilentApply { get; init; } = OperatingSystem.IsLinux();

    /// <summary>This build's version without build metadata.</summary>
    public string CurrentVersion { get; init; } = WithoutMetadata(OtomoAppVersion.Informational);

    /// <summary>A prerelease build also sees prerelease releases (spec 24 §6.2).</summary>
    public bool IsPrerelease => CurrentVersion.Contains('-', StringComparison.Ordinal);

    /// <summary>The page with every release, for builds that do not update themselves.</summary>
    public string? ReleasesUrl => Repository is null ? null : Repository + "/releases";

    /// <summary>The release page of <paramref name="version"/> (release tags are <c>v</c> plus the version, D51).</summary>
    public string? ReleaseUrl(string version) =>
        Repository is null || !VersionPattern().IsMatch(version) ? ReleasesUrl : $"{Repository}/releases/tag/v{version}";

    /// <summary>The options of this build: its repository metadata and the environment's feed.</summary>
    public static AppUpdateOptions FromBuild(bool managedElsewhere = false) => new()
    {
        Repository = CheckRepository(typeof(AppUpdateOptions).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == RepositoryMetadataKey)?.Value),
        Feed = CheckFeed(Environment.GetEnvironmentVariable(FeedVariable)),
        ManagedElsewhere = managedElsewhere,
    };

    /// <summary>A GitHub repository URL as <c>GithubSource</c> takes it, or null for anything else (<c>none</c> disables updates).</summary>
    public static string? CheckRepository(string? value)
    {
        var trimmed = value?.Trim().TrimEnd('/');
        return trimmed is { Length: > 0 } && RepositoryPattern().IsMatch(trimmed) ? trimmed : null;
    }

    /// <summary>An absolute <c>http(s)</c> URL or an absolute folder path, or null.</summary>
    public static string? CheckFeed(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return trimmed;
        }
        return Path.IsPathFullyQualified(trimmed) ? trimmed : null;
    }

    private static string WithoutMetadata(string version)
    {
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    [GeneratedRegex(@"^https://github\.com/[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$")]
    private static partial Regex VersionPattern();
}
