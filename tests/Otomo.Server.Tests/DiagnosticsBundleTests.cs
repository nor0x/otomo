using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Server.About;
using Otomo.Server.Observability;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>OB-06: <c>GET /api/diagnostics</c> and the diagnostics bundle, which never contains a secret value.</summary>
public sealed class DiagnosticsBundleTests
{
    private const string ApiKeyValue = "sk-bundle-provider-key-5e1f0a";
    private const string TokenValue = "ghp_bundleTokenValue_77c2d9";
    private const string QuotedValue = "pa\"ss/word\\with-escapes-91";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Diagnostics_report_versions_storage_engine_and_scheduler()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();

        var response = await client.GetAsync("/api/diagnostics", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var diagnostics = (await response.Content.ReadFromJsonAsync<DiagnosticsDto>(OtomoJson.Options, Ct))!;

        var about = app.Services.GetRequiredService<AboutService>().Get();
        diagnostics.Versions.ShouldBe(new DiagnosticsVersionsDto(about.ServerVersion, about.Commit, about.ApiVersion, about.Runtime,
            about.OperatingSystem, about.Architecture, about.Mode));
        diagnostics.DataDir.ShouldBe(Path.GetFullPath(app.DataDir));
        diagnostics.Database.Provider.ShouldBe("Sqlite");
        diagnostics.Database.SizeBytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
        diagnostics.Storage.LogsBytes.ShouldBeGreaterThanOrEqualTo(0);
        diagnostics.SandboxEngine.Status.ShouldBe("disabled"); // Otomo:Sandbox:Provider=None in tests
        diagnostics.Scheduler.MaxConcurrency.ShouldBe(16);
        diagnostics.Scheduler.RunningPhases.ShouldBeGreaterThanOrEqualTo(0);
        diagnostics.Logging.OtlpExport.ShouldBeFalse();
        diagnostics.Logging.CaptureContent.ShouldBeFalse();
        diagnostics.StartedAt.ShouldBeLessThanOrEqualTo(diagnostics.GeneratedAt);
        diagnostics.UptimeSeconds.ShouldBeGreaterThanOrEqualTo(0);

        // Uptime follows the server's clock.
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        var later = (await client.GetFromJsonAsync<DiagnosticsDto>("/api/diagnostics", OtomoJson.Options, Ct))!;
        ((double)(later.UptimeSeconds - diagnostics.UptimeSeconds)).ShouldBe(300, tolerance: 1);
    }

    [Fact]
    public async Task The_bundle_needs_a_fresh_authentication()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();

        await (await client.GetAsync("/api/diagnostics/bundle", Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");
        await ConfirmAsync(client);
        var download = await client.GetAsync("/api/diagnostics/bundle", Ct);
        download.StatusCode.ShouldBe(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        download.Content.Headers.ContentDisposition!.FileName!.Trim('"').ShouldStartWith("otomo-diagnostics-");

        // The window ends after ten minutes.
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await (await client.GetAsync("/api/diagnostics/bundle", Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");
    }

    [Fact]
    public async Task The_bundle_contains_the_last_day_of_logs_and_no_secret_value()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        // Secrets with known values: two of the secrets page, one behind a provider connection.
        foreach (var (name, value) in new[] { ("Bundle token", TokenValue), ("Quoted", QuotedValue) })
        {
            (await client.PostAsJsonAsync("/api/secrets", new { name, value }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }
        var provider = await client.PostAsJsonAsync("/api/providers",
            new { name = "Bundle provider", kind = "OpenAICompatible", baseUrl = "http://127.0.0.1:9/v1", apiKey = ApiKeyValue }, OtomoJson.Options, Ct);
        provider.IsSuccessStatusCode.ShouldBeTrue(await provider.Content.ReadAsStringAsync(Ct));

        // Values that slipped into logs: through the logger (property names that look harmless, and one that does not) ...
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Otomo.Runtime.BundleTest");
        logger.LogWarning("Tool output mentioned {Text} and {ApiKey}", $"key={ApiKeyValue}", ApiKeyValue);
        logger.LogError(new InvalidOperationException($"request failed with token {TokenValue}"), "Call failed for {Url}", $"https://example.com/?q={QuotedValue}");
        // ... and stored rows, one of them older than a day.
        var now = app.Clock.GetUtcNow();
        await using (var db = app.CreateDbContext())
        {
            db.LogEvents.AddRange(
                new LogEvent
                {
                    WorkspaceId = WellKnownIds.DefaultWorkspace,
                    Timestamp = now.AddMinutes(-5),
                    Level = LogLevelName.Information,
                    Category = "Test",
                    Message = $"echo {TokenValue}",
                    Properties = JsonSerializer.SerializeToElement(new { note = QuotedValue, password = "hunter2-dropped", nested = new { secretValue = "x-dropped" } }),
                },
                new LogEvent { WorkspaceId = WellKnownIds.DefaultWorkspace, Timestamp = now.AddHours(-25), Level = LogLevelName.Information, Category = "Test", Message = "older than a day" });
            await db.SaveChangesAsync(Ct);
        }
        await RuntimeTestApp.WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            return await db.LogEvents.CountAsync(e => e.Category == "Otomo.Runtime.BundleTest", Ct) == 2;
        }, "the logged events in the database");

        await ConfirmAsync(client);
        var bytes = await client.GetByteArrayAsync("/api/diagnostics/bundle", Ct);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ShouldBe(["README.txt", "diagnostics.json", "logs.jsonl"]);
        var contents = new Dictionary<string, string>();
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            contents[entry.FullName] = await reader.ReadToEndAsync(Ct);
        }
        var everything = string.Concat(contents.Values) + Encoding.Latin1.GetString(bytes);
        foreach (var value in new[] { ApiKeyValue, TokenValue, QuotedValue, JsonEncodedText.Encode(QuotedValue).ToString(), "hunter2-dropped", "x-dropped" })
        {
            everything.ShouldNotContain(value, customMessage: value);
        }

        var logs = contents["logs.jsonl"].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonElement.Parse(l)).ToList();
        logs.ShouldContain(l => l.GetProperty("message").GetString() == $"echo {DiagnosticsService.Redacted}");
        logs.ShouldContain(l => l.GetProperty("category").GetString() == "Otomo.Runtime.BundleTest" && l.GetProperty("level").GetString() == "Error"
            && l.GetProperty("exception").GetString()!.Contains(DiagnosticsService.Redacted, StringComparison.Ordinal));
        logs.ShouldNotContain(l => l.GetProperty("message").GetString() == "older than a day");
        var stored = logs.Single(l => l.GetProperty("message").GetString()!.StartsWith("echo", StringComparison.Ordinal)).GetProperty("properties");
        stored.TryGetProperty("password", out _).ShouldBeFalse();
        stored.GetProperty("nested").TryGetProperty("secretValue", out _).ShouldBeFalse();
        // Oldest first.
        logs.Select(l => l.GetProperty("timestamp").GetDateTimeOffset()).ShouldBeInOrder();
        JsonElement.Parse(contents["diagnostics.json"]).GetProperty("versions").GetProperty("serverVersion").GetString().ShouldNotBeNullOrEmpty();
    }

    private static async Task ConfirmAsync(HttpClient client)
    {
        var confirmed = await client.PostAsJsonAsync("/api/auth/confirm", new { password = OtomoAppFactory.OwnerPassword }, Ct);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync(Ct));
    }
}
