using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime.Tasks;
using Otomo.Server.Endpoints;

namespace Otomo.Server.Observability;

/// <summary>What a row of the run trace's waterfall shows (spec 18 §5.3).</summary>
public enum TraceItemKind { Step, ModelCall, ToolCall, InputRequest, Restart, Error }

/// <summary>A model call: a step's generation, or another call the run made (compaction, auto-approval).</summary>
public sealed record TraceModelCallDto(
    Guid ConnectionId,
    string ModelId,
    ModelPurpose Purpose,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd,
    long? LatencyMs,
    string? FinishReason,
    string? FallbackFromModelId);

/// <summary>A tool call; <c>RunningAt</c> is when it started to execute, after any approval wait.</summary>
public sealed record TraceToolCallDto(
    Guid ToolCallId,
    string ToolName,
    ToolSource Source,
    ToolCallStatus Status,
    JsonElement Arguments,
    string? ResultPreview,
    long? ResultEntrySeq,
    DateTimeOffset? RunningAt,
    long? ExecutionMs,
    long? ApprovalWaitMs,
    Guid? ApprovalRequestId,
    int RestartCount);

/// <summary>A question or approval of the run; <c>Decision</c> is <c>approve</c> / <c>reject</c> for answered approvals.</summary>
public sealed record TraceInputDto(Guid InputRequestId, InputRequestKind Kind, InputRequestStatus Status, Guid? ToolCallId, long? WaitMs, string? Decision);

/// <summary>A durable task of the run that was reclaimed after a crash or restart (<c>Count</c> times).</summary>
public sealed record TraceRestartDto(Guid TaskId, string TaskKind, int Count, Guid? ToolCallId);

public sealed record TraceErrorDto(string Code, string? Message);

/// <summary>
/// One row of the waterfall. Rows come in display order: each top-level row is followed by its children
/// (<c>ParentId</c>, <c>Depth</c>). <c>EndedAt</c> is null while the row is still open.
/// </summary>
public sealed record TraceItemDto(
    string Id,
    TraceItemKind Kind,
    string? ParentId,
    int Depth,
    string Label,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    long? DurationMs,
    string? Status,
    int? StepIndex,
    TraceModelCallDto? ModelCall,
    TraceToolCallDto? ToolCall,
    TraceInputDto? Input,
    TraceRestartDto? Restart,
    TraceErrorDto? Error);

/// <summary>
/// Totals of a run: wall-clock duration, the part spent working (phases and tools) and the part spent waiting
/// (approvals, questions, queues), and the tokens and cost of all its model calls.
/// </summary>
public sealed record RunTraceTotalsDto(
    long? DurationMs,
    long ActiveMs,
    long WaitingMs,
    long ApprovalWaitMs,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd,
    int Steps,
    int ModelCalls,
    int ToolCalls,
    int Restarts);

/// <summary>The trace of one run (spec 18 §5.3), built from its rows; no spans are stored (§4).</summary>
public sealed record RunTraceDto(
    RunDto Run,
    string AgentName,
    string? ThreadTitle,
    string? TraceId,
    IReadOnlyList<TraceItemDto> Items,
    RunTraceTotalsDto Totals);

/// <summary>The rows a trace is built from.</summary>
public sealed record RunTraceRows(
    Run Run,
    string AgentName,
    string? ThreadTitle,
    IReadOnlyList<RunStep> Steps,
    IReadOnlyList<ToolCall> ToolCalls,
    IReadOnlyList<UsageRecord> Usage,
    IReadOnlyList<InputRequest> InputRequests,
    TaskSnapshot? RunTask,
    IReadOnlyList<TaskSnapshot> ToolTasks);

/// <summary>Builds <see cref="RunTraceDto"/> from fixture-able rows (pure; spec 18 §10).</summary>
public static class RunTraceBuilder
{
    /// <summary>A step whose model call failed and whose run continued with the next model (spec 06 §6.3).</summary>
    public const string ErrorFinishReason = "error";

