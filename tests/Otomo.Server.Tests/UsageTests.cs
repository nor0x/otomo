using System.Net;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Observability;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>OB-05: <c>GET /api/usage</c> and <c>/api/usage/summary</c> on SQLite and PostgreSQL.</summary>
public sealed class UsageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid ConnectionId = Guid.Parse("01900000-0000-7000-8000-0000000000cc");

    // Auckland is UTC+13 in December: 10:30Z on the 10th is 23:30 local, 11:30Z is already the 11th.
    private const string Zone = "Pacific/Auckland";
    private static readonly DateTimeOffset LateOn10th = new(2026, 11, 10, 10, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset EarlyOn11th = new(2026, 11, 10, 11, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LocalStartOf10th = new(2026, 11, 9, 11, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LocalStartOf12th = new(2026, 11, 11, 11, 0, 0, TimeSpan.Zero);

    public static TheoryData<DatabaseProvider> Providers => TestDatabase.Providers;

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Usage_is_grouped_by_local_day_agent_model_and_purpose(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await using var app = CreateApp(database);
        var client = await app.AuthenticatedClientAsync();
        var (alpha, beta) = await SeedAsync(app, Zone);
        await AddUsageAsync(app,
            Usage(LateOn10th, alpha, "m1", ModelPurpose.Chat, 100, 10, 5, 1_000),
            Usage(LateOn10th.AddMinutes(10), beta, "m2", ModelPurpose.Chat, 200, 20, 0, 3_000),
            Usage(EarlyOn11th, alpha, "m1", ModelPurpose.Compaction, 50, 5, 0, 500),
            Usage(EarlyOn11th.AddMinutes(1), null, "m2", ModelPurpose.Embedding, 1_000, 0, 0, 20),
            // Outside the range on both sides.
            Usage(LocalStartOf10th.AddTicks(-1), alpha, "m1", ModelPurpose.Chat, 9_999, 9_999, 0, 9_999),
            Usage(LocalStartOf12th, alpha, "m1", ModelPurpose.Chat, 9_999, 9_999, 0, 9_999));
        var range = $"from={Uri.EscapeDataString(LocalStartOf10th.ToString("O"))}&to={Uri.EscapeDataString(LocalStartOf12th.ToString("O"))}";

        // Days are local dates in the workspace's zone: the UTC day of all four records is the 10th.
        var days = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=day");
        days.TimeZone.ShouldBe(Zone);
        days.Rows.ShouldBe([
            new UsageRowDto("2026-11-10", null, null, null, 300, 30, 5, 0.004m, 2),
            new UsageRowDto("2026-11-11", null, null, null, 1_050, 5, 0, 0.00052m, 2),
        ]);

        var agents = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=agent");
        agents.Rows.ShouldBe([
            new UsageRowDto(beta.ToString(), "Beta", null, null, 200, 20, 0, 0.003m, 1),
            new UsageRowDto(alpha.ToString(), "Alpha", null, null, 150, 15, 5, 0.0015m, 2),
            new UsageRowDto(UsageReportService.NoAgentKey, null, null, null, 1_000, 0, 0, 0.00002m, 1),
        ]);

        var models = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=model");
        models.Rows.Select(r => (r.Key, r.Label, r.Calls, r.CostUsd)).ShouldBe([("m2", "Model Two", 2, 0.00302m), ("m1", "Model One", 2, 0.0015m)]);

        var purposes = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=purpose");
        purposes.Rows.Select(r => (r.Key, r.InputTokens)).ShouldBe([("Chat", 300L), ("Compaction", 50L), ("Embedding", 1_000L)]);

        // A split gives one row per key and series, for stacked charts.
        var stacked = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=day&splitBy=agent");
        stacked.Rows.Select(r => (r.Key, r.Series, r.SeriesLabel, r.Calls)).OrderBy(r => r.Key).ThenBy(r => r.SeriesLabel).ShouldBe([
            ("2026-11-10", alpha.ToString(), "Alpha", 1), ("2026-11-10", beta.ToString(), "Beta", 1),
            ("2026-11-11", UsageReportService.NoAgentKey, null, 1), ("2026-11-11", alpha.ToString(), "Alpha", 1),
        ]);
        var byModelAndPurpose = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=model&splitBy=purpose");
        byModelAndPurpose.Rows.Select(r => (r.Key, r.Series, r.InputTokens)).OrderBy(r => r.Key).ThenBy(r => r.Series).ShouldBe([
            ("m1", "Chat", 100L), ("m1", "Compaction", 50L), ("m2", "Chat", 200L), ("m2", "Embedding", 1_000L),
        ]);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Usage_of_one_agent_is_filtered_by_agent_id(DatabaseProvider provider)
    {
        // Spec 23 AF-08: the agent's Activity tab reads its own usage.
        await using var database = await TestDatabase.CreateAsync(provider);
        await using var app = CreateApp(database);
        var client = await app.AuthenticatedClientAsync();
        var (alpha, beta) = await SeedAsync(app, Zone);
        await AddUsageAsync(app,
            Usage(LateOn10th, alpha, "m1", ModelPurpose.Chat, 100, 10, 5, 1_000),
            Usage(LateOn10th.AddMinutes(10), beta, "m2", ModelPurpose.Chat, 200, 20, 0, 3_000),
            Usage(EarlyOn11th, alpha, "m2", ModelPurpose.Compaction, 50, 5, 0, 500),
            Usage(EarlyOn11th.AddMinutes(1), null, "m2", ModelPurpose.Embedding, 1_000, 0, 0, 20));
        var range = $"from={Uri.EscapeDataString(LocalStartOf10th.ToString("O"))}&to={Uri.EscapeDataString(LocalStartOf12th.ToString("O"))}";

        var days = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=day&agentId={alpha}");
        days.AgentId.ShouldBe(alpha);
        days.Rows.Select(r => (r.Key, r.InputTokens, r.Calls)).ShouldBe([("2026-11-10", 100L, 1), ("2026-11-11", 50L, 1)]);

        var models = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=model&agentId={alpha}");
        models.Rows.Select(r => (r.Key, r.Calls)).OrderBy(r => r.Key).ShouldBe([("m1", 1), ("m2", 1)]);

        var agents = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=agent&agentId={beta}");
        agents.Rows.Select(r => (r.Key, r.InputTokens)).ShouldBe([(beta.ToString(), 200L)]);

        var unknown = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=agent&agentId={Guid.CreateVersion7()}");
        unknown.Rows.ShouldBeEmpty();
        var all = await GetAsync<UsageReportDto>(client, $"/api/usage?{range}&groupBy=agent");
        all.AgentId.ShouldBeNull();
        all.Rows.Count.ShouldBe(3);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_summary_counts_from_local_midnights_and_lists_the_top_agents(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await using var app = CreateApp(database);
        var client = await app.AuthenticatedClientAsync();
        var (alpha, beta) = await SeedAsync(app, Zone);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Zone);
        var now = app.Clock.GetUtcNow();
        var today = UsageReportService.LocalMidnight(now, zone);
        await AddUsageAsync(app,
            Usage(today, alpha, "m1", ModelPurpose.Chat, 10, 1, 0, 100),
            Usage(today.AddMinutes(-1), beta, "m1", ModelPurpose.Chat, 20, 2, 0, 200),
            Usage(UsageReportService.LocalMidnight(today.AddDays(-6).AddHours(12), zone), beta, "m1", ModelPurpose.Chat, 40, 4, 0, 400),
            Usage(today.AddDays(-10), null, "m2", ModelPurpose.Embedding, 80, 0, 0, 800),
            Usage(today.AddDays(-40), alpha, "m1", ModelPurpose.Chat, 9_999, 0, 0, 9_999),
            Usage(now.AddMinutes(1), alpha, "m1", ModelPurpose.Chat, 9_999, 0, 0, 9_999));

        var summary = await GetAsync<UsageSummaryDto>(client, "/api/usage/summary");

        summary.TimeZone.ShouldBe(Zone);
        summary.Today.ShouldBe(new UsageTotalsDto(today, 10, 1, 0, 0.0001m, 1));
        (summary.Last7Days.InputTokens, summary.Last7Days.Calls).ShouldBe((70L, 3));
        (summary.Last30Days.InputTokens, summary.Last30Days.CostUsd).ShouldBe((150L, 0.0015m));
        summary.TopAgents.Select(a => (a.Key, a.Label)).ShouldBe([
            (UsageReportService.NoAgentKey, null), (beta.ToString(), "Beta"), (alpha.ToString(), "Alpha"),
        ]);
    }

    [Fact]
    public async Task Days_without_usage_are_filled_and_a_daylight_saving_day_is_one_day()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        await SeedAsync(app, "Europe/Berlin");
        // 25 October 2026 has 25 hours in Berlin (summer time ends).
        var from = new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 10, 27, 23, 0, 0, TimeSpan.Zero);
        await AddUsageAsync(app, Usage(new DateTimeOffset(2026, 10, 25, 23, 30, 0, TimeSpan.Zero), null, "m1", ModelPurpose.Chat, 1, 1, 0, 1));

        var days = await GetAsync<UsageReportDto>(client, $"/api/usage?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");

        days.GroupBy.ShouldBe(UsageGroupBy.Day);
        days.Rows.Select(r => (r.Key, r.Calls)).ShouldBe([("2026-10-25", 0), ("2026-10-26", 1), ("2026-10-27", 0)]);
    }

    [Fact]
    public async Task Invalid_parameters_and_other_workspaces_usage_are_refused_or_hidden()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        await SeedAsync(app, Zone);
        var other = await RunTraceTests.OtherWorkspaceAsync(app);
        await using (var db = app.CreateDbContext(new Otomo.Core.Abstractions.FixedWorkspaceContext(other)))
        {
            db.UsageRecords.Add(Usage(app.Clock.GetUtcNow().AddHours(-1), null, "secret-model", ModelPurpose.Chat, 1, 1, 0, 1));
            await db.SaveChangesAsync(Ct);
        }

        (await GetAsync<UsageReportDto>(client, "/api/usage?groupBy=model")).Rows.ShouldBeEmpty();
        (await GetAsync<UsageSummaryDto>(client, "/api/usage/summary")).Last30Days.Calls.ShouldBe(0);
        await ProblemAsync(client, "/api/usage?groupBy=week", "invalid_group_by");
        await ProblemAsync(client, "/api/usage?groupBy=agent&splitBy=agent", "invalid_split");
        await ProblemAsync(client, "/api/usage?groupBy=agent&splitBy=day", "invalid_split");
        await ProblemAsync(client, "/api/usage?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", "invalid_range");
        await ProblemAsync(client, "/api/usage?from=2024-01-01T00:00:00Z&to=2026-01-01T00:00:00Z", "invalid_range");
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Usage_is_grouped_by_source_and_totalled_on_connections_and_cli_accounts(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await using var app = CreateApp(database);
        var client = await app.AuthenticatedClientAsync();
        await SeedAsync(app, "UTC");
        var account = new CliAccount { Name = "Claude Max", Cli = ExternalCliKind.ClaudeCode, IsDefault = true, VolumeName = "otomo-cliacct-usage" };
        await using (var db = app.CreateDbContext())
        {
            db.CliAccounts.Add(account);
            await db.SaveChangesAsync(Ct);
        }
        var at = app.Clock.GetUtcNow().AddMinutes(-5);
        UsageRecord Cli(Guid? accountId, long cost, long value) => new()
        {
            ConnectionId = Guid.Empty,
            CliAccountId = accountId,
            ModelId = "claude-code:claude-sonnet-4-6",
            Purpose = ModelPurpose.Chat,
            InputTokens = 100,
            OutputTokens = 10,
            CostMicroUsd = cost,
            ValueMicroUsd = value,
            CreatedAt = at,
        };
        await AddUsageAsync(app,
            Usage(at, null, "m1", ModelPurpose.Chat, 100, 10, 0, 1_000),
            Cli(account.Id, 0, 5_000),   // a subscription: value at API prices, no cost
            Cli(account.Id, 0, 2_500),
            Cli(null, 300, 0));          // an agent signed in inside its own sandbox

        var sources = await GetAsync<UsageReportDto>(client, "/api/usage?groupBy=source");
        sources.Rows.Select(r => (r.Key, r.Label, r.Calls, r.CostUsd, r.ValueUsd)).OrderBy(r => r.Key, StringComparer.Ordinal).ShouldBe([
            ($"cli-account:{account.Id}", "Claude Max", 2, 0m, 0.0075m),
            ($"connection:{ConnectionId}", "Usage", 1, 0.001m, 0m),
            ("none", null, 1, 0.0003m, 0m),
        ]);
        (await GetAsync<UsageSummaryDto>(client, "/api/usage/summary")).Last30Days.ValueUsd.ShouldBe(0.0075m);

        // The account and the connection carry their own totals.
        var accountDto = await GetAsync<System.Text.Json.JsonElement>(client, $"/api/cli-accounts/{account.Id}");
        var month = accountDto.GetProperty("usage").GetProperty("last30Days");
        (month.GetProperty("calls").GetInt32(), month.GetProperty("costUsd").GetDecimal(), month.GetProperty("valueUsd").GetDecimal()).ShouldBe((2, 0m, 0.0075m));
        accountDto.GetProperty("usage").GetProperty("today").GetProperty("calls").GetInt32().ShouldBe(2);
        var connectionDto = await GetAsync<System.Text.Json.JsonElement>(client, $"/api/providers/{ConnectionId}");
        connectionDto.GetProperty("usage").GetProperty("last7Days").GetProperty("costUsd").GetDecimal().ShouldBe(0.001m);

        // The totals are cached briefly; new usage shows once the cache has expired.
        await AddUsageAsync(app, Cli(account.Id, 0, 1_000));
        app.Clock.Advance(TimeSpan.FromSeconds(31));
        (await GetAsync<System.Text.Json.JsonElement>(client, $"/api/cli-accounts/{account.Id}"))
            .GetProperty("usage").GetProperty("last30Days").GetProperty("calls").GetInt32().ShouldBe(3);
    }

    private static OtomoAppFactory CreateApp(TestDatabase database) => database.Provider == DatabaseProvider.Sqlite
        ? new OtomoAppFactory()
        : new OtomoAppFactory(new Dictionary<string, string?>
        {
            ["Otomo:Database:Provider"] = "Postgres",
            ["Otomo:Database:ConnectionString"] = database.ConnectionString,
            ["Otomo:Knowledge:Backend"] = "Sqlite",
        });

    /// <summary>Sets the workspace's zone and adds agents Alpha and Beta and models m1 and m2 with display names.</summary>
    private static async Task<(Guid Alpha, Guid Beta)> SeedAsync(OtomoAppFactory app, string zone)
    {
        await using var db = app.CreateDbContext();
        var workspace = await db.Workspaces.SingleAsync(w => w.Id == WellKnownIds.DefaultWorkspace, Ct);
        workspace.Settings = workspace.Settings with { TimeZone = zone };
        var alpha = new Agent { Name = "Alpha", Slug = "alpha" };
        var beta = new Agent { Name = "Beta", Slug = "beta" };
        db.Agents.AddRange(alpha, beta);
        db.ProviderConnections.Add(new ProviderConnection { Id = ConnectionId, Name = "Usage", Kind = ProviderKind.Fake });
        db.ModelInfos.AddRange(
            new ModelInfo { ConnectionId = ConnectionId, ModelId = "m1", DisplayName = "Model One", Source = ModelInfoSource.Manual },
            new ModelInfo { ConnectionId = ConnectionId, ModelId = "m2", DisplayName = "Model Two", Source = ModelInfoSource.Manual });
        await db.SaveChangesAsync(Ct);
        return (alpha.Id, beta.Id);
    }

    private static UsageRecord Usage(DateTimeOffset at, Guid? agentId, string model, ModelPurpose purpose, long input, long output, long cached, long costMicroUsd) => new()
    {
        AgentId = agentId,
        ConnectionId = ConnectionId,
        ModelId = model,
        Purpose = purpose,
        InputTokens = input,
        OutputTokens = output,
        CachedInputTokens = cached,
        CostMicroUsd = costMicroUsd,
        CreatedAt = at,
    };

    private static async Task AddUsageAsync(OtomoAppFactory app, params UsageRecord[] records)
    {
        await using var db = app.CreateDbContext();
        db.UsageRecords.AddRange(records);
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<T> GetAsync<T>(HttpClient client, string url)
    {
        var response = await client.GetAsync(url, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    private static async Task ProblemAsync(HttpClient client, string url, string errorCode)
    {
        var response = await client.GetAsync(url, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, url);
        (await response.Content.ReadFromJsonAsync<ProblemResponse>(Ct))!.ErrorCode.ShouldBe(errorCode, url);
    }
}
