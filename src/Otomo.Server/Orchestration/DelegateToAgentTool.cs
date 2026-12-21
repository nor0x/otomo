using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Context;
using Otomo.Runtime.Threads;
using Otomo.Runtime.Tools;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.Server.Orchestration;

/// <summary>
/// <c>delegate_to_agent { agent, task, mode?, attachments? }</c> (spec 17 §6.2): starts a child run on another agent in a new
/// child thread through the thread's router (<c>delegation.prompt</c>, <c>requestId = deleg:&lt;toolCallId&gt;</c>, so a rerun
/// never starts a second child). <c>wait</c> sleeps until the child run ends and returns its final answer and artifacts;
/// <c>async</c> returns the child's IDs at once. Every step is safe to rerun: the plan (IDs, checks) and the attachment copy
/// are memoized, the thread is created only if it does not exist, and the submission is idempotent by its request ID.
/// </summary>
public sealed class DelegateToAgentTool(string listing) : ISleepingTool
{
    public const string Name = "delegate_to_agent";
    public const int MaxTaskLength = 20_000;
    public const int MaxAttachments = 20;

    /// <summary>All attachments of one delegation together.</summary>
    public const long MaxAttachmentBytes = 50L * 1024 * 1024;

    public const int TitleTaskChars = 60;
    internal const int CardTaskChars = 500;