    public static RunTraceDto Build(RunTraceRows rows, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var run = rows.Run;
        var steps = rows.Steps.OrderBy(s => s.Index).ToList();
        var stepIds = steps.Select(s => s.Id).ToHashSet();
        var toolTasks = rows.ToolTasks.ToDictionary(t => t.Id);
        var approvals = rows.InputRequests.Where(r => r.Kind == InputRequestKind.Approval && r.ToolCallId is not null)
            .GroupBy(r => r.ToolCallId!.Value).ToDictionary(g => g.Key, g => g.OrderBy(r => r.CreatedAt).ToList());

        var top = new List<Node>();
        var nodesById = new Dictionary<string, Node>(StringComparer.Ordinal);
        Node Add(Node node, Node? parent)
        {
            (parent?.Children ?? top).Add(node);
            nodesById[node.Item.Id] = node;
            return node;
        }

        // Steps, each with its model call and its tool calls (and their input requests).
        ModelRefKey? previousFailed = null;
        foreach (var step in steps)
        {
            var calls = rows.ToolCalls.Where(c => c.StepId == step.Id).OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToList();
            var ends = calls.Select(c => c.CompletedAt).Prepend(step.CompletedAt).ToList();
            var open = ends.Any(e => e is null);
            DateTimeOffset? stepEnd = open ? null : ends.Max();
            var stepId = Id(step.Id);
            var stepNode = Add(new Node(Item(stepId, TraceItemKind.Step, null, step.ModelId, step.StartedAt, stepEnd,
                step.FinishReason ?? (step.CompletedAt is null ? "running" : null), now) with
            { StepIndex = step.Index }), null);

            var model = new ModelRefKey(step.ConnectionId, step.ModelId);
            string? fallbackFrom = previousFailed is { } failed && failed != model ? failed.ModelId : null;
            previousFailed = step.FinishReason == ErrorFinishReason ? model : null;
            var latency = Ms(step.StartedAt, step.CompletedAt);
            Add(new Node(Item("model:" + step.Id.ToString(), TraceItemKind.ModelCall, stepId, step.ModelId, step.StartedAt, step.CompletedAt,
                step.FinishReason == ErrorFinishReason ? "error" : step.CompletedAt is null ? "running" : "ok", now) with
            {
                StepIndex = step.Index,
                ModelCall = new TraceModelCallDto(step.ConnectionId, step.ModelId, ModelPurpose.Chat, step.InputTokens, step.OutputTokens,
                    step.CachedInputTokens, step.CostMicroUsd, latency, step.FinishReason, fallbackFrom),
                Error = step.FinishReason switch
                {
                    ErrorFinishReason => new TraceErrorDto("model_call_failed", null),
                    RunErrors.Interrupted => new TraceErrorDto(RunErrors.Interrupted, null),
                    _ => null,
                },
            }), stepNode);

            foreach (var call in calls)
            {
                var callId = Id(call.Id);
                var approvalWait = approvals.TryGetValue(call.Id, out var asked) ? asked.Sum(r => Ms(r.CreatedAt, r.AnsweredAt ?? now) ?? 0) : (long?)null;
                var restarts = toolTasks.TryGetValue(call.DurableTaskId, out var task) ? task.RestartCount : 0;
                var callNode = Add(new Node(Item(callId, TraceItemKind.ToolCall, stepId, call.ToolName, call.CreatedAt, call.CompletedAt,
                    call.Status.ToString(), now) with
                {
                    StepIndex = step.Index,
                    ToolCall = new TraceToolCallDto(call.Id, call.ToolName, call.Source, call.Status, call.ArgumentsJson, call.ResultPreview,
                        call.ResultEntrySeq, call.StartedAt, Ms(call.StartedAt, call.CompletedAt), approvalWait, call.ApprovalRequestId, restarts),
                    Error = call.Status == ToolCallStatus.Failed ? new TraceErrorDto("tool_failed", call.ResultPreview) : null,
                }), stepNode);
                if (restarts > 0)
                {
                    Add(RestartNode(task!, call.Id, call.Status == ToolCallStatus.Interrupted ? call.CompletedAt : null, now), callNode);
                }
            }
        }

        // Input requests, under their tool call when they have one.
        foreach (var request in rows.InputRequests.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id))
        {
            var parent = request.ToolCallId is { } toolCallId && nodesById.TryGetValue(Id(toolCallId), out var callNode) ? callNode : null;
            Add(new Node(Item(Id(request.Id), TraceItemKind.InputRequest, parent?.Item.Id, request.Kind.ToString(), request.CreatedAt,
                request.AnsweredAt, request.Status.ToString(), now) with
            {
                Input = new TraceInputDto(request.Id, request.Kind, request.Status, request.ToolCallId, Ms(request.CreatedAt, request.AnsweredAt ?? now),
                    Decision(request)),
            }), parent);
        }

