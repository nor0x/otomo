using System.Collections.Concurrent;
using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Notifications;
using Otomo.Runtime.Projections;
using Otomo.Runtime.SessionSecrets;

namespace Otomo.Runtime.Inputs;

// Input requests (spec 15 §5, §6.3, §6.4): questions and approvals that wait for the user. A request is created inside a
// task phase; the asker sleeps on the signal input.answer (key = request ID) or, outside a task, waits in process. Only an
// authenticated user answers, through the API (D16).

/// <summary>The answer that wakes the asker. <see cref="Response"/> is a <c>QuestionResponse</c> or <c>ApprovalResponse</c>.</summary>
public sealed record InputAnswer(JsonElement Response, InputAnsweredBy AnsweredBy, Guid? UserId);

public static class InputSignals
{
    public static readonly SignalDefinition<InputAnswer> Answer = new("input.answer");
}

/// <summary>
/// A request to create. <paramref name="Payload"/> is a <see cref="QuestionPayload"/> or <see cref="ApprovalPayload"/>;
/// <paramref name="WaitingTaskId"/> is the task that sleeps on the answer (null: the asker waits in process).
/// </summary>
public sealed record InputRequestDraft(
    Guid AgentId,
    string AgentName,
    Guid ThreadId,
    Guid RunId,
    Guid? ToolCallId,
    InputRequestKind Kind,
    object Payload,
    DateTimeOffset? ExpiresAt,
    Guid? WaitingTaskId);

/// <summary>The request after it was answered or cancelled, with the answer and what "remember" added.</summary>
public sealed record AnswerResult(InputRequest Request, InputAnswer Answer, IReadOnlyList<string> RememberedPatterns);

public interface IInputRequestService
{
    /// <summary>Called inside a task phase; returns the request ID. The caller sleeps on <see cref="InputSignals.Answer"/> with key = request ID.</summary>
    Guid Create(CommitBuilder tx, InputRequestDraft draft);

    /// <summary>Validates and delivers the user's answer; <c>409 not_pending</c> when it is no longer pending.</summary>
    Task<AnswerResult> AnswerAsync(Guid requestId, JsonElement response, Guid userId, CancellationToken ct);

    /// <summary>Dismisses the request; the asker gets "The user dismissed the request." A secret request is declined.</summary>
    Task<AnswerResult> CancelAsync(Guid requestId, Guid userId, CancellationToken ct);

    /// <summary>
    /// Answers a secret request (spec 30 §6.2): validates the value, puts it into the session secret store and commits the
    /// answer <c>{ provided: true, expiresAt }</c>. The value is in nothing that is committed, emitted or returned.
    /// </summary>
    Task<AnswerResult> ProvideSecretAsync(Guid requestId, string value, int? ttlMinutes, bool keepForAgent, Guid userId, CancellationToken ct);
}

/// <summary>Saves an "Always allow" rule as a new agent version (spec 15 §6.3); implemented by the server.</summary>
public interface IApprovalRuleStore
{
    Task AddAllowPatternsAsync(Guid agentId, IReadOnlyList<string> patterns, CancellationToken ct);
}

/// <summary>Askers that wait in process (MCP elicitation, the bridge's <c>otomo ask</c>), keyed by request ID.</summary>
public sealed class InputWaiters
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<InputAnswer>> _waiting = new();

    public async Task<InputAnswer> WaitAsync(Guid requestId, CancellationToken ct)
    {
        var source = _waiting.GetOrAdd(requestId, _ => new TaskCompletionSource<InputAnswer>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            return await source.Task.WaitAsync(ct);
        }
        finally
        {
            if (source.Task.IsCompleted || ct.IsCancellationRequested)
            {
                _waiting.TryRemove(requestId, out _);
            }
        }
    }

    public bool IsWaiting(Guid requestId) => _waiting.ContainsKey(requestId);

    public void Complete(Guid requestId, InputAnswer answer)
    {
        if (_waiting.TryGetValue(requestId, out var source))
        {
            source.TrySetResult(answer);
        }
    }
}

