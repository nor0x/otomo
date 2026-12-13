using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Runtime;
using Otomo.Runtime.Tools;
using Otomo.Server.Observability;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;
using SerilogEvent = Serilog.Events.LogEvent;

namespace Otomo.Server.Tests;

/// <summary>OB-02: the database log sink, its writer and retention.</summary>
public sealed class DatabaseLogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SerilogEvent Event(int i, LogEventLevel level = LogEventLevel.Information, string category = "Otomo.Server.Test", Guid? agentId = null)
    {
        var properties = new List<LogEventProperty>
        {
            new("SourceContext", new ScalarValue(category)),
            new("Index", new ScalarValue(i)),
        };
        if (agentId is { } id)
        {
            properties.Add(new LogEventProperty(RuntimeLogScope.AgentId, new ScalarValue(id)));
        }
        return new SerilogEvent(DateTimeOffset.UtcNow, level, null, new MessageTemplateParser().Parse("Event {Index}"), properties);
    }

    private static DatabaseLogSink Sink(int capacity = 10_000, string level = "Information") =>
        new(Options.Create(new OtomoLoggingOptions { DatabaseQueueCapacity = capacity, DatabaseMinimumLevel = level }));

    [Fact]
    public void Ten_thousand_events_per_second_do_not_block_the_caller_and_the_oldest_are_dropped()
    {
        // No writer runs: the database is "stuck". Logging must still return at once.
        var sink = Sink();
        for (var i = 0; i < 1000; i++)
        {
            sink.Emit(Event(i)); // warm up
        }
        while (sink.Reader.TryRead(out _))
        {
        }

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20_000; i++)
        {
            sink.Emit(Event(i));
        }
        watch.Stop();

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1), "20,000 events must be queued in well under 2 s");
        sink.Dropped.ShouldBe(10_000);
        sink.Reader.TryRead(out var first).ShouldBeTrue();
        ((ScalarValue)first!.Properties["Index"]).Value.ShouldBe(10_000, "the oldest events are the ones dropped");
    }

    [Fact]
    public void The_sink_takes_the_minimum_level_and_every_level_of_agent_categories_inside_agent_work()
    {
        var sink = Sink();
        var agent = Guid.CreateVersion7();
        sink.Accepts(Event(1, LogEventLevel.Information)).ShouldBeTrue();
        sink.Accepts(Event(2, LogEventLevel.Debug)).ShouldBeFalse();
        sink.Accepts(Event(3, LogEventLevel.Debug, "Otomo.Runtime.Tasks.RunTaskDefinition")).ShouldBeFalse("no agent");
        sink.Accepts(Event(4, LogEventLevel.Verbose, "Otomo.Runtime.Tasks.RunTaskDefinition", agent)).ShouldBeTrue();
        sink.Accepts(Event(5, LogEventLevel.Debug, "Otomo.Sandbox", agent)).ShouldBeTrue();
        sink.Accepts(Event(6, LogEventLevel.Debug, "Otomo.Server.Endpoints", agent)).ShouldBeFalse();
        Sink(level: "Warning").Accepts(Event(7, LogEventLevel.Information)).ShouldBeFalse();
    }

    [Fact]
    public void Rows_promote_ids_and_keep_other_properties_as_json()
    {
        var agent = Guid.CreateVersion7();
        var run = Guid.CreateVersion7();
        var e = new SerilogEvent(DateTimeOffset.UtcNow, LogEventLevel.Warning, new InvalidOperationException("boom"),
            new MessageTemplateParser().Parse("Tool {Tool} failed"),
        [
            new LogEventProperty("SourceContext", new ScalarValue("Otomo.Runtime.Tasks.ToolTaskDefinition")),
            new LogEventProperty("Tool", new ScalarValue("web_fetch")),
            new LogEventProperty(RuntimeLogScope.AgentId, new ScalarValue(agent)),
            new LogEventProperty(RuntimeLogScope.RunId, new ScalarValue(run)),
            new LogEventProperty(RuntimeLogScope.WorkspaceId, new ScalarValue(WellKnownIds.DefaultWorkspace)),
            new LogEventProperty(RuntimeLogScope.TraceId, new ScalarValue("0af7651916cd43dd8448eb211c80319c")),
        ]);

        var row = DatabaseLogSink.ToRow(e);

        row.Level.ShouldBe(LogLevelName.Warning);
        row.Category.ShouldBe("Otomo.Runtime.Tasks.ToolTaskDefinition");
        row.Message.ShouldBe("Tool \"web_fetch\" failed");
        row.Exception!.ShouldContain("boom");
        row.AgentId.ShouldBe(agent);
        row.RunId.ShouldBe(run);
        row.WorkspaceId.ShouldBe(WellKnownIds.DefaultWorkspace);
        row.TraceId.ShouldBe("0af7651916cd43dd8448eb211c80319c");
        row.Properties!.Value.GetProperty("Tool").GetString().ShouldBe("web_fetch");
        row.Properties.Value.TryGetProperty("AgentId", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Log_lines_of_a_run_are_stored_with_their_agent_and_run()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("log_it"), Turns.Text("done"));
        var tool = new LambdaTool("log_it", (invocation, _) =>
        {
            var factory = invocation.Host.Services.GetRequiredService<ILoggerFactory>();
            factory.CreateLogger("Otomo.Runtime.TestTool").LogDebug("Detail {Step} with {Password}", 1, "hunter2");
            factory.CreateLogger("Otomo.Server.TestTool").LogDebug("Not stored: debug outside the agent categories");
            factory.CreateLogger("Otomo.Server.TestTool").LogInformation("Stored: information {Answer}", 42);
            return ValueTask.FromResult(ToolResult.Text("ok"));
        });
        await using var app = Create(models, [tool]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "log something");
        await WaitForRunAsync(client, submitted.RunId, RunStatus.Completed);

        List<Otomo.Core.Entities.LogEvent> rows = [];
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            rows = await db.LogEvents.Where(e => e.RunId == submitted.RunId).ToListAsync(Ct);
            return rows.Any(r => r.Message.StartsWith("Stored", StringComparison.Ordinal)) && rows.Any(r => r.Message.StartsWith("Detail", StringComparison.Ordinal));
        }, "the run's log lines in log_events");

        var detail = rows.Single(r => r.Message.StartsWith("Detail", StringComparison.Ordinal));
        detail.Level.ShouldBe(LogLevelName.Debug);
        detail.AgentId.ShouldBe(agentId);
        detail.WorkspaceId.ShouldBe(WellKnownIds.DefaultWorkspace);
        detail.Message.ShouldNotContain("hunter2");
        detail.Properties!.Value.GetProperty("Step").GetInt32().ShouldBe(1);
        detail.Properties.Value.TryGetProperty("Password", out _).ShouldBeFalse();
        rows.ShouldNotContain(r => r.Message.StartsWith("Not stored", StringComparison.Ordinal));
        rows.Single(r => r.Message.StartsWith("Stored", StringComparison.Ordinal)).Category.ShouldBe("Otomo.Server.TestTool");
    }

    [Fact]
    public async Task Retention_deletes_old_log_events_and_usage_records()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var now = app.Clock.GetUtcNow();
        await using (var db = app.CreateDbContext())
        {
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Settings = workspace.Settings with { RetentionDays = 10 };
            db.LogEvents.AddRange(
                new Otomo.Core.Entities.LogEvent { WorkspaceId = workspace.Id, Timestamp = now.AddDays(-11), Category = "old", Message = "old" },
                new Otomo.Core.Entities.LogEvent { WorkspaceId = null, Timestamp = now.AddDays(-11), Category = "old", Message = "old, no workspace" },
                new Otomo.Core.Entities.LogEvent { WorkspaceId = workspace.Id, Timestamp = now.AddDays(-9), Category = "new", Message = "new" });
            db.UsageRecords.AddRange(
                new UsageRecord { ConnectionId = Guid.CreateVersion7(), ModelId = "m", CreatedAt = now.AddDays(-401) },
                new UsageRecord { ConnectionId = Guid.CreateVersion7(), ModelId = "m", CreatedAt = now.AddDays(-399) });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = app.CreateDbContext())
        {
            var (logs, usage) = await Retention.RunAsync(db, now, Ct);
            logs.ShouldBe(2);
            usage.ShouldBe(1);
        }

        await using (var db = app.CreateDbContext())
        {
            (await db.LogEvents.Where(e => e.Category == "old" || e.Category == "new").Select(e => e.Message).ToListAsync(Ct)).ShouldBe(["new"]);
            (await db.UsageRecords.CountAsync(Ct)).ShouldBe(1);
        }
    }
}
