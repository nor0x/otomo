using System.Net;
using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Server.Api;
using Otomo.Server.Observability;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>OB-07: <c>GET /api/logs</c>, newest first with filters and cursor pages, scoped to the workspace.</summary>
public sealed class LogEndpointTests
{
    // Every row of these tests has this category, so the server's own log lines (written meanwhile) stay out of the way.
    private const string Category = "Otomo.LogsTest";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Logs_are_filtered_and_paged_newest_first()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        var now = app.Clock.GetUtcNow();
        Guid agentId = Guid.CreateVersion7(), runId = Guid.CreateVersion7(), sandboxId = Guid.CreateVersion7();
        var other = await RunTraceTests.OtherWorkspaceAsync(app);
        await using (var db = app.CreateDbContext())
        {
            db.LogEvents.AddRange(
                Row(now.AddMinutes(-50), LogLevelName.Debug, "debug line", WellKnownIds.DefaultWorkspace, agentId: agentId),
                Row(now.AddMinutes(-40), LogLevelName.Information, "run started", WellKnownIds.DefaultWorkspace, agentId: agentId, runId: runId),
                Row(now.AddMinutes(-30), LogLevelName.Warning, "tool failed: Needle in output", WellKnownIds.DefaultWorkspace, agentId: agentId, runId: runId),
                Row(now.AddMinutes(-20), LogLevelName.Information, "sandbox built", WellKnownIds.DefaultWorkspace, sandboxId: sandboxId),
                Row(now.AddMinutes(-10), LogLevelName.Error, "server error", null),
                Row(now.AddMinutes(-5), LogLevelName.Error, "another workspace", other));
            await db.SaveChangesAsync(Ct);
        }

        // Newest first, the other workspace's event left out, the server's own (no workspace) included.
        var all = await ListAsync(client, "");
        all.Items.Select(e => e.Message).ShouldBe(["server error", "sandbox built", "tool failed: Needle in output", "run started", "debug line"]);
        all.NextCursor.ShouldBeNull();

        (await ListAsync(client, $"&agentId={agentId}")).Items.Count.ShouldBe(3);
        (await ListAsync(client, $"&runId={runId}")).Items.Select(e => e.Message).ShouldBe(["tool failed: Needle in output", "run started"]);
        (await ListAsync(client, $"&sandboxId={sandboxId}")).Items.Single().Message.ShouldBe("sandbox built");
        (await ListAsync(client, "&level=warning")).Items.Select(e => e.Level).ShouldBe([LogLevelName.Error, LogLevelName.Warning]);
        (await ListAsync(client, "&level=Information")).Items.Count.ShouldBe(4);
        var from = Uri.EscapeDataString(now.AddMinutes(-45).ToString("O"));
        var to = Uri.EscapeDataString(now.AddMinutes(-25).ToString("O"));
        (await ListAsync(client, $"&from={from}&to={to}")).Items.Select(e => e.Message).ShouldBe(["tool failed: Needle in output", "run started"]);

        // q searches message and category, ignoring case.
        var found = await GetAsync(client, "/api/logs?q=nEEDLE");
        found.Items.ShouldContain(e => e.Message == "tool failed: Needle in output");
        found.Items.ShouldAllBe(e => e.Message.Contains("needle", StringComparison.OrdinalIgnoreCase) || e.Category.Contains("needle", StringComparison.OrdinalIgnoreCase));
        (await GetAsync(client, "/api/logs?q=logstest")).Items.Count.ShouldBe(5);

        // Cursor pages continue where the last one ended.
        var first = await ListAsync(client, "&limit=2");
        first.Items.Select(e => e.Message).ShouldBe(["server error", "sandbox built"]);
        var second = await ListAsync(client, $"&limit=2&cursor={first.NextCursor}");
        second.Items.Select(e => e.Message).ShouldBe(["tool failed: Needle in output", "run started"]);
        var third = await ListAsync(client, $"&limit=2&cursor={second.NextCursor}");
        third.Items.Select(e => e.Message).ShouldBe(["debug line"]);
        third.NextCursor.ShouldBeNull();
    }

    [Fact]
    public async Task Secret_named_properties_are_left_out_and_bad_filters_are_rejected()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(WellKnownIds.DefaultWorkspace)))
        {
            var row = Row(app.Clock.GetUtcNow(), LogLevelName.Information, "with properties", WellKnownIds.DefaultWorkspace);
            // A row as an older sink might have written it: the API drops secret-named properties again.
            row.Properties = JsonSerializer.SerializeToElement(new { tool = "fetch", apiKey = "sk-old-row-value", nested = new { accessToken = "x", count = 3 } });
            db.LogEvents.Add(row);
            await db.SaveChangesAsync(Ct);
        }

        var properties = (await ListAsync(client, "")).Items.Single().Properties.ShouldNotBeNull();
        properties.GetProperty("tool").GetString().ShouldBe("fetch");
        properties.TryGetProperty("apiKey", out _).ShouldBeFalse();
        properties.GetProperty("nested").TryGetProperty("accessToken", out _).ShouldBeFalse();
        properties.GetProperty("nested").GetProperty("count").GetInt32().ShouldBe(3);

        await (await client.GetAsync("/api/logs?level=loud", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_level");
        await (await client.GetAsync("/api/logs?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_range");
        await (await client.GetAsync("/api/logs?cursor=nope", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_cursor");
        await (await client.GetAsync("/api/logs?q=" + new string('a', LogQueryService.MaxSearchLength + 1), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_query");
    }

    private static LogEvent Row(DateTimeOffset at, LogLevelName level, string message, Guid? workspaceId, Guid? agentId = null, Guid? runId = null,
        Guid? sandboxId = null) => new()
        {
            WorkspaceId = workspaceId,
            Timestamp = at,
            Level = level,
            Category = Category,
            Message = message,
            AgentId = agentId,
            RunId = runId,
            SandboxId = sandboxId,
        };

    private static Task<CursorPage<LogEventDto>> ListAsync(HttpClient client, string query) => GetAsync(client, "/api/logs?q=" + Category + query);

    private static async Task<CursorPage<LogEventDto>> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<CursorPage<LogEventDto>>(OtomoJson.Options, Ct))!;
    }
}