/// <summary><c>inputRequest.created</c> / <c>inputRequest.resolved</c> data (spec 03 §5.7).</summary>
public sealed record InputRequestEventData(
    Guid Id,
    Guid AgentId,
    Guid ThreadId,
    Guid RunId,
    Guid? ToolCallId,
    InputRequestKind Kind,
    InputRequestStatus Status,
    JsonElement Payload,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt);

public sealed record InputRequestResolvedEventData(Guid Id, Guid AgentId, Guid ThreadId, Guid RunId, InputRequestStatus Status, InputAnsweredBy AnsweredBy);

/// <summary>Events about input requests.</summary>
public static class InputEvents
{
    public const string Created = "inputRequest.created";
    public const string Resolved = "inputRequest.resolved";
}

/// <summary>The request a resolution is about (from the request row or the asker's own state).</summary>
public sealed record InputRequestRef(Guid Id, Guid AgentId, Guid ThreadId, Guid RunId);

/// <summary>The commit parts of input requests, shared by the service, the tool task and the <c>ask_user</c> tool.</summary>
public static class InputRequestCommits
{
    /// <summary>State doc (scope = request ID) written once when the request is resolved: two answers cannot both win.</summary>
    public const string ResolvedDoc = "inputRequest.resolved";

    /// <summary>What the asker is told when the user dismisses a request.</summary>
    public const string DismissedMessage = "The user dismissed the request.";

