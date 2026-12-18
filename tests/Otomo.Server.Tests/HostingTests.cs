using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Otomo.Persistence;
using Otomo.Persistence.Startup;
using Otomo.Server.Hosting;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-07 (CSRF, CORS), API-10 (SPA, OpenAPI), API-12 (health, bind safety).</summary>
public sealed class HostingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cookie_post_without_client_header_is_rejected()
    {
        await using var app = new OtomoAppFactory();
        using (await app.AuthenticatedClientAsync()) { }
        using var client = app.CreateClient();
        await (await client.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "csrf_header_missing");
    }

    [Fact]
    public async Task Cors_exposes_the_etag_and_content_disposition_to_the_native_apps()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/preferences/appearance");
        request.Headers.Add("Origin", "app://0.0.0.1");
        var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag.ShouldNotBeNull();
        var exposed = string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers"));
        exposed.ShouldContain("ETag", Case.Insensitive);
        exposed.ShouldContain("Content-Disposition", Case.Insensitive);
    }

    [Theory]
    [InlineData("https://0.0.0.1", true)]
    [InlineData("https://configured.example", true)]
    [InlineData("https://evil.example", false)]
    public async Task Cors_allows_native_and_configured_origins_only(string origin, bool allowed)
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Cors:AllowedOrigins:0"] = "https://configured.example" });
        using var client = app.CreateClient();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/meta");
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        var response = await client.SendAsync(preflight, Ct);
        response.Headers.Contains("Access-Control-Allow-Origin").ShouldBe(allowed);
        response.Headers.Contains("Access-Control-Allow-Credentials").ShouldBeFalse();
    }

    [Fact]
    public async Task Health_endpoints_report_live_and_ready()
    {
        await using var app = new OtomoAppFactory();
        using var client = app.CreateClient();
        (await client.GetAsync("/health/live", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/health/ready", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Ready_check_is_unhealthy_until_the_database_is_migrated()
    {
        var dir = Directory.CreateTempSubdirectory("otomo-ready-").FullName;
        try
        {
            var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System);
            services.AddOtomoPersistence(new ConfigurationBuilder().Build(), new OtomoDataPaths(dir));
            await using var provider = services.BuildServiceProvider();
            var initializer = provider.GetRequiredService<DatabaseInitializer>();
            var check = new DatabaseReadyCheck(initializer);

            (await check.CheckHealthAsync(new HealthCheckContext(), Ct)).Status.ShouldBe(HealthStatus.Unhealthy);
            await initializer.InitializeAsync(Ct);
            (await check.CheckHealthAsync(new HealthCheckContext(), Ct)).Status.ShouldBe(HealthStatus.Healthy);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Spa_deep_links_return_index_html_but_api_paths_do_not()
    {
        var spa = Directory.CreateTempSubdirectory("otomo-spa-").FullName;
        await File.WriteAllTextAsync(Path.Combine(spa, "index.html"), "<!doctype html><title>otomo</title>", Ct);
        Directory.CreateDirectory(Path.Combine(spa, "_app", "immutable"));
        await File.WriteAllTextAsync(Path.Combine(spa, "_app", "immutable", "app.js"), "export {}", Ct);
        try
        {
            await using var app = new OtomoAppFactory(new() { ["Otomo:SpaRoot"] = spa });
            using (await app.AuthenticatedClientAsync()) { }
            using var client = app.CreateClient();

            var deep = await client.GetAsync("/agents/x", Ct);
            deep.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await deep.Content.ReadAsStringAsync(Ct)).ShouldContain("<title>otomo</title>");

            var asset = await client.GetAsync("/_app/immutable/app.js", Ct);
            asset.Headers.CacheControl!.ToString().ShouldContain("immutable");

            (await client.GetAsync("/api/does-not-exist", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await client.GetAsync("/health/nope", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            Directory.Delete(spa, recursive: true);
        }
    }

    /// <summary>D53: a server archive serves the <c>wwwroot</c> beside its executable unless a SPA root is configured.</summary>
    [Fact]
    public void Server_mode_defaults_to_the_spa_beside_the_executable()
    {
        var folder = Directory.CreateTempSubdirectory("otomo-archive-").FullName;
        try
        {
            OtomoServerOptions.DefaultSpaRoot(OtomoHostMode.Server, folder).ShouldBeNull();
            Directory.CreateDirectory(Path.Combine(folder, "wwwroot"));
            OtomoServerOptions.DefaultSpaRoot(OtomoHostMode.Server, folder).ShouldBeNull(); // no index.html

            File.WriteAllText(Path.Combine(folder, "wwwroot", "index.html"), "<!doctype html>");
            OtomoServerOptions.DefaultSpaRoot(OtomoHostMode.Server, folder).ShouldBe(Path.Combine(folder, "wwwroot"));
            OtomoServerOptions.DefaultSpaRoot(OtomoHostMode.Embedded, folder).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("/srv/spa", "/srv/spa")]
    public void A_configured_spa_root_is_kept_and_an_empty_one_means_no_ui(string? configured, string? expected)
    {
        var values = new Dictionary<string, string?>();
        if (configured is not null)
        {
            values["Otomo:SpaRoot"] = configured;
        }
        var options = new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(OtomoServerOptions.Section).Get<OtomoServerOptions>() ?? new OtomoServerOptions();
        options.SpaRoot.ShouldBe(expected);
    }

    [Fact]
    public async Task An_empty_spa_root_serves_no_ui()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:SpaRoot"] = "" });
        using var client = app.CreateClient();
        (await client.GetAsync("/agents/x", Ct)).StatusCode.ShouldNotBe(HttpStatusCode.OK); // no SPA fallback
        app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OtomoServerOptions>>().Value.SpaRoot.ShouldBe("");
    }

    [Fact]
    public async Task OpenApi_document_is_served()
    {
        await using var app = new OtomoAppFactory();
        using var client = app.CreateClient();
        var doc = await client.GetStringAsync("/openapi/v1.json", Ct);
        doc.ShouldContain("\"Meta_Get\"");
        doc.ShouldContain("/api/devices/pairing");
    }

    [Fact]
    public async Task Binding_beyond_loopback_requires_a_setup_token()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Urls"] = "http://0.0.0.0:5280" });
        using var client = app.CreateWebClient();
        (await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct))!.SetupTokenRequired.ShouldBeTrue();
        await (await client.PostAsJsonAsync("/api/setup", new { displayName = "x", email = "x@example.com", password = "password123" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Forbidden, "setup_token_invalid");
    }

    [Fact]
    public async Task The_generated_setup_token_is_printed_to_the_console_and_works()
    {
        var console = new CapturingConsole();
        await using var app = new OtomoAppFactory(new() { ["Otomo:Urls"] = "http://0.0.0.0:5280" })
        {
            ExtraServices = s => s.AddSingleton<OperatorConsole>(console),
        };
        using var client = app.CreateWebClient();
        (await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct))!.SetupTokenRequired.ShouldBeTrue();

        var line = console.Lines.ShouldHaveSingleItem();
        line.ShouldStartWith("otomo setup token: ots_");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/setup")
        {
            Content = JsonContent.Create(new { displayName = "x", email = "x@example.com", password = "password123" }),
        };
        request.Headers.Add("X-Otomo-Setup-Token", line["otomo setup token: ".Length..]);
        (await client.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task An_empty_setup_token_setting_counts_as_unset(string configured)
    {
        // `OTOMO__AUTH__SETUPTOKEN: ${OTOMO_SETUP_TOKEN}` in a compose file gives "" when the variable is missing. That
        // must not make "" the token (setup without a header); the server generates one as if nothing were set.
        await using var app = new OtomoAppFactory(new() { ["Otomo:Urls"] = "http://0.0.0.0:5280", ["Otomo:Auth:SetupToken"] = configured })
        {
            ExtraServices = s => s.AddSingleton<OperatorConsole>(new CapturingConsole()),
        };
        using var client = app.CreateWebClient();
        (await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct))!.SetupTokenRequired.ShouldBeTrue();
        await (await client.PostAsJsonAsync("/api/setup", new { displayName = "x", email = "x@example.com", password = "password123" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Forbidden, "setup_token_invalid");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/setup")
        {
            Content = JsonContent.Create(new { displayName = "x", email = "x@example.com", password = "password123" }),
        };
        request.Headers.Add("X-Otomo-Setup-Token", configured);
        await (await client.SendAsync(request, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "setup_token_invalid");
    }

    private sealed class CapturingConsole : OperatorConsole
    {
        public List<string> Lines { get; } = [];

        public override void WriteLine(string message)
        {
            lock (Lines)
            {
                Lines.Add(message);
            }
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:5280", true)]
    [InlineData("http://localhost:5280", true)]
    [InlineData("http://[::1]:5280", true)]
    [InlineData("http://0.0.0.0:5280", false)]
    [InlineData("http://*:5280", false)]
    [InlineData("http://192.168.1.10:5280", false)]
    public void Loopback_detection(string url, bool loopback) => StartupService.IsLoopback(url).ShouldBe(loopback);
}
