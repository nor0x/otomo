using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>
/// A theme the user may apply to the whole app (spec 26 §6.7): <c>appWide</c> and without contrast errors. <c>theme</c>
/// holds the tokens as the SPA applies them; status and risk colors below 3:1 against the background are left out, so
/// they keep the defaults. Its background and CSS are never applied outside the home surface.
/// </summary>
public sealed record HomeAppThemeDto(string Ref, string Title, string PackKey, string PackTitle, HomeResolvedThemeDto Theme);

public sealed partial class HomePackService
{
    /// <summary>
    /// The themes that qualify as the app theme, built-in first, then by pack key: <c>appWide: true</c> and the contrast
    /// checks of §6.3 pass now (a pack saved under older rules is checked again).
    /// </summary>
    public async Task<IReadOnlyList<HomeAppThemeDto>> AppThemesAsync(CancellationToken ct)
    {
        var result = new List<HomeAppThemeDto>();
        await AddAppThemesAsync(BuiltIn(), Text(BuiltIn().Manifest, "title"), result, ct);
        var packs = await db.HomePacks.AsNoTracking().OrderBy(p => p.Key).Select(p => new { p.Id, p.Title }).ToListAsync(ct);
        foreach (var pack in packs)
        {
            await AddAppThemesAsync(await SnapshotAsync(pack.Id, null, ct), pack.Title, result, ct);
        }
        return result;
    }

    /// <summary>
    /// Checks the theme a user chooses as <c>appearance.appTheme</c>: <c>422 invalid_app_theme</c> unless it is one of
    /// <see cref="AppThemesAsync"/>.
    /// </summary>
    public async Task RequireAppThemeAsync(string reference, CancellationToken ct)
    {
        if (!HomeRef.TryParse(reference, null, out var themeRef))
        {
            throw OtomoException.Validation("invalid_app_theme", $"'{reference}' is not a theme reference '<author>/<pack>#<name>'.");
        }
        var themes = await AppThemesAsync(ct);
        if (!themes.Any(t => t.Ref == themeRef.ToString()))
        {
            throw OtomoException.Validation("invalid_app_theme",
                $"The theme {themeRef} cannot apply to the whole app: it does not exist, does not allow it (appWide), or does not pass the contrast checks.");
        }
    }

    private async Task AddAppThemesAsync(Snapshot pack, string packTitle, List<HomeAppThemeDto> result, CancellationToken ct)
    {
        if (!pack.Manifest.TryGetProperty("themes", out var themes) || themes.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var item in themes.EnumerateArray())
        {
            if (item.TryGetProperty("name", out var n) && n.GetString() is { } name && item.TryGetProperty("file", out var f) && f.GetString() is { } file
                && HasFile(pack, file))
            {
                var document = await ReadJsonAsync(pack, file, ct);
                if (!document.TryGetProperty("appWide", out var wide) || wide.ValueKind != JsonValueKind.True)
                {
                    continue;
                }
                List<HomePackIssue> errors = [], warnings = [];
                HomeContrast.Check(file, document, errors, warnings);
                if (errors.Count > 0)
                {
                    continue;
                }
                var reference = new HomeRef(pack.Key, name);
                var theme = Theme(reference, pack, document);
                theme = theme with
                {
                    Light = WithoutWeak(theme.Light, HomeContrast.WeakStatusTokens(document, "light")),
                    Dark = WithoutWeak(theme.Dark, HomeContrast.WeakStatusTokens(document, "dark")),
                };
                result.Add(new HomeAppThemeDto(reference.ToString(), theme.Title, pack.Key, packTitle, theme));
            }
        }
    }

    private static Dictionary<string, string>? WithoutWeak(IReadOnlyDictionary<string, string>? tokens, IReadOnlySet<string> weak) =>
        tokens?.Where(t => !weak.Contains(t.Key)).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
}
