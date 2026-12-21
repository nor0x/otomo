using System.Net;
using System.Security.Cryptography;
using System.Text;
using Otomo.Server.Hosting;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>DP-09: the SPA's Content-Security-Policy and the security headers on the SPA, the API and health routes.</summary>
public sealed class SecurityHeadersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Bootstrap = "\n\t\t\t\t{\n\t\t\t\t\tconsole.log('kit');\n\t\t\t\t}\n\t\t\t";

    private static string Sha256(string text) => "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))) + "'";

    private static void ShouldHaveCommonHeaders(HttpResponseMessage response)
    {
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Headers.GetValues("Referrer-Policy").ShouldBe([SecurityHeaders.ReferrerPolicy]);
        var permissions = response.Headers.GetValues("Permissions-Policy").ShouldHaveSingleItem();
        permissions.ShouldContain("camera=()");
        permissions.ShouldContain("microphone=(self)");
        permissions.ShouldContain("geolocation=()");
        permissions.ShouldContain("fullscreen=(self)");
    }

    private static Dictionary<string, string> Directives(string csp) =>
        csp.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Split(' ', 2))
            .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "");

    private static async Task<string> SpaAsync()
    {
        var spa = Directory.CreateTempSubdirectory("otomo-spa-").FullName;
        await File.WriteAllTextAsync(Path.Combine(spa, "index.html"),
            $"<!doctype html><html><head><link href=\"/_app/immutable/app.js\" rel=\"modulepreload\"></head><body><div style=\"display: contents\"><script>{Bootstrap}</script></div><script src=\"/x.js\"></script></body></html>", Ct);
        Directory.CreateDirectory(Path.Combine(spa, "_app", "immutable"));
        await File.WriteAllTextAsync(Path.Combine(spa, "_app", "immutable", "app.js"), "export {}", Ct);
        return spa;
    }

    [Fact]
    public async Task The_spa_gets_the_strict_csp_with_the_hash_of_its_inline_bootstrap()
    {
        var spa = await SpaAsync();
        try
        {
            await using var app = new OtomoAppFactory(new()
            {
                ["Otomo:SpaRoot"] = spa,
                ["Otomo:Cors:AllowedOrigins:0"] = "https://app.example.com",
            });
            using (await app.AuthenticatedClientAsync()) { }
            using var client = app.CreateClient();

            foreach (var path in new[] { "/", "/agents/x", "/index.html" })
            {
                var page = await client.GetAsync(path, Ct);
                page.StatusCode.ShouldBe(HttpStatusCode.OK, path);
                ShouldHaveCommonHeaders(page);
                var d = Directives(page.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem());
                d["default-src"].ShouldBe("'self'");
                // Only SvelteKit's inline bootstrap, by hash; never unsafe-inline or eval for scripts.
                d["script-src"].ShouldBe("'self' " + Sha256(Bootstrap));
                d["style-src"].ShouldBe("'self' 'unsafe-inline'");
                d["img-src"].ShouldBe("'self' data: blob:");
                d["font-src"].ShouldBe("'self' data:");
                d["connect-src"].ShouldBe("'self' ws://localhost wss://localhost https://app.example.com");
                d["worker-src"].ShouldBe("'self'");
                d["frame-src"].ShouldBe("'self'");
                d["object-src"].ShouldBe("'none'");
                d["base-uri"].ShouldBe("'self'");
                d["form-action"].ShouldBe("'self'");
                d["frame-ancestors"].ShouldBe("'none'");
            }

            // Scripts and styles are not documents: the common headers, no policy of their own.
            var asset = await client.GetAsync("/_app/immutable/app.js", Ct);
            ShouldHaveCommonHeaders(asset);
            asset.Headers.Contains("Content-Security-Policy").ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(spa, recursive: true);
        }
    }

    [Fact]
    public async Task A_rebuilt_spa_gets_the_hash_of_its_new_bootstrap()
    {
        var spa = await SpaAsync();
        try
        {
            await using var app = new OtomoAppFactory(new() { ["Otomo:SpaRoot"] = spa });
            using (await app.AuthenticatedClientAsync()) { }
            using var client = app.CreateClient();
            (await client.GetAsync("/", Ct)).Headers.GetValues("Content-Security-Policy").Single().ShouldContain(Sha256(Bootstrap));

            var index = Path.Combine(spa, "index.html");
            await File.WriteAllTextAsync(index, "<!doctype html><script>start(2)</script>", Ct);
            File.SetLastWriteTimeUtc(index, DateTime.UtcNow.AddMinutes(1));
            var csp = (await client.GetAsync("/", Ct)).Headers.GetValues("Content-Security-Policy").Single();
            csp.ShouldContain(Sha256("start(2)"));
            csp.ShouldNotContain(Sha256(Bootstrap));
        }
        finally
        {
            Directory.Delete(spa, recursive: true);
        }
    }

    [Fact]
    public async Task Api_responses_get_the_security_headers_and_a_deny_all_policy()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        foreach (var path in new[] { "/api/meta", "/api/agents", "/api/does-not-exist" })
        {
            var response = await client.GetAsync(path, Ct);
            ShouldHaveCommonHeaders(response);
            response.Headers.GetValues("Content-Security-Policy").ShouldBe([SecurityHeaders.JsonPolicy], path);
        }

        var health = await client.GetAsync("/health/ready", Ct);
        ShouldHaveCommonHeaders(health);
    }

    [Fact]
    public void Inline_scripts_are_hashed_exactly_and_external_ones_are_skipped()
    {
        var html = "<script type=\"module\">a()</script><script src=\"/b.js\"></script><SCRIPT>\n c()\n</SCRIPT>";
        SpaContentSecurityPolicy.Hash(html).ShouldBe(" " + Sha256("a()") + " " + Sha256("\n c()\n"));
        SpaContentSecurityPolicy.Hash("<p>no scripts</p>").ShouldBe("");
    }
}