        // Model calls outside the steps (compaction, auto-approval): usage records of the run that no step stands for.
        foreach (var usage in rows.Usage.Where(u => u.StepId is null || !stepIds.Contains(u.StepId.Value)).OrderBy(u => u.CreatedAt).ThenBy(u => u.Id))
        {
            Add(new Node(Item("usage:" + usage.Id.ToString(), TraceItemKind.ModelCall, null, usage.ModelId, usage.CreatedAt, usage.CreatedAt, "ok", now) with
            {
                ModelCall = new TraceModelCallDto(usage.ConnectionId, usage.ModelId, usage.Purpose, usage.InputTokens, usage.OutputTokens,
                    usage.CachedInputTokens, usage.CostMicroUsd, null, null, null),
            }), null);
        }

        // Restarts of the run's own task: placed at the first step a crash interrupted, when there is one.
        if (rows.RunTask is { RestartCount: > 0 } runTask)
        {
            var interrupted = steps.FirstOrDefault(s => s.FinishReason == RunErrors.Interrupted)?.CompletedAt;
            Add(RestartNode(runTask, null, interrupted, now), null);
        }

        // The run's error.
        if (run.ErrorCode is { } code)
        {
            Add(new Node(Item("error:" + Id(run.Id), TraceItemKind.Error, null, code, run.CompletedAt, run.CompletedAt, run.Status.ToString(), now) with
            {
                Error = new TraceErrorDto(code, run.ErrorMessage),
            }), null);
        }

        var items = new List<TraceItemDto>();
        void Flatten(IEnumerable<Node> nodes, int depth)
        {
            foreach (var node in Order(nodes))
            {
                items.Add(node.Item with { Depth = depth });
                Flatten(node.Children, depth + 1);
            }
        }
        Flatten(top, 0);

        return new RunTraceDto(RunEndpoints.ToDto(run, null, null), rows.AgentName, rows.ThreadTitle, run.TraceId, items, Totals(rows, items, now));
    }

    private static RunTraceTotalsDto Totals(RunTraceRows rows, IReadOnlyList<TraceItemDto> items, DateTimeOffset now)
    {
        var run = rows.Run;
        var start = run.StartedAt ?? run.CreatedAt;
        var duration = Ms(start, run.CompletedAt ?? now);
        var models = items.Where(i => i.ModelCall is not null).Select(i => i.ModelCall!).ToList();
        var tools = items.Where(i => i.ToolCall is not null).Select(i => i.ToolCall!).ToList();
        var active = ActiveFromTask(rows.RunTask) ?? ActiveFromItems(items);
        var restarts = (rows.RunTask?.RestartCount ?? 0) + rows.ToolTasks.Sum(t => t.RestartCount);
        return new RunTraceTotalsDto(
            duration,
            active,
            Math.Max(0, (duration ?? 0) - active),
            tools.Sum(t => t.ApprovalWaitMs ?? 0),
            models.Sum(m => m.InputTokens),
            models.Sum(m => m.OutputTokens),
            models.Sum(m => m.CachedInputTokens),
            models.Sum(m => m.CostMicroUsd),
            rows.Steps.Count,
            models.Count,
            tools.Count,
            restarts);
    }

    /// <summary>The run task's own measure: time in its phases and its tools, without sleeps (spec 06 §4).</summary>
    private static long? ActiveFromTask(TaskSnapshot? task)
    {
        var value = task?.State is JsonObject state ? state["activeDuration"] : null;
        if (value is not JsonValue json)
        {
            return null;
        }
        if (json.TryGetValue<string>(out var text) && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span))
        {
            return (long)span.TotalMilliseconds;
        }
        return json.TryGetValue<double>(out var number) ? (long)number : null;
    }

    /// <summary>Without the task row: model call latencies plus tool execution times.</summary>
    private static long ActiveFromItems(IReadOnlyList<TraceItemDto> items) =>
        items.Sum(i => i.ModelCall?.LatencyMs ?? 0) + items.Sum(i => i.ToolCall?.ExecutionMs ?? 0);

    private static Node RestartNode(TaskSnapshot task, Guid? toolCallId, DateTimeOffset? at, DateTimeOffset now) =>
        new(Item("restart:" + Id(task.Id), TraceItemKind.Restart, toolCallId is { } id ? Id(id) : null, task.Kind, at, at, null, now) with
        {
            Restart = new TraceRestartDto(task.Id, task.Kind, task.RestartCount, toolCallId),
        });

    private static string? Decision(InputRequest request)
    {
        if (request.Kind != InputRequestKind.Approval || request.Response is not { ValueKind: JsonValueKind.Object } response)
        {
            return null;
        }
        return response.TryGetProperty("decision", out var decision) && decision.ValueKind == JsonValueKind.String ? decision.GetString() : null;
    }

    private static TraceItemDto Item(string id, TraceItemKind kind, string? parent, string label, DateTimeOffset? started, DateTimeOffset? ended, string? status, DateTimeOffset now) =>
        new(id, kind, parent, 0, label, started, ended, started is null ? null : Ms(started, ended ?? now), status, null, null, null, null, null, null);

    /// <summary>
    /// By start time (rows without one last; a restart before what started at the same moment, since the work after it is
    /// the rerun), then by step and kind, then by ID, so the order is stable.
    /// </summary>
    private static IEnumerable<Node> Order(IEnumerable<Node> nodes) => nodes
        .OrderBy(n => n.Item.StartedAt is null ? 1 : 0)
        .ThenBy(n => n.Item.StartedAt)
        .ThenBy(n => n.Item.Kind == TraceItemKind.Restart ? 0 : 1)
        .ThenBy(n => n.Item.StepIndex ?? int.MaxValue)
        .ThenBy(n => n.Item.Kind)
        .ThenBy(n => n.Item.Id, StringComparer.Ordinal);

    private static long? Ms(DateTimeOffset? from, DateTimeOffset? to) =>
        from is { } f && to is { } t ? Math.Max(0, (long)(t - f).TotalMilliseconds) : null;

    private static string Id(Guid id) => id.ToString();

    private sealed record ModelRefKey(Guid ConnectionId, string ModelId);

    private sealed class Node(TraceItemDto item)
    {
        public TraceItemDto Item { get; } = item;
        public List<Node> Children { get; } = [];
    }
}

