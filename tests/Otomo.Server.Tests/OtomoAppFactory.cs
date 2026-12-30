using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core.Abstractions;
using Otomo.Persistence;
using Otomo.Server.Updates;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>An otomo server with a temp data folder and SQLite. One per test.</summary>
public sealed class OtomoAppFactory : WebApplicationFactory<Program>
{
    public const string OwnerEmail = "owner@example.com";
    public const string OwnerPassword = "correct horse battery";

    private readonly string _dataDir = Directory.CreateTempSubdirectory("otomo-server-").FullName;

    public OtomoAppFactory(Dictionary<string, string?>? settings = null)
    {
        Settings = settings ?? [];
    }

    public Dictionary<string, string?> Settings { get; }

    /// <summary>Starts at the real current time so cookie lifetimes behave normally.</summary>
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    /// <summary>
    /// Registers the system clock instead of <see cref="Clock"/>. For tests against a real container engine: its waits
    /// (sandboxd health, retries) use <see cref="TimeProvider"/> delays that the fake clock never ends.
    /// </summary>
    public bool UseSystemClock { get; set; }

    public string DataDir => _dataDir;

    /// <summary>Extra service registrations, set before the first client is created.</summary>
    public Action<IServiceCollection>? ExtraServices { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Otomo:DataDir", _dataDir);
        builder.UseSetting("Otomo:Sandbox:Provider", "None");
        builder.UseSetting("Serilog:MinimumLevel:Default", "Warning");
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(UseSystemClock ? TimeProvider.System : Clock);
            services.AddSingleton<IStartupFilter, RemoteAddressStartupFilter>();
            // The release check never reaches GitHub from a test (spec 25 §6.1); a test may set its own handler.
            services.AddHttpClient(ServerUpdateChecker.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new NoReleases());
            // Nor does the CLI release check reach npm (spec 28 §6.12): it fails quietly unless a test sets a handler.
            services.AddHttpClient(Otomo.Server.CliAccounts.CliReleaseFeed.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new NoCliReleases());
            ExtraServices?.Invoke(services);
        });
    }

    /// <summary>
    /// The test server sets no remote address. Requests count as coming from <c>127.0.0.1</c>, like the desktop app's,
    /// unless they carry <see cref="RemoteAddressHeader"/> (the address of a client on another machine, D47).
    /// </summary>
    public const string RemoteAddressHeader = "X-Test-Remote-Address";

    private sealed class RemoteAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = context.Request.Headers.TryGetValue(RemoteAddressHeader, out var value)
                    ? IPAddress.Parse(value.ToString())
                    : context.Connection.RemoteIpAddress ?? IPAddress.Loopback;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    /// <summary>The releases API of the test server: an empty list, so the update check is <c>upToDate</c>.</summary>
    private sealed class NoReleases : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") });
    }

    /// <summary>The npm registry of the test server: nothing there, so accounts show no newest version.</summary>
    private sealed class NoCliReleases : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>A client that sends the CSRF header, like the SPA and the native apps.</summary>
    public HttpClient CreateWebClient()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Otomo-Client", "test");
        return client;
    }

    /// <summary>Runs setup and returns a client signed in with the owner's cookie.</summary>
    public async Task<HttpClient> AuthenticatedClientAsync()
    {
        var client = CreateWebClient();
        var response = await client.PostAsJsonAsync("/api/setup", new { displayName = "Owner", email = OwnerEmail, password = OwnerPassword });
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return client;
    }

    /// <summary>Runs setup (if needed) and returns a client that authenticates with a new device token.</summary>
    public async Task<(HttpClient Client, string Token, Guid DeviceId)> DeviceClientAsync(bool setUp = true)
    {
        if (setUp)
        {
            using var owner = await AuthenticatedClientAsync();
        }
        using var anonymous = CreateWebClient();
        var response = await anonymous.PostAsJsonAsync("/api/auth/token",
            new { email = OwnerEmail, password = OwnerPassword, deviceName = "Test phone", platform = "Android" });
        response.EnsureSuccessStatusCode();
        var body = (await response.Content.ReadFromJsonAsync<DeviceTokenResponse>())!;
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.Token);
        return (client, body.Token, body.DeviceId);
    }

    /// <summary>A database context for arranging data directly.</summary>
    public OtomoDbContext CreateDbContext(IWorkspaceContext? workspace = null)
    {
        var scope = Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<Microsoft.EntityFrameworkCore.DbContextOptions<OtomoDbContext>>();
        return new OtomoDbContext(options, workspace ?? FixedWorkspaceContext.System);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
            // Harmless leftover in the temp folder.
        }
    }
}

public sealed record DeviceTokenResponse(Guid DeviceId, string Token);

public sealed record ProblemResponse(int Status, string Title, string? Detail, string ErrorCode, Dictionary<string, string[]>? Errors);
