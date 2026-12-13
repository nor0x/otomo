using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;
using Otomo.Core;
using Otomo.Runtime;
using Otomo.Runtime.Tools;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OB-03: OpenTelemetry spans of a run, <c>Run.TraceId</c>, runtime metrics.</summary>
public sealed class TelemetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_run_is_one_trace_with_step_and_tool_spans_and_its_trace_id_is_stored()
    {
        var exported = new List<Activity>();
        var toolName = "probe_" + Guid.NewGuid().ToString("N")[..8];
        var measurements = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == RuntimeTelemetry.Name)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((i, v, tags, _) => measurements.Add((i.Name, v, ToDictionary(tags))));
        meters.SetMeasurementEventCallback<double>((i, v, tags, _) => measurements.Add((i.Name, v, ToDictionary(tags))));
        meters.Start();

        var models = new ScriptedModels();
        models.Script(Turns.Tool(toolName), Turns.Text("done"));
        var tool = new LambdaTool(toolName, (invocation, _) =>
        {
            invocation.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Otomo.Runtime.Probe").LogInformation("Probe ran");
            return ValueTask.FromResult(ToolResult.Text("ok"));
        });
        await using var app = Create(models, [tool]);
        var extra = app.ExtraServices;
        app.ExtraServices = services =>
        {
            extra?.Invoke(services);
            services.ConfigureOpenTelemetryTracerProvider(b => b.AddInMemoryExporter(exported));
        };
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "probe it");
        await WaitForRunAsync(client, submitted.RunId, RunStatus.Completed);

        string? traceId = null;
        await using (var db = app.CreateDbContext())
        {
            traceId = (await db.Runs.SingleAsync(r => r.Id == submitted.RunId, Ct)).TraceId;
        }
        traceId.ShouldNotBeNull();
        traceId.Length.ShouldBe(32);

        List<Activity> spans = [];
        await WaitUntilAsync(() =>
        {
            lock (exported)
            {
                spans = [.. exported.Where(a => a.TraceId.ToHexString() == traceId)];
            }
            return Task.FromResult(spans.Any(a => a.OperationName == "otomo.run"));
        }, "the run's root span to be exported");

        var root = spans.Single(a => a.OperationName == "otomo.run");
        root.ParentSpanId.ShouldBe(default);
        root.GetTagItem("otomo.run.id").ShouldBe(submitted.RunId.ToString());
        root.GetTagItem("otomo.run.status").ShouldBe("Completed");
        var steps = spans.Where(a => a.OperationName == "otomo.step").OrderBy(a => a.StartTimeUtc).ToList();
        steps.Count.ShouldBe(2);
        steps.ShouldAllBe(s => s.ParentSpanId == root.SpanId);
        steps[0].GetTagItem("gen_ai.request.model").ShouldBe(ModelId);
        steps[0].GetTagItem("otomo.tool_calls").ShouldBe(1);
        var toolSpan = spans.Single(a => a.OperationName == "otomo.tool");
        toolSpan.ParentSpanId.ShouldBe(root.SpanId);
        toolSpan.GetTagItem("gen_ai.tool.name").ShouldBe(toolName);
        toolSpan.GetTagItem("otomo.tool.status").ShouldBe("Succeeded");

        // Log lines of the run name its trace.
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            return await db.LogEvents.AnyAsync(e => e.RunId == submitted.RunId && e.Message == "Probe ran" && e.TraceId == traceId, Ct);
        }, "the probe's log line with the run's trace ID");

        // Metrics.
        measurements.ShouldContain(m => m.Instrument == "otomo.tool.calls" && Equals(m.Tags["gen_ai.tool.name"], toolName)
            && Equals(m.Tags["otomo.tool.status"], "Succeeded") && m.Value == 1);
        measurements.ShouldContain(m => m.Instrument == "otomo.runs.duration" && Equals(m.Tags["otomo.run.status"], "Completed"));
        meters.RecordObservableInstruments();
        measurements.ShouldContain(m => m.Instrument == "otomo.runs.active");
    }

    private static Dictionary<string, object?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in tags)
        {
            result[key] = value;
        }
        return result;
    }
}

/// <summary>OB-03: the OTLP option.</summary>
public sealed class OtlpOptionTests
{
    [Fact]
    public async Task With_an_otlp_endpoint_the_server_runs_and_exports_to_it()
    {
        await using var app = new OtomoAppFactory(new Dictionary<string, string?> { ["Otomo:Telemetry:OtlpEndpoint"] = "http://127.0.0.1:4317" });
        using var client = app.CreateWebClient();
        (await client.GetAsync("/api/meta", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var configuration = app.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        configuration["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe("http://127.0.0.1:4317");
        app.Services.GetServices<ILoggerProvider>().ShouldContain(p => p.GetType().Name == "OpenTelemetryLoggerProvider");
        app.Services.GetService<TracerProvider>().ShouldNotBeNull();
    }
}