/// <summary>Loads a run's rows through the workspace-filtered context and builds its trace.</summary>
public sealed class RunTraceService(OtomoDbContext db, DurableHarness harness, TimeProvider time)
{
    public async Task<RunTraceDto> GetAsync(Guid runId, CancellationToken ct)
    {
        var rows = await LoadAsync(runId, ct);
        return RunTraceBuilder.Build(rows, time.GetUtcNow());
    }

    public async Task<RunTraceRows> LoadAsync(Guid runId, CancellationToken ct)
    {
        // The run comes through the workspace filter; its steps and tool calls are reached only through it.
        var run = await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw OtomoException.NotFound("run_not_found", "The run does not exist.");
        var agentName = await db.Agents.AsNoTracking().Where(a => a.Id == run.AgentId).Select(a => a.Name).FirstOrDefaultAsync(ct) ?? "";
        var threadTitle = await db.Threads.AsNoTracking().Where(t => t.Id == run.ThreadId).Select(t => t.Title).FirstOrDefaultAsync(ct);
        var steps = await db.RunSteps.AsNoTracking().Where(s => s.RunId == run.Id).OrderBy(s => s.Index).ToListAsync(ct);
        var calls = await db.ToolCalls.AsNoTracking().Where(c => c.RunId == run.Id).ToListAsync(ct);
        // Usage records of a run are written after it was created: the range keeps the query on the (workspace, time) index.
        var created = run.CreatedAt;
        var usage = await db.UsageRecords.AsNoTracking().Where(u => u.CreatedAt >= created && u.RunId == run.Id).ToListAsync(ct);
        var inputs = await db.InputRequests.AsNoTracking().Where(r => r.RunId == run.Id).ToListAsync(ct);

        var runTask = run.DurableTaskId == Guid.Empty ? null : await harness.GetTaskAsync(run.DurableTaskId, ct);
        var toolTasks = new List<TaskSnapshot>();
        if (runTask is not null)
        {
            DateTimeOffset? afterCreated = null;
            Guid? afterId = null;
            while (true)
            {
                var page = await harness.ListTasksAsync(new TaskQuery(ParentTaskId: runTask.Id, AfterCreatedAt: afterCreated, AfterId: afterId, Limit: 200), ct);
                toolTasks.AddRange(page.Where(t => t.Kind == ToolTaskDefinition.KindName));
                if (page.Count < 200)
                {
                    break;
                }
                afterCreated = page[^1].CreatedAt;
                afterId = page[^1].Id;
            }
        }
        return new RunTraceRows(run, agentName, string.IsNullOrEmpty(threadTitle) ? null : threadTitle, steps, calls, usage, inputs, runTask, toolTasks);
    }
}