    /// <summary>Creates the request; <paramref name="id"/> lets an in-process asker register its waiter before the commit.</summary>
    public static Guid Create(CommitBuilder tx, InputRequestDraft draft, DateTimeOffset now, Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(draft);
        var requestId = id ?? Guid.CreateVersion7(now);
        var payload = JsonSerializer.SerializeToElement(draft.Payload, draft.Payload.GetType(), OtomoJson.Options);
        tx.Project(new InputRequestCreated(requestId, draft.AgentId, draft.ThreadId, draft.RunId, draft.ToolCallId, draft.Kind, payload, draft.ExpiresAt, draft.WaitingTaskId));
        ThreadEvents.AppendEntry(tx, draft.ThreadId, EntryTypes.InputRequest, new InputRequestPayload(requestId, draft.Kind, payload), draft.RunId, now);
        var data = new InputRequestEventData(requestId, draft.AgentId, draft.ThreadId, draft.RunId, draft.ToolCallId, draft.Kind, InputRequestStatus.Pending, payload, now, draft.ExpiresAt);
        tx.Emit(RuntimeTopics.Workspace, InputEvents.Created, data);
        tx.Emit(RuntimeTopics.Thread(draft.ThreadId), InputEvents.Created, data);
        ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(draft.RunId, draft.ThreadId, draft.AgentId, RunStatus.WaitingForInput));
        var (title, body) = draft.Payload switch
        {
            ApprovalPayload a => ($"{draft.AgentName} needs your approval", $"Run {a.ToolName}: {a.Reason}"),
            QuestionPayload q => ($"{draft.AgentName} asks a question", Shorten(q.Prompt, 200)),
            // Never the agent's reason: external channels are third parties (spec 30 §6.9).
            SecretPayload s => ($"{draft.AgentName} needs a secret", $"{s.Name} — open the conversation to provide it"),
            _ => ($"{draft.AgentName} needs your input", ""),
        };
        NotificationCommits.Request(tx, NotificationKind.InputRequested, title, body, draft.AgentId, draft.ThreadId, now);
        return requestId;
    }

    /// <summary>
    /// Ends a pending request: the guard doc, the projection, the <c>input.response</c> entry and the event. The commit
    /// fails with a state doc conflict when the request was resolved already.
    /// </summary>
    public static void Resolve(CommitBuilder tx, InputRequestRef request, InputRequestStatus status, InputAnswer answer, DateTimeOffset now, bool guard = true)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answer);
        if (guard)
        {
            tx.SetStateDoc(request.Id, ResolvedDoc, new { status }, expectedVersion: 0);
        }
        tx.Project(new InputRequestResolved(request.Id, status, answer.Response, answer.UserId, now));
        ThreadEvents.AppendEntry(tx, request.ThreadId, EntryTypes.InputResponse, new InputResponsePayload(request.Id, answer.Response, answer.AnsweredBy), request.RunId, now);
        var data = new InputRequestResolvedEventData(request.Id, request.AgentId, request.ThreadId, request.RunId, status, answer.AnsweredBy);
        tx.Emit(RuntimeTopics.Workspace, InputEvents.Resolved, data);
        tx.Emit(RuntimeTopics.Thread(request.ThreadId), InputEvents.Resolved, data);
        if (status != InputRequestStatus.Cancelled || answer.UserId is not null)
        {
            // The run goes on (the projection keeps WaitingForInput while other requests of the run are pending).
            ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(request.RunId, request.ThreadId, request.AgentId, RunStatus.Running));
        }
    }

    /// <summary>True when the request has been resolved (answered, expired or cancelled).</summary>
    public static async Task<bool> IsResolvedAsync(IDurableStorage storage, Guid requestId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return await storage.GetStateDocAsync(requestId, ResolvedDoc, ct) is not null;
    }

    /// <summary>The answer signal of a request among <paramref name="signals"/>, if any.</summary>
    public static InputAnswer? FindAnswer(IEnumerable<SignalRecord> signals, Guid requestId)
    {
        ArgumentNullException.ThrowIfNull(signals);
        var key = requestId.ToString();
        var signal = signals.LastOrDefault(s => s.Name == InputSignals.Answer.Name && s.Key == key);
        return signal?.Value?.Deserialize<InputAnswer>(OtomoJson.Options);
    }

    /// <summary>
    /// The answer that woke the task: from its wake signals, or from storage when it arrived while the phase ran (a
    /// timeout racing an answer).
    /// </summary>
    public static async Task<InputAnswer?> FindAnswerAsync(IReadOnlyList<SignalRecord> wakeSignals, IDurableStorage storage, Guid taskId, Guid requestId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return FindAnswer(wakeSignals, requestId) ?? FindAnswer(await storage.GetSignalsAsync(taskId, ct), requestId);
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>Thread-scoped allow patterns remembered from approvals ("Approve for this thread").</summary>
public sealed record ThreadApprovalsDoc(List<string> Allow);

/// <summary>
/// <see cref="IInputRequestService"/>: creates requests in task commits and answers them with one harness commit that
/// signals the waiting task, projects the request, appends <c>input.response</c> and emits <c>inputRequest.resolved</c>.
/// </summary>
public sealed class InputRequestService(
    DurableHarness harness,
    IDurableStorage storage,
    IRuntimeStore store,
    InputWaiters waiters,
    TimeProvider time,
    ILogger<InputRequestService> log,
    IApprovalRuleStore? rules = null,
    ISessionSecretStore? secrets = null,
    IOptions<SessionSecretOptions>? secretOptions = null,
    IAgentSecretKeeper? keeper = null) : IInputRequestService
{
    public const int MaxTextLength = 20_000;
    public const int MaxNoteLength = 2_000;

    public Guid Create(CommitBuilder tx, InputRequestDraft draft) => InputRequestCommits.Create(tx, draft, time.GetUtcNow());

    public async Task<AnswerResult> AnswerAsync(Guid requestId, JsonElement response, Guid userId, CancellationToken ct)
    {
        var request = await PendingAsync(requestId, ct);
        if (request.Kind == InputRequestKind.Secret)
        {
            // The value must never pass through the generic answer path (spec 30 §5.2).
            throw OtomoException.Validation("use_secret_endpoint", "Secret requests are answered with POST /api/input-requests/{id}/secret.");
        }
        // A UI answer to a question without a UI, or another answer to one with a UI, is a 422 (spec 27 §5.7).
        if (request.Kind == InputRequestKind.Question && response.ValueKind == JsonValueKind.Object
            && UiProblem(request.Payload, response) is { } uiProblem)
        {
            throw new OtomoException("ui_answer_invalid", uiProblem, 422);
        }
        if (Validate(request.Kind, request.Payload, response) is { } problem)
        {
            throw OtomoException.Validation("invalid_response", problem);
        }
        var remember = ApprovalRemember.Once;
        var patterns = Array.Empty<string>();
        if (request.Kind == InputRequestKind.Approval)
        {
            var approval = response.Deserialize<ApprovalResponse>(OtomoJson.Options)!;
            if (approval.Decision == ApprovalChoice.Approve && approval.Remember != ApprovalRemember.Once)
            {
                patterns = request.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)?.RememberPatterns ?? [];
                if (patterns.Length == 0)
                {
                    throw OtomoException.Validation("invalid_response", "This call cannot be remembered; approve it once instead.");
                }
                remember = approval.Remember;
            }
        }
        var answer = new InputAnswer(response.Clone(), InputAnsweredBy.User, userId);
        await ResolveAsync(request, InputRequestStatus.Answered, answer, remember == ApprovalRemember.Once ? [] : patterns, ct);
        if (remember == ApprovalRemember.Always && rules is not null)
        {
            try
            {
                await rules.AddAllowPatternsAsync(request.AgentId, patterns, ct);
            }
            catch (OtomoException ex)
            {
                // The call is approved already; only the rule could not be saved (e.g. the agent was deleted).
                log.LogWarning("Could not save the approval rule of input request {InputRequestId}: {ErrorCode}", request.Id, ex.ErrorCode);
            }
        }
        return new AnswerResult(await store.GetInputRequestAsync(requestId, ct) ?? request, answer, remember == ApprovalRemember.Once ? [] : patterns);
    }

    public async Task<AnswerResult> CancelAsync(Guid requestId, Guid userId, CancellationToken ct)
    {
        var request = await PendingAsync(requestId, ct);
        var response = request.Kind == InputRequestKind.Secret
            ? JsonSerializer.SerializeToElement(SecretResponse.Declined, OtomoJson.Options)
            : JsonSerializer.SerializeToElement(new { dismissed = true });
        var answer = new InputAnswer(response, InputAnsweredBy.Cancelled, userId);
        await ResolveAsync(request, InputRequestStatus.Cancelled, answer, [], ct);
        return new AnswerResult(await store.GetInputRequestAsync(requestId, ct) ?? request, answer, []);
    }

    public async Task<AnswerResult> ProvideSecretAsync(Guid requestId, string value, int? ttlMinutes, bool keepForAgent, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (secrets is null)
        {
            throw OtomoException.Unavailable("session_secrets_unavailable", "Session secrets are not available on this server.");
        }
        var limits = secretOptions?.Value ?? new SessionSecretOptions();
        var request = await PendingAsync(requestId, ct);
        if (request.Kind != InputRequestKind.Secret)
        {
            throw OtomoException.Validation("not_a_secret_request", "Only secret requests take a secret; answer this request with POST /api/input-requests/{id}/answer.");
        }
        var payload = request.Payload.Deserialize<SecretPayload>(OtomoJson.Options) ?? new SecretPayload();
        if (SecretValueProblem(value, limits) is { } problem)
        {
            throw OtomoException.Validation("invalid_secret_value", problem);
        }
        if (keepForAgent && (!payload.CanKeepForAgent || keeper is null))
        {
            throw OtomoException.Validation("keep_not_allowed", "This secret can't be kept for the agent: it has no sandbox.");
        }
        var minutes = ttlMinutes ?? (payload.TtlMinutes > 0 ? payload.TtlMinutes : limits.DefaultTtlMinutes);
        if (minutes < MinSecretTtlMinutes || minutes > limits.MaxTtlMinutes)
        {
            throw OtomoException.Validation("invalid_ttl", $"Keep a secret between {MinSecretTtlMinutes} minutes and {limits.MaxTtlMinutes / 60} hours.");
        }
        var now = time.GetUtcNow();
        var info = new SessionSecretInfo(payload.Name, request.ThreadId, request.AgentId, userId, now, now.AddMinutes(minutes), payload.AllowedHosts);
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        try
        {
            secrets.Set(info, bytes);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
        // Spec 32 §6.7: kept as a workspace secret and an agent variable too. A failure leaves the session secret, and the
        // answer says it was not kept.
        string? keptFor = null;
        OtomoException? keepFailure = null;
        if (keepForAgent)
        {
            try
            {
                keptFor = await keeper!.KeepAsync(request.AgentId, payload.Name, value, ct);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "agent_config_changed")
            {
                keepFailure = ex;
            }
        }
        var response = new SecretResponse(true, info.ExpiresAt) { KeptForAgent = keptFor, NotKept = keepFailure is not null };
        var answer = new InputAnswer(JsonSerializer.SerializeToElement(response, OtomoJson.Options), InputAnsweredBy.User, userId);
        try
        {
            await ResolveAsync(request, InputRequestStatus.Answered, answer, [], ct);
        }
        catch
        {
            // A stored value without an answered request would be invisible to the user (spec 30 §6.2).
            secrets.Remove(info.ThreadId, info.AgentId, info.Name);
            throw;
        }
        if (keepFailure is not null)
        {
            throw keepFailure;
        }
        return new AnswerResult(await store.GetInputRequestAsync(requestId, ct) ?? request, answer, []);
    }

    /// <summary>The shortest lifetime of a session secret (spec 30 §5.1).</summary>
    public const int MinSecretTtlMinutes = 5;

    /// <summary>Null when the value can be a session secret: not empty, within the size limit, no control characters but tab and line breaks.</summary>
    public static string? SecretValueProblem(string value, SessionSecretOptions limits)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(limits);
        if (value.Length == 0)
        {
            return "The secret is empty.";
        }
        if (System.Text.Encoding.UTF8.GetByteCount(value) > limits.MaxValueBytes)
        {
            return $"A secret can have at most {limits.MaxValueBytes:N0} bytes.";
        }
        if (value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
        {
            return "The secret contains control characters.";
        }
        return null;
    }

    private async Task<InputRequest> PendingAsync(Guid requestId, CancellationToken ct)
    {
        var request = await store.GetInputRequestAsync(requestId, ct)
            ?? throw OtomoException.NotFound("input_request_not_found", "The input request does not exist.");
        if (request.Status != InputRequestStatus.Pending || await InputRequestCommits.IsResolvedAsync(storage, requestId, ct))
        {
            throw NotPending();
        }
        if (request.DurableTaskId is null && !waiters.IsWaiting(requestId))
        {
            // The asker waited in process and is gone (a server restart): nobody can receive the answer.
            await TryResolveAsync(request, InputRequestStatus.Cancelled, new InputAnswer(JsonSerializer.SerializeToElement(new { gone = true }), InputAnsweredBy.Cancelled, null), ct);
            throw NotPending("Nobody is waiting for this request any more.");
        }
        return request;
    }

    private async Task ResolveAsync(InputRequest request, InputRequestStatus status, InputAnswer answer, string[] threadPatterns, CancellationToken ct)
    {
        var reference = new InputRequestRef(request.Id, request.AgentId, request.ThreadId, request.RunId);
        for (var attempt = 0; ; attempt++)
        {
            var approvals = threadPatterns.Length > 0 ? await storage.GetStateDocAsync(request.ThreadId, ThreadDocs.Approvals, ct) : null;
            try
            {
                await harness.CommitAsync(tx =>
                {
                    InputRequestCommits.Resolve(tx, reference, status, answer, time.GetUtcNow());
                    if (request.DurableTaskId is { } task)
                    {
                        tx.Signal(task, InputSignals.Answer, request.Id.ToString(), answer, strict: true);
                    }
                    if (threadPatterns.Length > 0)
                    {
                        var current = EntryJson.Read<ThreadApprovalsDoc>(approvals?.Value)?.Allow ?? [];
                        tx.SetStateDoc(request.ThreadId, ThreadDocs.Approvals, new ThreadApprovalsDoc([.. current.Union(threadPatterns, StringComparer.Ordinal)]), approvals?.Version ?? 0);
                    }
                }, ct);
                break;
            }
            catch (DurableCommitException ex) when (ex.Failure is CommitFailure.TaskClosed or CommitFailure.TaskNotFound or CommitFailure.DuplicateSignal)
            {
                throw NotPending();
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict)
            {
                // Either someone resolved the request first, or the thread's approvals changed: retry the latter.
                if (await InputRequestCommits.IsResolvedAsync(storage, request.Id, ct) || attempt >= 3)
                {
                    throw NotPending();
                }
            }
        }
        waiters.Complete(request.Id, answer);
    }

    private async Task TryResolveAsync(InputRequest request, InputRequestStatus status, InputAnswer answer, CancellationToken ct)
    {
        try
        {
            await harness.CommitAsync(tx => InputRequestCommits.Resolve(tx, new InputRequestRef(request.Id, request.AgentId, request.ThreadId, request.RunId), status, answer, time.GetUtcNow()), ct);
        }
        catch (DurableCommitException)
        {
            // Resolved concurrently; nothing to do.
        }
    }

    private static OtomoException NotPending(string? message = null) =>
        OtomoException.Conflict("not_pending", message ?? "The input request is no longer pending.");

    /// <summary>Null when <paramref name="response"/> fits the request, otherwise what is wrong (spec 15 §5.2).</summary>
    public static string? Validate(InputRequestKind kind, JsonElement payload, JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object)
        {
            return "The response must be a JSON object.";
        }
        if (kind == InputRequestKind.Secret)
        {
            return "Secret requests are answered through their own endpoint.";
        }
        try
        {
            return kind == InputRequestKind.Approval ? ValidateApproval(response) : ValidateQuestion(payload.Deserialize<QuestionPayload>(OtomoJson.Options) ?? new(), response);
        }
        catch (JsonException ex)
        {
            return "The response does not have the expected shape: " + ex.Message;
        }
    }

    private static string? ValidateApproval(JsonElement response)
    {
        // The decision must be given explicitly: an empty object must never approve.
        if (!response.TryGetProperty("decision", out var decision) || decision.ValueKind != JsonValueKind.String)
        {
            return "An approval needs a decision: approve or reject.";
        }
        var approval = response.Deserialize<ApprovalResponse>(OtomoJson.Options)!;
        if (approval.Note is { Length: > MaxNoteLength })
        {
            return $"The note can have at most {MaxNoteLength} characters.";
        }
        if (approval.Decision == ApprovalChoice.Reject && approval.Remember != ApprovalRemember.Once)
        {
            return "Only approvals can be remembered.";
        }
        return null;
    }

    /// <summary>
    /// Null when the answer fits the question's UI (spec 27 §5.5): a question with a UI takes <c>ui</c> (or text, with
    /// <c>allowFreeText</c>), one without takes no <c>ui</c>; a <c>ui</c> answer keeps the limits of a UI action.
    /// </summary>
    public static string? UiProblem(JsonElement payload, JsonElement response)
    {
        try
        {
            return UiProblem(payload.Deserialize<QuestionPayload>(OtomoJson.Options) ?? new(), response.Deserialize<QuestionResponse>(OtomoJson.Options) ?? new());
        }
        catch (JsonException ex)
        {
            return "The response does not have the expected shape: " + ex.Message;
        }
    }

    private static string? UiProblem(QuestionPayload question, QuestionResponse answer)
    {
        if (answer.Ui is { } ui)
        {
            if (question.Ui is null)
            {
                return "This question has no UI.";
            }
            if (answer.SelectedOptionIds is { Length: > 0 } || answer.FormValues is not null || !string.IsNullOrEmpty(answer.Text))
            {
                return "An answer from the UI has nothing else.";
            }
            if (string.IsNullOrWhiteSpace(ui.Label) || ui.Label.Length > UiActionPayload.MaxLabel)
            {
                return $"The label needs 1 to {UiActionPayload.MaxLabel} characters.";
            }
            if (ui.Message.Length > UiActionPayload.MaxMessage || ui.FormName is { Length: > UiActionPayload.MaxLabel })
            {
                return $"The message can have at most {UiActionPayload.MaxMessage} characters.";
            }
            if (TooLarge(ui.FormState) || TooLarge(ui.Context))
            {
                return $"Form values and context can have at most {UiActionPayload.MaxJsonBytes / 1024} KB each.";
            }
            return null;
        }
        if (question.Ui is not null)
        {
            var textOnly = !string.IsNullOrWhiteSpace(answer.Text) && answer.SelectedOptionIds is not { Length: > 0 } && answer.FormValues is null;
            return textOnly && question.AllowFreeText ? null : "Answer this question with its UI.";
        }
        return null;
    }

    private static bool TooLarge(JsonElement? value) =>
        value is { } v && System.Text.Encoding.UTF8.GetByteCount(v.GetRawText()) > UiActionPayload.MaxJsonBytes;

    private static string? ValidateQuestion(QuestionPayload question, JsonElement response)
    {
        var answer = response.Deserialize<QuestionResponse>(OtomoJson.Options)!;
        if (UiProblem(question, answer) is { } uiProblem)
        {
            return uiProblem;
        }
        if (answer.Ui is not null)
        {
            return null;
        }
        var selected = answer.SelectedOptionIds ?? [];
        var options = question.Options ?? [];
        if (selected.Length > 0)
        {
            if (selected.FirstOrDefault(id => options.All(o => o.Id != id)) is { } unknown)
            {
                return $"'{unknown}' is not one of the options.";
            }
            if (!question.MultiSelect && selected.Length > 1)
            {
                return "Choose one option.";
            }
            if (selected.Distinct(StringComparer.Ordinal).Count() != selected.Length)
            {
                return "An option is chosen twice.";
            }
        }
        if (!string.IsNullOrEmpty(answer.Text))
        {
            if (!question.AllowFreeText && options.Length > 0)
            {
                return "This question takes one of its options, not free text.";
            }
            if (answer.Text.Length > MaxTextLength)
            {
                return $"The answer can have at most {MaxTextLength} characters.";
            }
        }
        if (answer.FormValues is { } form)
        {
            if (question.Schema is not { } schema)
            {
                return "This question has no form.";
            }
            var values = JsonSerializer.SerializeToElement(form, OtomoJson.Options);
            var result = JsonSchema.FromText(schema.GetRawText()).Evaluate(values, new EvaluationOptions { OutputFormat = OutputFormat.List });
            if (!result.IsValid)
            {
                var errors = (result.Details ?? []).Where(d => d.Errors is { Count: > 0 })
                    .SelectMany(d => d.Errors!.Select(e => $"{(d.InstanceLocation.ToString() is { Length: > 0 } at ? at : "/")}: {e.Value}"))
                    .Distinct().Take(5);
                return "The form values do not match: " + string.Join("; ", errors);
            }
        }
        var hasAnswer = selected.Length > 0 || !string.IsNullOrWhiteSpace(answer.Text) || answer.FormValues is not null;
        return hasAnswer ? null : question.Schema is not null ? "Fill in the form." : options.Length > 0 ? "Choose an option." : "Write an answer.";
    }
}
