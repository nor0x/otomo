using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime.Projections;

namespace Otomo.Server.Runtime;

/// <summary>
/// Applies the runtime's projection changes to threads, runs, run steps, tool calls, agent runtime states and notifications,
/// inside the durable commit's transaction (spec 06 RT-02, spec 07 §5.6).
/// </summary>
internal sealed class RuntimeProjectionHandler(TimeProvider time, AgentStatusChanges statusChanges, CliAccounts.CliAccountChanges accountChanges)
    : IProjectionHandler<OtomoDbContext>
{
    /// <summary>A failed run shows the agent as <c>Error</c> for this long, unless a run succeeds (spec 06 §6.5).</summary>
    public static readonly TimeSpan ErrorWindow = TimeSpan.FromHours(1);

    public async ValueTask ApplyAsync(IReadOnlyList<object> changes, OtomoDbContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var change in changes)
        {
            await ApplyAsync(change, context, ct);
        }
    }

    private async Task ApplyAsync(object change, OtomoDbContext db, CancellationToken ct)
    {
        switch (change)
        {
            case ThreadCreated c:
                db.Threads.Add(new AgentThread
                {
                    Id = c.ThreadId,
                    AgentId = c.AgentId,
                    Title = c.Title,
                    Origin = c.Origin,
                    CreatedByUserId = c.CreatedByUserId,
                    ParentThreadId = c.ParentThreadId,
                    JobId = c.JobId,
                });
                break;

            case ThreadGuestAdded c:
                if (await db.ThreadGuests.FindAsync([c.ThreadId, c.AgentId], ct) is null)
                {
                    db.ThreadGuests.Add(new ThreadGuest { ThreadId = c.ThreadId, AgentId = c.AgentId, GuestThreadId = c.GuestThreadId, FirstMentionedAt = c.At });
                }
                break;

            case GuestTurnEnded c when await db.ThreadGuests.FindAsync([c.ThreadId, c.AgentId], ct) is { } guest:
                guest.LastTurnAt = c.At;
                guest.TurnCount++;
                guest.LastContextSeq = Math.Max(guest.LastContextSeq, c.LastContextSeq);
                break;

            case ThreadChanged c when await db.Threads.FindAsync([c.ThreadId], ct) is { } thread:
                thread.Title = c.Title ?? thread.Title;
                thread.Pinned = c.Pinned ?? thread.Pinned;
                if (c.Archived is { } archived)
                {
                    thread.ArchivedAt = archived ? thread.ArchivedAt ?? c.At ?? time.GetUtcNow() : null;
                }
                break;

            case ThreadTitleGenerated c when await db.Threads.FindAsync([c.ThreadId], ct) is { } thread && thread.Title.Length == 0:
                thread.Title = c.Title;
                break;

            case ThreadActivity c when await db.Threads.FindAsync([c.ThreadId], ct) is { } thread:
                if (thread.LastEntryAt is null || thread.LastEntryAt < c.At)
                {
                    thread.LastEntryAt = c.At;
                }
                break;

            case RunCreated c:
                db.Runs.Add(new Run
                {
                    Id = c.RunId,
                    AgentId = c.AgentId,
                    AgentVersionId = c.AgentVersionId,
                    ThreadId = c.ThreadId,
                    SubmissionId = c.SubmissionId,
                    Origin = c.Origin,
                    ParentRunId = c.ParentRunId,
                    JobRunId = c.JobRunId,
                    Status = RunStatus.Queued,
                    DurableTaskId = c.RunId,
                });
                await MarkParentAgentAsync(db, c.ParentRunId, ct);
                break;

            case RunStarted c when await db.Runs.FindAsync([c.RunId], ct) is { } run:
                if (!IsActive(run.Status))
                {
                    var state = await StateAsync(db, run.AgentId, ct);
                    state.ActiveRunCount++;
                    state.LastActivityAt = c.At;
                    state.CurrentActivity = Otomo.Runtime.AgentActivity.Thinking;
                    await RecomputeAsync(db, state, ct);
                }
                run.Status = RunStatus.Running;
                run.StartedAt ??= c.At;
                run.AgentVersionId = c.AgentVersionId;
                run.TraceId ??= c.TraceId;
                break;

            case RunStatusChanged c when await db.Runs.FindAsync([c.RunId], ct) is { } run:
                run.Status = c.Status;
                break;

            case RunFinished c when await db.Runs.FindAsync([c.RunId], ct) is { } run:
                var wasActive = IsActive(run.Status);
                run.Status = c.Status;
                run.CompletedAt = c.At;
                run.ErrorCode = c.ErrorCode;
                run.ErrorMessage = c.ErrorMessage;
                run.StepCount = c.StepCount;
                run.InputTokens = c.InputTokens;
                run.OutputTokens = c.OutputTokens;
                run.CachedInputTokens = c.CachedInputTokens;
                run.CostMicroUsd = c.CostMicroUsd;
                var agentState = await StateAsync(db, run.AgentId, ct);
                if (wasActive)
                {
                    agentState.ActiveRunCount = Math.Max(0, agentState.ActiveRunCount - 1);
                }
                if (agentState.ActiveRunCount == 0)
                {
                    agentState.CurrentActivity = null;
                }
                agentState.LastActivityAt = c.At;
                if (c.Status == RunStatus.Failed)
                {
                    agentState.LastErrorCode = c.ErrorCode;
                    agentState.LastErrorMessage = c.ErrorMessage;
                }
                else if (c.Status == RunStatus.Completed)
                {
                    agentState.LastErrorCode = null;
                    agentState.LastErrorMessage = null;
                }
                await RecomputeAsync(db, agentState, ct);
                await MarkParentAgentAsync(db, run.ParentRunId, ct);
                break;

            case RunStepStarted c:
                await SetActivityAsync(db, c.RunId, Otomo.Runtime.AgentActivity.Thinking, ct);
                db.RunSteps.Add(new RunStep
                {
                    Id = c.StepId,
                    RunId = c.RunId,
                    Index = c.Index,
                    ConnectionId = c.Model.ConnectionId,
                    ModelId = c.Model.ModelId,
                    StartedAt = c.At,
                    AssistantEntrySeq = c.AssistantEntrySeq,
                });
                break;

            case RunStepCompleted c when await db.RunSteps.FindAsync([c.StepId], ct) is { } step:
                step.CompletedAt = c.At;
                step.InputTokens = c.InputTokens;
                step.OutputTokens = c.OutputTokens;
                step.CachedInputTokens = c.CachedInputTokens;
                step.CostMicroUsd = c.CostMicroUsd;
                step.FinishReason = c.FinishReason is { Length: > 32 } reason ? reason[..32] : c.FinishReason;
                break;

            case ToolCallCreated c:
                db.ToolCalls.Add(new ToolCall
                {
                    Id = c.ToolCallId,
                    ProviderCallId = c.ProviderCallId.Length > 128 ? c.ProviderCallId[..128] : c.ProviderCallId,
                    RunId = c.RunId,
                    StepId = c.StepId,
                    ToolName = c.ToolName,
                    Source = c.Source,
                    ArgumentsJson = c.Arguments,
                    Status = ToolCallStatus.Pending,
                    DurableTaskId = c.TaskId,
                });
                break;

            case ToolCallChanged c when await db.ToolCalls.FindAsync([c.ToolCallId], ct) is { } call:
                call.Status = c.Status;
                await SetActivityAsync(db, call.RunId, c.Status switch
                {
                    ToolCallStatus.Running => Otomo.Runtime.AgentActivity.Describe(call.ToolName, call.ArgumentsJson),
                    ToolCallStatus.AwaitingApproval => Otomo.Runtime.AgentActivity.WaitingForApproval,
                    ToolCallStatus.Pending => null,
                    _ => Otomo.Runtime.AgentActivity.Thinking,
                }, ct);
                if (c.Status == ToolCallStatus.Running)
                {
                    call.StartedAt ??= c.At;
                }
                else if (c.Status is not (ToolCallStatus.Pending or ToolCallStatus.AwaitingApproval))
                {
                    call.CompletedAt = c.At;
                    call.ResultPreview = c.ResultPreview is { Length: > 1000 } preview ? preview[..1000] : c.ResultPreview;
                    call.ResultEntrySeq = c.ResultEntrySeq ?? call.ResultEntrySeq;
                }
                break;

            case InputRequestCreated c:
                db.InputRequests.Add(new InputRequest
                {
                    Id = c.InputRequestId,
                    AgentId = c.AgentId,
                    ThreadId = c.ThreadId,
                    RunId = c.RunId,
                    ToolCallId = c.ToolCallId,
                    Kind = c.Kind,
                    Status = InputRequestStatus.Pending,
                    Payload = c.Payload,
                    ExpiresAt = c.ExpiresAt,
                    DurableTaskId = c.DurableTaskId,
                });
                if (c.ToolCallId is { } toolCallId && c.Kind == InputRequestKind.Approval && await db.ToolCalls.FindAsync([toolCallId], ct) is { } approvalCall)
                {
                    approvalCall.ApprovalRequestId = c.InputRequestId;
                }
                if (await db.Runs.FindAsync([c.RunId], ct) is { Status: RunStatus.Running } askingRun)
                {
                    askingRun.Status = RunStatus.WaitingForInput;
                }
                var askingState = await StateAsync(db, c.AgentId, ct);
                askingState.PendingInputCount++;
                askingState.CurrentActivity = c.Kind == InputRequestKind.Approval
                    ? Otomo.Runtime.AgentActivity.WaitingForApproval
                    : Otomo.Runtime.AgentActivity.WaitingForAnswer;
                await RecomputeAsync(db, askingState, ct);
                break;

            case InputRequestResolved c when await db.InputRequests.FindAsync([c.InputRequestId], ct) is { Status: InputRequestStatus.Pending } request:
                request.Status = c.Status;
                request.Response = c.Response;
                request.AnsweredByUserId = c.AnsweredByUserId;
                request.AnsweredAt = c.At;
                if (await db.Runs.FindAsync([request.RunId], ct) is { Status: RunStatus.WaitingForInput } waitingRun
                    && !await db.InputRequests.AnyAsync(r => r.RunId == request.RunId && r.Id != request.Id && r.Status == InputRequestStatus.Pending, ct))
                {
                    waitingRun.Status = RunStatus.Running;
                }
                var answeredState = await StateAsync(db, request.AgentId, ct);
                answeredState.PendingInputCount = Math.Max(0, answeredState.PendingInputCount - 1);
                if (answeredState.PendingInputCount == 0 && answeredState.ActiveRunCount > 0)
                {
                    answeredState.CurrentActivity = Otomo.Runtime.AgentActivity.Thinking;
                }
                await RecomputeAsync(db, answeredState, ct);
                break;

            case ExternalSessionSaved c when await db.Threads.FindAsync([c.ThreadId], ct) is { } thread:
                thread.ExternalSessionId = c.SessionId.Length > 200 ? c.SessionId[..200] : c.SessionId;
                break;

            case ExternalUsageRecorded c:
                db.UsageRecords.Add(new UsageRecord
                {
                    AgentId = c.AgentId,
                    RunId = c.RunId,
                    StepId = c.StepId,
                    ConnectionId = Guid.Empty,
                    ModelId = c.ModelId.Length > 200 ? c.ModelId[..200] : c.ModelId,
                    Purpose = ModelPurpose.Chat,
                    InputTokens = c.InputTokens,
                    OutputTokens = c.OutputTokens,
                    CachedInputTokens = c.CachedInputTokens,
                    CostMicroUsd = c.CostMicroUsd,
                    CliAccountId = c.CliAccountId,
                    ValueMicroUsd = c.ValueMicroUsd,
                });
                break;

            case CliLimitsObserved c:
                // A direct update in the commit's transaction: the account's ETag (an open edit dialog) stays as it is.
                var current = await db.CliAccounts.AsNoTracking().Where(a => a.Id == c.AccountId).Select(a => new { a.Limits }).FirstOrDefaultAsync(ct);
                if (current is not null)
                {
                    var merged = Otomo.Core.CliAccounts.CliLimits.Merge(current.Limits, c.Windows, LimitSource.Run);
                    await db.CliAccounts.Where(a => a.Id == c.AccountId).ExecuteUpdateAsync(u => u.SetProperty(a => a.Limits, merged), ct);
                    accountChanges.Mark(c.AccountId);
                }
                break;

            case CliAccountExpired c:
                if (await db.CliAccounts.Where(a => a.Id == c.AccountId && a.Status == CliAccountStatus.SignedIn)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, CliAccountStatus.Expired).SetProperty(a => a.LastCheckedAt, c.At), ct) > 0)
                {
                    accountChanges.Mark(c.AccountId);
                }
                break;

            case NotificationRequested c:
                var owners = await db.WorkspaceMembers.AsNoTracking()
                    .Where(m => m.WorkspaceId == db.CurrentWorkspaceId).Select(m => m.UserId).ToListAsync(ct);
                for (var i = 0; i < owners.Count; i++)
                {
                    db.Notifications.Add(new Notification
                    {
                        Id = i == 0 ? c.NotificationId : Guid.CreateVersion7(),
                        UserId = owners[i],
                        Kind = c.Kind,
                        Title = c.Title.Length > 200 ? c.Title[..200] : c.Title,
                        Body = c.Body,
                        Route = c.Route,
                    });
                }
                break;

            default:
                if (!await Artifacts.ArtifactProjections.TryApplyAsync(change, db, ct)
                    && !await Jobs.JobProjections.TryApplyAsync(change, db, ct))
                {
                    await Knowledge.KnowledgeProjections.TryApplyAsync(change, db, ct);
                }
                break;
        }
    }

    private static bool IsActive(RunStatus status) => status is RunStatus.Running or RunStatus.WaitingForInput;

    /// <summary>A child run started or ended: the delegating agent's <c>delegatingToAgentIds</c> changed (spec 23 §5.1).</summary>
    private async Task MarkParentAgentAsync(OtomoDbContext db, Guid? parentRunId, CancellationToken ct)
    {
        if (parentRunId is { } id && await db.Runs.FindAsync([id], ct) is { } parent)
        {
            statusChanges.Mark(parent.AgentId);
        }
    }

    /// <summary>
    /// Sets the current activity of the run's agent (spec 17 §6.1) while the run is active; <paramref name="activity"/> null
    /// keeps it. While the agent waits for input, a running tool of another run does not hide that.
    /// </summary>
    private async Task SetActivityAsync(OtomoDbContext db, Guid runId, string? activity, CancellationToken ct)
    {
        if (activity is null || await db.Runs.FindAsync([runId], ct) is not { } run || !IsActive(run.Status))
        {
            return;
        }
        var state = await StateAsync(db, run.AgentId, ct);
        if (state.PendingInputCount > 0 && activity != Otomo.Runtime.AgentActivity.WaitingForApproval)
        {
            return;
        }
        if (state.CurrentActivity != activity)
        {
            state.CurrentActivity = activity;
            state.UpdatedAt = time.GetUtcNow();
            statusChanges.Mark(state.AgentId);
        }
    }

    private async Task<AgentRuntimeState> StateAsync(OtomoDbContext db, Guid agentId, CancellationToken ct)
    {
        if (await db.AgentRuntimeStates.FindAsync([agentId], ct) is { } state)
        {
            return state;
        }
        state = new AgentRuntimeState { AgentId = agentId, UpdatedAt = time.GetUtcNow() };
        db.AgentRuntimeStates.Add(state);
        return state;
    }

    /// <summary>Spec 06 §6.5.</summary>
    private async Task RecomputeAsync(OtomoDbContext db, AgentRuntimeState state, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var enabled = await db.Agents.Where(a => a.Id == state.AgentId).Select(a => a.Enabled).FirstOrDefaultAsync(ct);
        state.Status = !enabled ? AgentStatus.Disabled
            : state.PendingInputCount > 0 ? AgentStatus.WaitingForInput
            : state.ActiveRunCount > 0 ? AgentStatus.Running
            : state.LastErrorCode is not null && state.LastActivityAt > now - ErrorWindow ? AgentStatus.Error
            : AgentStatus.Idle;
        state.UpdatedAt = now;
        statusChanges.Mark(state.AgentId);
    }
}

/// <summary>Agents whose runtime state changed in a commit; <see cref="AgentStatusBroadcaster"/> publishes them.</summary>
internal sealed class AgentStatusChanges
{
    private readonly ConcurrentDictionary<Guid, byte> _dirty = new();

    public void Mark(Guid agentId) => _dirty[agentId] = 0;

    public IReadOnlyList<Guid> Take()
    {
        var ids = _dirty.Keys.ToList();
        foreach (var id in ids)
        {
            _dirty.TryRemove(id, out _);
        }
        return ids;
    }
}