    public ToolDescriptor Descriptor { get; } = new(
        Name,
        "Delegates a task to another agent, which works on it in its own thread with its own tools. Write the task so it can be done "
            + "without this conversation: the other agent sees only the task (and the attached files). `wait` (default) waits for its "
            + "final answer; `async` returns at once with a runId for get_delegation_result. `attachments` are files of your sandbox "
            + "that are copied into the other agent's sandbox.\n\n" + listing,
        DelegationToolProvider.Schema($$"""
        {
          "type": "object",
          "properties": {
            "agent": { "type": "string", "description": "The slug of the agent to delegate to." },
            "task": { "type": "string", "minLength": 1, "maxLength": {{MaxTaskLength}}, "description": "What the other agent should do, with all the context it needs." },
            "mode": { "type": "string", "enum": ["wait", "async"], "description": "wait (default): wait for the answer; async: return at once." },
            "attachments": { "type": "array", "items": { "type": "string" }, "maxItems": {{MaxAttachments}}, "description": "Optional: paths of files or folders in your sandbox to copy to the other agent." }
          },
          "required": ["agent", "task"],
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.External,
        ToolReplay.Safe,
        ToolNeeds.None,
        args => DelegationDirectory.NormalizeSlug(DelegationToolProvider.StringArg(args, "agent")));

    public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
        throw new InvalidOperationException("delegate_to_agent is a sleeping tool; the tool task calls BeginAsync and ResumeAsync.");

    public async ValueTask<ToolSleep> BeginAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var args = invocation.Arguments;
        var task = DelegationToolProvider.StringArg(args, "task")?.Trim() ?? "";
        var mode = DelegationToolProvider.StringArg(args, "mode") == "async" ? DelegationMode.Async : DelegationMode.Wait;
        var attachments = args.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct().ToList()
            : [];
        if (task.Length == 0)
        {
            return ToolSleep.Finished(ToolResult.Error("invalid_arguments", "Give the task."));
        }

        var host = invocation.Host;
        var plan = await host.MemoAsync("delegation:plan", c => PlanAsync(invocation, mode, attachments.Count > 0, c), ct);
        if (plan.ErrorCode is { } code)
        {
            return ToolSleep.Finished(ToolResult.Error(code, plan.ErrorMessage ?? "The delegation is not allowed."));
        }

        var copied = attachments.Count == 0 ? new CopyOutcome([], null, null) : await host.MemoAsync("delegation:attachments", c => CopyAsync(invocation, plan, attachments, c), ct);
        if (copied.ErrorCode is { } copyError)
        {
            return ToolSleep.Finished(ToolResult.Error(copyError, copied.ErrorMessage ?? "The attachments could not be copied."));
        }

        await EnsureThreadAsync(invocation, plan, ct);
        // Wait mode: the child run is a child task of this tool task, so durable.child wakes it and cancelling the
        // parent run cancels the child (D26). Async children are on their own.
        var rejected = await SubmitAsync(invocation, plan, task, copied.Paths, mode == DelegationMode.Wait ? host.TaskId : null, ct);
        if (rejected is not null)
        {
            return ToolSleep.Finished(ToolResult.Error("delegation_rejected", rejected));
        }

        var now = host.Time.GetUtcNow();
        ThreadEvents.AppendEntry(host.Tx, invocation.ThreadId, EntryTypes.Delegation,
            new DelegationPayload(plan.AgentId, plan.ThreadId, plan.RunId, mode, DelegationToolProvider.Cut(task, CardTaskChars)), invocation.RunId, now);

        if (mode == DelegationMode.Async)
        {
            return ToolSleep.Finished(ToolResult.Json(new
            {
                status = "started",
                agent = plan.Slug,
                runId = plan.RunId,
                threadId = plan.ThreadId,
                note = "The other agent works on it now. Call get_delegation_result with this runId for its answer.",
            }));
        }
        host.ReportProgress($"Waiting for {plan.Name}");
        var key = plan.RunId.ToString();
        return new ToolSleep(null, [new SignalWait(BuiltinSignals.Child, key), QueuedRuns.RunEnded.Wait(key)], JsonSerializer.SerializeToElement(plan, OtomoJson.Options));
    }

    public async ValueTask<ToolResult> ResumeAsync(ToolInvocation invocation, ToolWake wake, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(wake);
        var plan = wake.Data is { } data ? data.Deserialize<DelegationPlan>(OtomoJson.Options) : null;
        if (plan is null)
        {
            return ToolResult.Error("delegation_failed", "The delegation's state was lost.");
        }
        var ended = wake.Signals.Any(s => s.Name == QueuedRuns.RunEnded.Name);
        var result = await DelegationResults.ReadAsync(invocation.Host.Services, plan.RunId, plan.Slug, ct, endedWithoutTask: ended);
        return result.Status switch
        {
            DelegationResultStatus.Completed => ToolResult.Json(result.ToJson()),
            DelegationResultStatus.Cancelled => ToolResult.Error("delegation_cancelled", $"The run of {plan.Slug} was cancelled before it finished."),
            DelegationResultStatus.Failed => ToolResult.Error("delegation_failed", $"The run of {plan.Slug} failed: {result.Error ?? "unknown error"}"),
            _ => ToolResult.Error("delegation_failed", $"The run of {plan.Slug} did not end as expected (status {result.Status})."),
        };
    }

    // ---------- plan ----------

    /// <summary>The checks and the child's IDs, decided once per tool call (memoized).</summary>
    internal static async Task<DelegationPlan> PlanAsync(ToolInvocation invocation, DelegationMode mode, bool attachments, CancellationToken ct)
    {
        var services = invocation.Host.Services;
        var directory = services.GetRequiredService<DelegationDirectory>();
        var target = await directory.FindAsync(invocation.AgentId, invocation.Config.Delegation, DelegationToolProvider.StringArg(invocation.Arguments, "agent"), ct);
        if (target is null)
        {
            return DelegationPlan.Refused("agent_not_found",
                $"There is no agent '{DelegationDirectory.NormalizeSlug(DelegationToolProvider.StringArg(invocation.Arguments, "agent"))}' you can delegate to. Call get_agent_status for the list.");
        }
        if (await directory.CheckRunAsync(invocation.RunId, invocation.AgentId, target.Agent.Id, ct) is { } refusal)
        {
            return DelegationPlan.Refused(refusal.Code, refusal.Message);
        }
        var db = services.GetRequiredService<OtomoDbContext>();
        var parent = await db.Agents.AsNoTracking().FirstAsync(x => x.Id == invocation.AgentId, ct);
        if (attachments)
        {
            var targetConfig = await db.AgentVersions.AsNoTracking().Where(v => v.Id == target.Agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
            if (!invocation.Config.Sandbox.Enabled || targetConfig?.Sandbox.Enabled != true || services.GetService<ISandboxManager>() is null)
            {
                return DelegationPlan.Refused("attachments_need_sandbox", $"Attachments need a sandbox for you and for {target.Agent.Slug}. Put the content into the task instead.");
            }
        }
        var now = invocation.Host.Time.GetUtcNow();
        return new DelegationPlan
        {
            AgentId = target.Agent.Id,
            Slug = target.Agent.Slug,
            Name = target.Agent.Name,
            ParentName = parent.Name,
            ParentSlug = parent.Slug,
            ThreadId = Guid.CreateVersion7(now),
            RunId = Guid.CreateVersion7(now),
            Mode = mode,
        };
    }

    // ---------- attachments ----------

    /// <summary>The child's folder for the parent's files (spec 17 §6.2 step 4).</summary>
    public static string AttachmentFolder(string parentSlug) => $"{ContextBuilder.SandboxWorkspacePath}/from-{parentSlug}";

    internal static async Task<CopyOutcome> CopyAsync(ToolInvocation invocation, DelegationPlan plan, List<string> paths, CancellationToken ct)
    {
        var services = invocation.Host.Services;
        var manager = services.GetRequiredService<ISandboxManager>();
        ISandboxSession source;
        ISandboxSession target;
        try
        {
            source = await invocation.Host.GetSandboxAsync(ct);
            target = await manager.GetSessionAsync(plan.AgentId, ct);
        }
        catch (OtomoException ex)
        {
            return new CopyOutcome([], "sandbox_unavailable", $"A sandbox is not available: {ex.Message}");
        }
        var folder = AttachmentFolder(plan.ParentSlug);
        var copied = new List<string>();
        long total = 0;
        foreach (var path in paths)
        {
            FileStat stat;
            try
            {
                stat = await source.StatAsync(path, ct);
            }
            catch (OtomoException)
            {
                return new CopyOutcome([], "attachment_not_found", $"{path} does not exist in your sandbox.");
            }
            var name = stat.Path.TrimEnd('/').Split('/')[^1];
            var dir = stat.Type == "dir";
            using var buffer = new MemoryStream();
            await using (var archive = await source.DownloadArchiveAsync(stat.Path, ct))
            {
                var limit = MaxAttachmentBytes - total;
                var chunk = new byte[81920];
                int read;
                while ((read = await archive.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > limit)
                    {
                        return new CopyOutcome([], "attachments_too_large", $"Attachments may be at most {MaxAttachmentBytes / (1024 * 1024)} MB together.");
                    }
                    buffer.Write(chunk, 0, read);
                }
            }
            total += buffer.Length;
            buffer.Position = 0;
            // A file's archive holds the file itself; a folder's holds its contents.
            var destination = dir ? $"{folder}/{name}" : folder;
            await target.UploadArchiveAsync(destination, buffer, ct);
            copied.Add($"{folder}/{name}");
        }
        return new CopyOutcome(copied, null, null);
    }

    // ---------- thread and submission ----------

    /// <summary>The child thread, created once (spec 17 §6.2 step 2): a rerun finds it and creates nothing.</summary>
    internal static async Task EnsureThreadAsync(ToolInvocation invocation, DelegationPlan plan, CancellationToken ct)
    {
        var services = invocation.Host.Services;
        var db = services.GetRequiredService<OtomoDbContext>();
        if (await db.Threads.AsNoTracking().AnyAsync(t => t.Id == plan.ThreadId, ct))
        {
            return;
        }
        var task = DelegationToolProvider.StringArg(invocation.Arguments, "task")?.Trim().ReplaceLineEndings(" ") ?? "";
        var thread = new AgentThread
        {
            Id = plan.ThreadId,
            AgentId = plan.AgentId,
            Title = DelegationToolProvider.Cut($"From {plan.ParentName}: {DelegationToolProvider.Cut(task, TitleTaskChars)}", 200),
            Origin = ThreadOrigin.Delegation,
            ParentThreadId = invocation.ThreadId,
            CreatedAt = invocation.Host.Time.GetUtcNow(),
        };
        await ChildThreads.CreateAsync(services, thread, ct);
    }

    /// <summary>The submission's request ID: one per tool call, so a rerun never starts a second child (spec 17 §6.2 step 3).</summary>
    public static string RequestId(Guid toolCallId) => string.Create(CultureInfo.InvariantCulture, $"deleg:{toolCallId:N}");

    /// <summary>Null when the child run was submitted (now or by an earlier try); otherwise why the thread rejected it.</summary>
    internal static async Task<string?> SubmitAsync(
        ToolInvocation invocation, DelegationPlan plan, string task, IReadOnlyList<string> attachments, Guid? parentTaskId, CancellationToken ct)
    {
        var text = new StringBuilder(task);
        text.Append(CultureInfo.InvariantCulture, $"\n\n---\nDelegated by {plan.ParentName} (@{plan.ParentSlug}). Your final answer is returned to the delegating agent.");
        if (attachments.Count > 0)
        {
            text.Append("\nFiles from the delegating agent are in your sandbox: ").Append(string.Join(", ", attachments)).Append('.');
        }
        var submission = new ThreadSubmission
        {
            Text = text.ToString(),
            Mode = SubmissionMode.Queue,
            RunId = plan.RunId,
            ParentRunId = invocation.RunId,
            ParentTaskId = parentTaskId,
        };
        return await ChildThreads.SubmitAsync(invocation.Host.Services, plan.ThreadId, RequestId(invocation.ToolCallId), submission, ct);
    }

    internal sealed record CopyOutcome(IReadOnlyList<string> Paths, string? ErrorCode, string? ErrorMessage);
}

/// <summary>A delegation decided by <see cref="DelegateToAgentTool"/>: the child's IDs, or why it is refused.</summary>
public sealed record DelegationPlan
{
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public Guid AgentId { get; init; }
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public string ParentName { get; init; } = "";
    public string ParentSlug { get; init; } = "";
    public Guid ThreadId { get; init; }
    public Guid RunId { get; init; }
    public DelegationMode Mode { get; init; }

    public static DelegationPlan Refused(string code, string message) => new() { ErrorCode = code, ErrorMessage = message };
}
