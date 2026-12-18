using System.Net;
using Otomo.Core;
using Otomo.Server.About;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 20 ST-10: versions, build information and the generated third-party license list.</summary>
public sealed class AboutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task About_lists_versions_and_every_shipped_package_with_its_license()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        using (var anonymous = app.CreateWebClient())
        {
            (await anonymous.GetAsync("/api/about", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var about = (await client.GetFromJsonAsync<AboutDto>("/api/about", OtomoJson.Options, Ct))!;
        about.ServerVersion.ShouldBe(ServerInfo.Version);
        about.ApiVersion.ShouldBe(MetaEndpoints.ApiVersion);
        about.Runtime.ShouldStartWith(".NET");
        about.DatabaseProvider.ShouldBe("Sqlite");

        // Both ecosystems, the packages a reader would look for, no duplicates and nothing without a license.
        about.Licenses.ShouldContain(p => p.Ecosystem == "nuget" && p.Name == "Cronos");
        about.Licenses.ShouldContain(p => p.Ecosystem == "nuget" && p.Name == "ModelContextProtocol");
        about.Licenses.ShouldContain(p => p.Ecosystem == "npm" && p.Name == "marked");
        about.Licenses.ShouldContain(p => p.Ecosystem == "npm" && p.Name == "svelte");
        about.Licenses.ShouldNotContain(p => p.Name == "vitest" || p.Name == "xunit.v3" || p.Name == "Shouldly");
        about.Licenses.Select(p => (p.Ecosystem, p.Name, p.Version)).ShouldBeUnique();
        about.Licenses.ShouldAllBe(p => p.License.Length > 0 && p.Url.Length > 0);

        foreach (var name in new[] { "Docker.DotNet", "YamlDotNet", "Npgsql" })
        {
            about.Licenses.ShouldContain(p => p.Ecosystem == "nuget" && p.Name == name, name);
        }

        var cronos = about.Licenses.First(p => p.Name == "Cronos");
        var text = (await client.GetFromJsonAsync<LicenseTextDto>(
            $"/api/about/license?ecosystem=nuget&name=Cronos&version={cronos.Version}", OtomoJson.Options, Ct))!;
        (text.License, text.HasTextOrUrl()).ShouldBe(("MIT", true));

        await (await client.GetAsync("/api/about/license?ecosystem=npm&name=left-pad&version=1.0.0", Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "package_not_found");
    }
}

internal static class LicenseTextExtensions
{
    public static bool HasTextOrUrl(this LicenseTextDto text) => text.Text is { Length: > 0 } || text.LicenseUrl is { Length: > 0 };
}
