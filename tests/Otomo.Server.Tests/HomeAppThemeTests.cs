using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Home;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-12: app-wide themes. Only themes with <c>appWide</c> that pass contrast are listed and may be chosen as
/// <c>appearance.appTheme</c>; weak status colors are left out of what applies; uninstalling the theme's pack resets it.
/// </summary>
public sealed class HomeAppThemeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ocean = """
        { "title": "Ocean", "scheme": "dark", "appWide": true,
          "tokens": { "background": "#0b1d2a", "foreground": "#e8f4ff", "surface": "#10293b", "primary": "#5eead4",
                      "primary-foreground": "#04121a", "muted-foreground": "#9cb8cc", "status-ok": "#22c55e", "status-error": "#1a2b3a" } }
        """;

    // Below 4.5:1: allowed only while it does not apply to the whole app.
    private const string Fog = """
        { "title": "Fog", "scheme": "light", "tokens": { "background": "#f4f4f4", "foreground": "#c8c8c8" } }
        """;

    private static async Task<Guid> LocalIdAsync(HttpClient client)
    {
        var page = (await client.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!;
        return page.Items.Single(p => p.Key == HomeRef.LocalKey).Id;
    }

    private static async Task<HttpResponseMessage> WriteLocalAsync(HttpClient client, object files)
    {
        var id = await LocalIdAsync(client);
        var get = await client.GetAsync($"/api/home/packs/{id}", Ct);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/home/packs/{id}/files") { Content = JsonContent.Create(new { files }) };
        request.Headers.IfMatch.Add(get.Headers.ETag!);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<HttpResponseMessage> SetAppThemeAsync(HttpClient client, string? theme)
    {
        var current = await client.GetAsync("/api/preferences/appearance", Ct);
        var value = (await current.Content.ReadFromJsonAsync<PreferenceDto>(OtomoJson.Options, Ct))!.Value;
        var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(value.GetRawText())!;
        document["appTheme"] = JsonSerializer.SerializeToElement(theme);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/preferences/appearance") { Content = JsonContent.Create(document) };
        request.Headers.IfMatch.Add(current.Headers.ETag!);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<string?> AppThemeAsync(HttpClient client)
    {
        var value = (await client.GetFromJsonAsync<PreferenceDto>("/api/preferences/appearance", OtomoJson.Options, Ct))!.Value;
        return value.GetProperty("appTheme").GetString();
    }

    [Fact]
    public async Task Only_app_wide_themes_that_pass_contrast_are_offered_and_can_be_chosen()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        (await AppThemeAsync(client)).ShouldBeNull();

        // An app-wide theme below 4.5:1 is not saved at all; the same colors without appWide are a warning only.
        var refused = await WriteLocalAsync(client, new Dictionary<string, string> { ["themes/fog.json"] = Fog.Replace("\"scheme\"", "\"appWide\": true, \"scheme\"", StringComparison.Ordinal) });
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync(Ct)).ShouldContain("contrast");
        (await WriteLocalAsync(client, new Dictionary<string, string> { ["themes/fog.json"] = Fog, ["themes/ocean.json"] = Ocean })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var themes = (await client.GetFromJsonAsync<List<HomeAppThemeDto>>("/api/home/app-themes", OtomoJson.Options, Ct))!;
        // The built-in pack's app-wide themes first (Pixel is not app-wide), then the stored packs'.
        themes.Select(t => t.Ref).ShouldBe(
            ["otomo/otomo#default", "otomo/otomo#mission", "otomo/otomo#terminal", "otomo/otomo#synthwave", "otomo/otomo#realm", "local/local#ocean"]);
        var ocean = themes[^1];
        (ocean.Title, ocean.PackKey, ocean.Theme.Scheme).ShouldBe(("Ocean", HomeRef.LocalKey, "dark"));
        // A status color too close to the background keeps the default; one that stands out applies.
        ocean.Theme.Dark!.ShouldContainKey("status-ok");
        ocean.Theme.Dark!.ShouldNotContainKey("status-error");
        ocean.Theme.Dark!["background"].ShouldBe("#0b1d2a");

        await (await SetAppThemeAsync(client, "local/local#fog")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_app_theme");
        await (await SetAppThemeAsync(client, "local/local#missing")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_app_theme");
        (await SetAppThemeAsync(client, "local/local#ocean")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await AppThemeAsync(client)).ShouldBe("local/local#ocean");
        (await SetAppThemeAsync(client, null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await AppThemeAsync(client)).ShouldBeNull();
    }

    [Fact]
    public async Task Uninstalling_the_pack_of_the_app_theme_resets_it()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        Guid packId;
        using (var scope = app.Services.CreateScope())
        {
            var files = new Dictionary<string, byte[]>
            {
                ["pack.json"] = Encoding.UTF8.GetBytes("""
                    { "schema": "otomo.pack/v1", "name": "sea", "title": "Sea", "version": "1.0.0", "author": { "id": "ana" }, "homeApi": 1,
                      "themes": [{ "name": "ocean", "file": "themes/ocean.json" }] }
                    """),
                ["themes/ocean.json"] = Encoding.UTF8.GetBytes(Ocean),
            };
            packId = (await scope.ServiceProvider.GetRequiredService<HomePackService>().InstallAsync(files, new HomePackSource("file", null, null, "test"), default, Ct)).Id;
        }
        (await SetAppThemeAsync(client, "ana/sea#ocean")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await client.DeleteAsync($"/api/home/packs/{packId}", Ct)).IsSuccessStatusCode.ShouldBeTrue();
        (await AppThemeAsync(client)).ShouldBeNull();
        var themes = (await client.GetFromJsonAsync<List<HomeAppThemeDto>>("/api/home/app-themes", OtomoJson.Options, Ct))!;
        themes.ShouldNotContain(t => t.PackKey == "ana/sea");
    }

    [Fact]
    public void Weak_status_colors_are_found_per_scheme()
    {
        var theme = JsonElement.Parse("""
            { "scheme": "both", "tokens": { "status-ok": "#ffffff", "dark": { "status-error": "var(--nothing)" }, "light": { "risk-high": "#b91c1c" } } }
            """);
        // White on the light default background is weak; a color that cannot be read is weak too.
        HomeContrast.WeakStatusTokens(theme, "light").ShouldBe(["status-ok"]);
        HomeContrast.WeakStatusTokens(theme, "dark").ShouldBe(["status-error"]);
    }
}
