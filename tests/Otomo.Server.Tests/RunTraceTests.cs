using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Providers.Fake;
using Otomo.Runtime.Tools;
using Otomo.Server.Observability;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OB-04: <c>GET /api/runs/{id}/trace</c>, a golden file from a scripted run and builder tests on fixture rows.</summary>
public sealed partial class RunTraceTests
{
    private const string FallbackModelId = "fallback-model";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_run_with_tools_an_approval_and_a_fallback_matches_the_golden_trace()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("lookup", new { q = "status" }),
            new ScriptedTurn { Error = new ScriptedError(ModelCallErrorKind.RateLimited, "Too many requests") });
        models.For(FallbackModelId).Enqueue(Turns.Tool("deploy", new { target = "prod" }), Turns.Text("Deployed."));
        var lookup = new LambdaTool("lookup", (_, _) => ValueTask.FromResult(ToolResult.Text("all green")), ToolRisk.ReadOnly);
        var deploy = new LambdaTool("deploy", (_, _) => ValueTask.FromResult(ToolResult.Text("deployed")), ToolRisk.External);
        await using var app = Create(models, [lookup, deploy]);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        await AddFallbackModelAsync(app);
        var config = new AgentConfig { Model = new ModelSelection { Fallbacks = [new ModelRef(ConnectionId, FallbackModelId)] } };
        var agentId = await CreateAgentAsync(client, config, "Deployer", approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "check and deploy")).RunId;

        // The approval waits five seconds before the owner answers it.
        await WaitForRunAsync(client, runId, RunStatus.WaitingForInput);
        await using (var db = app.CreateDbContext())
        {
            var request = await db.InputRequests.AsNoTracking().SingleAsync(r => r.RunId == runId, Ct);
            app.Clock.Advance(TimeSpan.FromSeconds(5));
            var answer = await client.PostAsJsonAsync($"/api/input-requests/{request.Id}/answer",
                new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
            answer.IsSuccessStatusCode.ShouldBeTrue(await answer.Content.ReadAsStringAsync(Ct));
        }
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var response = await client.GetAsync($"/api/runs/{runId}/trace", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var trace = (await response.Content.ReadFromJsonAsync<RunTraceDto>(OtomoJson.Options, Ct))!;

        // The parts the acceptance criteria name, before the whole document.
        var modelCalls = trace.Items.Where(i => i.Kind == TraceItemKind.ModelCall).Select(i => i.ModelCall!).ToList();
        modelCalls.Select(m => m.ModelId).ShouldBe([ModelId, ModelId, FallbackModelId, FallbackModelId]);
        modelCalls[1].FinishReason.ShouldBe(RunTraceBuilder.ErrorFinishReason);
        modelCalls[2].FallbackFromModelId.ShouldBe(ModelId);
        var deployCall = trace.Items.Single(i => i.ToolCall?.ToolName == "deploy");
        deployCall.ToolCall!.ApprovalWaitMs.ShouldBe(5000);
        trace.Items.Single(i => i.Kind == TraceItemKind.InputRequest).ParentId.ShouldBe(deployCall.Id);
        trace.Totals.WaitingMs.ShouldBeGreaterThanOrEqualTo(5000);
        trace.TraceId.ShouldNotBeNullOrEmpty();

        await CompareGoldenAsync("run-trace", Normalize(await response.Content.ReadAsStringAsync(Ct), trace.Run.CreatedAt));
    }

    [Fact]
    public async Task A_run_of_another_workspace_is_not_found()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        Guid runId;
        var other = await OtherWorkspaceAsync(app);
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(other)))
        {
            var agent = new Agent { Name = "Other", Slug = "other-agent" };
            var thread = new AgentThread { AgentId = agent.Id, Title = "Secret" };
            db.Agents.Add(agent);
            db.Threads.Add(thread);
            await db.SaveChangesAsync(Ct);
            var run = new Run { AgentId = agent.Id, AgentVersionId = Guid.CreateVersion7(), ThreadId = thread.Id, Status = RunStatus.Completed };
            db.Runs.Add(run);
            await db.SaveChangesAsync(Ct);
            runId = run.Id;
        }

        var response = await client.GetAsync($"/api/runs/{runId}/trace", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<ProblemResponse>(Ct))!.ErrorCode.ShouldBe("run_not_found");
    }

    [Fact]
    public void Restarts_compaction_calls_and_open_waits_appear_in_the_timeline()
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var now = t0.AddSeconds(60);
        var connection = Guid.Parse("01900000-0000-7000-8000-0000000000c1");
        var run = new Run { Id = Id(1), AgentId = Id(2), ThreadId = Id(3), Status = RunStatus.WaitingForInput, CreatedAt = t0, StartedAt = t0, DurableTaskId = Id(1) };
        var interrupted = new RunStep { Id = Id(10), RunId = run.Id, Index = 0, ConnectionId = connection, ModelId = "m", StartedAt = t0, CompletedAt = t0.AddSeconds(4), FinishReason = "interrupted" };
        var step = new RunStep
        {
            Id = Id(11),
            RunId = run.Id,
            Index = 1,
            ConnectionId = connection,
            ModelId = "m",
            StartedAt = t0.AddSeconds(4),
            CompletedAt = t0.AddSeconds(6),
            InputTokens = 100,
            OutputTokens = 10,
            CostMicroUsd = 120,
            FinishReason = "tool_calls",
        };
        var call = new ToolCall
        {
            Id = Id(20),
            RunId = run.Id,
            StepId = step.Id,
            ToolName = "shell",
            ArgumentsJson = JsonSerializer.SerializeToElement(new { command = "ls" }),
            Status = ToolCallStatus.AwaitingApproval,
            CreatedAt = t0.AddSeconds(6),
            DurableTaskId = Id(21),
            ApprovalRequestId = Id(30),
        };
        var approval = new InputRequest { Id = Id(30), RunId = run.Id, ToolCallId = call.Id, Kind = InputRequestKind.Approval, CreatedAt = t0.AddSeconds(6) };
        var compaction = new UsageRecord { Id = Id(40), RunId = run.Id, ConnectionId = connection, ModelId = "small", Purpose = ModelPurpose.Compaction, InputTokens = 500, OutputTokens = 50, CostMicroUsd = 30, CreatedAt = t0.AddSeconds(3) };
        var stepUsage = new UsageRecord { Id = Id(41), RunId = run.Id, StepId = step.Id, ConnectionId = connection, ModelId = "m", InputTokens = 100, OutputTokens = 10, CostMicroUsd = 120, CreatedAt = t0.AddSeconds(6) };
        var runTask = Task(Id(1), "otomo.run", restarts: 1, new JsonObject { ["activeDuration"] = "00:00:07.5000000" });
        var toolTask = Task(Id(21), "otomo.tool", restarts: 2, []);

        var trace = RunTraceBuilder.Build(new RunTraceRows(run, "Helper", null, [interrupted, step], [call], [compaction, stepUsage], [approval], runTask, [toolTask]), now);

        // The compaction call is its own model call; the step's usage record is not counted twice.
        var models = trace.Items.Where(i => i.Kind == TraceItemKind.ModelCall).ToList();
        models.Count.ShouldBe(3);
        models.Single(m => m.ModelCall!.Purpose == ModelPurpose.Compaction).ParentId.ShouldBeNull();
        trace.Totals.InputTokens.ShouldBe(600);
        trace.Totals.CostMicroUsd.ShouldBe(150);

        // Restarts: the run task's at the interrupted step, the tool task's under its call.
        var restarts = trace.Items.Where(i => i.Kind == TraceItemKind.Restart).ToList();
        restarts.Count.ShouldBe(2);
        restarts.Single(r => r.Restart!.TaskKind == "otomo.run").StartedAt.ShouldBe(t0.AddSeconds(4));
        restarts.Single(r => r.Restart!.TaskKind == "otomo.tool").ParentId.ShouldBe(call.Id.ToString());
        trace.Totals.Restarts.ShouldBe(3);

        // A pending approval counts until now and keeps the tool call and its step open.
        trace.Items.Single(i => i.Kind == TraceItemKind.InputRequest).Input!.WaitMs.ShouldBe(54_000);
        var toolItem = trace.Items.Single(i => i.Kind == TraceItemKind.ToolCall);
        toolItem.ToolCall!.ApprovalWaitMs.ShouldBe(54_000);
        toolItem.EndedAt.ShouldBeNull();
        trace.Items.Single(i => i.Kind == TraceItemKind.Step && i.StepIndex == 1).EndedAt.ShouldBeNull();

        // Active time is the run task's own measure; the rest of the wall clock is waiting.
        trace.Totals.DurationMs.ShouldBe(60_000);
        trace.Totals.ActiveMs.ShouldBe(7_500);
        trace.Totals.WaitingMs.ShouldBe(52_500);

        // Children follow their parents in display order.
        var order = trace.Items.Select(i => (i.Kind, i.Depth)).ToList();
        order.ShouldBe([
            (TraceItemKind.Step, 0), (TraceItemKind.ModelCall, 1),
            (TraceItemKind.ModelCall, 0),
            (TraceItemKind.Restart, 0),
            (TraceItemKind.Step, 0), (TraceItemKind.ModelCall, 1), (TraceItemKind.ToolCall, 1), (TraceItemKind.InputRequest, 2), (TraceItemKind.Restart, 2),
        ]);
    }

    [Fact]
    public void A_failed_run_ends_with_its_error_and_without_a_task_row_active_time_comes_from_the_items()
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var run = new Run
        {
            Id = Id(1),
            Status = RunStatus.Failed,
            CreatedAt = t0,
            StartedAt = t0,
            CompletedAt = t0.AddSeconds(10),
            ErrorCode = "provider_unavailable",
            ErrorMessage = "The model provider is unavailable: down",
        };
        var step = new RunStep { Id = Id(10), RunId = run.Id, ModelId = "m", StartedAt = t0, CompletedAt = t0.AddSeconds(2), FinishReason = "tool_calls" };
        var call = new ToolCall
        {
            Id = Id(20),
            RunId = run.Id,
            StepId = step.Id,
            ToolName = "shell",
            ArgumentsJson = JsonSerializer.SerializeToElement(new { }),
            Status = ToolCallStatus.Failed,
            CreatedAt = t0.AddSeconds(2),
            StartedAt = t0.AddSeconds(2),
            CompletedAt = t0.AddSeconds(5),
            ResultPreview = "exit code 1",
        };

        var trace = RunTraceBuilder.Build(new RunTraceRows(run, "Helper", "A thread", [step], [call], [], [], null, []), t0.AddMinutes(5));

        trace.Items[^1].Kind.ShouldBe(TraceItemKind.Error);
        trace.Items[^1].Error.ShouldBe(new TraceErrorDto("provider_unavailable", "The model provider is unavailable: down"));
        trace.Items.Single(i => i.Kind == TraceItemKind.ToolCall).Error!.Message.ShouldBe("exit code 1");
        trace.Totals.DurationMs.ShouldBe(10_000);
        trace.Totals.ActiveMs.ShouldBe(5_000);
        trace.Totals.WaitingMs.ShouldBe(5_000);
    }

    private static async Task AddFallbackModelAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        db.ModelInfos.Add(new ModelInfo
        {
            ConnectionId = ConnectionId,
            ModelId = FallbackModelId,
            DisplayName = "Fallback model",
            SupportsTools = true,
            ContextWindow = 64_000,
            InputPricePerMTokMicroUsd = 500_000,
            OutputPricePerMTokMicroUsd = 1_000_000,
            Source = ModelInfoSource.Manual,
        });
        await db.SaveChangesAsync(Ct);
    }

    internal static async Task<Guid> OtherWorkspaceAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        var workspace = new Workspace { Slug = "other-" + Guid.NewGuid().ToString("N")[..6] };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(Ct);
        return workspace.Id;
    }

    private static Guid Id(int n) => Guid.Parse($"01900000-0000-7000-8000-{n:D12}");

    private static TaskSnapshot Task(Guid id, string kind, int restarts, JsonObject state) =>
        new(id, kind, 1, null, null, DurableTaskStatus.Sleeping, "tools", state, restarts, null, null, false, 100, null, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    /// <summary>IDs become <c>&lt;id:N&gt;</c> in order of appearance, times become offsets from the run's creation.</summary>
    private static string Normalize(string json, DateTimeOffset origin)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Replace(string text, string? name)
        {
            if (name == "traceId")
            {
                return "<trace>";
            }
            var replaced = GuidPattern().Replace(text, m => ids.TryGetValue(m.Value, out var known) ? known : ids[m.Value] = $"<id:{ids.Count + 1}>");
            if (replaced != text)
            {
                return replaced;
            }
            return text.Length >= 20 && char.IsDigit(text[0]) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? $"+{(long)(at - origin).TotalMilliseconds}ms"
                : null;
        }
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (key, value) in o.ToList())
                    {
                        if (value is JsonValue v && v.TryGetValue<string>(out var text))
                        {
                            if (Replace(text, key) is { } replaced)
                            {
                                o[key] = replaced;
                            }
                        }
                        else
                        {
                            Walk(value);
                        }
                    }
                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        if (a[i] is JsonValue v && v.TryGetValue<string>(out var text))
                        {
                            if (Replace(text, null) is { } replaced)
                            {
                                a[i] = replaced;
                            }
                        }
                        else
                        {
                            Walk(a[i]);
                        }
                    }
                    break;
            }
        }
        var root = JsonNode.Parse(json)!;
        Walk(root);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).ReplaceLineEndings("\n") + "\n";
    }

    private static async Task CompareGoldenAsync(string name, string actual)
    {
        var path = Path.Combine(RepoPaths.Root, "tests", "fixtures", "observability", name + ".json");
        if (Environment.GetEnvironmentVariable("OTOMO_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, actual, Ct);
        }
        File.Exists(path).ShouldBeTrue($"Golden file {path} is missing; run with OTOMO_UPDATE_GOLDEN=1 to create it.");
        var expected = (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n");
        actual.ShouldBe(expected, $"The trace differs from {path}; run with OTOMO_UPDATE_GOLDEN=1 to update it.");
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}
