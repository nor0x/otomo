using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers.Pipeline;
using Otomo.Runtime;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tasks;

namespace Otomo.ExternalHarness;

/// <summary>
/// The durable <see cref="ExternalMappingContext"/> (spec 08 §6.3): turns adapter calls into entries, tool call rows, the
/// plan doc and run totals. Changes collect in order and go into one commit with <see cref="Apply"/>, together with the
/// output offset the caller sets on the state; <see cref="AfterCommit"/> learns the sequence numbers of new entries.
/// An open assistant entry is appended once per batch with its latest content, or updated in place when an earlier
/// commit appended it.
/// </summary>
public sealed class ExternalRunMapper(ExternalRunState state, AgentThread? thread, TimeProvider time) : ExternalMappingContext
{
    /// <summary>Tool results longer than this are cut (the CLI keeps the full output in its own session).</summary>
    public const int MaxToolResultChars = 64 * 1024;

    /// <summary><c>external.event</c> payloads larger than this keep only their type.</summary>
    public const int MaxEventChars = 16 * 1024;

    public const string ToolPrefix = "cli.";

    private readonly List<Action<CommitBuilder>> _ops = [];
    private readonly List<(OpenExternalEntry Entry, EntryHandle Handle)> _appended = [];
    private readonly List<ToolResultOp> _unresolved = [];
    private readonly List<EntryOp> _sealed = [];
    private EntryOp? _openOp;

    private ExternalRunState State => state;

    public bool Dirty => _ops.Count > 0;

    // ---------- ExternalMappingContext ----------

    public override DateTimeOffset Now => time.GetUtcNow();

    public override void Limit(IReadOnlyList<LimitWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (windows.FirstOrDefault(w => w.State == LimitState.Reached) is { } reached)
        {
            state.LimitResetsAt = reached.ResetsAt ?? state.LimitResetsAt;
        }
        if (state.AccountId is { } accountId && windows.Count > 0)
        {
            _ops.Add(tx => tx.Project(new CliLimitsObserved(accountId, windows)));
        }
    }

    public override void SessionStarted(string sessionId, string? model)
    {
        if (!string.IsNullOrWhiteSpace(model) && state.StepId is null)
        {
            state.Model = model;
        }
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId == state.SessionId)
        {
            return;
        }
        state.SessionId = sessionId;
        var change = new ExternalSessionSaved(state.ThreadId, sessionId);
        _ops.Add(tx => tx.Project(change));
    }

    public override void Text(string messageId, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        var entry = Open(messageId);
        entry.Text = entry.Text.Length == 0 ? text : entry.Text + "\n\n" + text;
    }

    public override void Reasoning(string messageId, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        var entry = Open(messageId);
        entry.Reasoning = string.IsNullOrEmpty(entry.Reasoning) ? text : entry.Reasoning + "\n\n" + text;
    }

    public override void ToolCall(string messageId, string callId, string name, JsonElement arguments)
    {
        if (string.IsNullOrEmpty(callId) || state.ToolCalls.ContainsKey(callId))
        {
            return; // CLIs repeat a call while it runs (Codex item.started/updated/completed)
        }
        var entry = Open(messageId);
        var now = time.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        var toolName = ToolPrefix + (string.IsNullOrWhiteSpace(name) ? "tool" : name);
        var args = arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? JsonSerializer.SerializeToElement(new { }) : arguments.Clone();
        state.ToolCalls[callId] = id;
        entry.ToolCalls.Add(new ToolCallRef(id.ToString(), toolName, args.GetRawText()));
        var stepId = EnsureStep();
        var runId = state.RunId;
        var threadId = state.ThreadId;
        _ops.Add(tx =>
        {
            tx.Project(new ToolCallCreated(id, callId, runId, stepId, toolName, ToolSource.Builtin, args, runId));
            tx.Project(new ToolCallChanged(id, ToolCallStatus.Running, now));
            ThreadEvents.EmitToolCallStatus(tx, threadId, new ToolCallStatusEventData(id, runId, ToolCallStatus.Running));
        });
    }

    public override void ToolResult(string callId, bool isError, IReadOnlyList<CliToolContent> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!state.ToolCalls.TryGetValue(callId, out var id) || !state.CompletedToolCalls.Add(callId))
        {
            return;
        }
        Seal(AssistantMessageState.Complete);
        var now = time.GetUtcNow();
        var result = new ToolResultOp(callId, content);
        if (content.Any(c => c.Image is not null))
        {
            _unresolved.Add(result);
        }
        var status = isError ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
        var runId = state.RunId;
        var threadId = state.ThreadId;
        _ops.Add(tx =>
        {
            var (parts, truncated) = result.Build();
            var payload = new ToolResultPayload(id.ToString(), isError ? ToolResultStatus.Error : ToolResultStatus.Ok, parts, truncated);
            var preview = string.Join('\n', parts.Select(p => p.Text ?? $"[image: {p.File?.FileName}]"));
            preview = preview.Length > 1000 ? preview[..1000] : preview;
            var handle = ThreadEvents.AppendEntry(tx, threadId, EntryTypes.ToolResult, payload, runId, now);
            tx.Project(seqs => new ToolCallChanged(id, status, now, preview, seqs.Of(handle)));
            ThreadEvents.EmitToolCallStatus(tx, threadId, new ToolCallStatusEventData(id, runId, status));
        });
    }

    public override void Plan(IReadOnlyList<CliPlanItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var doc = new PlanDoc([.. items.Select(i => new PlanItem(i.Text, i.Status))], time.GetUtcNow());
        var threadId = state.ThreadId;
        _ops.Add(tx =>
        {
            tx.SetStateDoc(threadId, ThreadDocs.Plan, doc);
            if (thread is not null)
            {
                ThreadEvents.EmitThreadUpdated(tx, thread);
            }
        });
    }

    public override void Error(string code, string message)
    {
        if (message == state.LastError)
        {
            return; // CLIs repeat an error in their final event (Codex error + turn.failed)
        }
        Seal(AssistantMessageState.Complete);
        state.LastError = message;
        code = string.IsNullOrWhiteSpace(code) ? ExternalCliErrors.CliError : code;
        if (code == ExternalCliErrors.CliError && state.LimitResetsAt is not null)
        {
            code = ExternalCliErrors.LimitReached; // the CLI reported the window as rejected before the error
        }
        string? action = null;
        if (code == ExternalCliErrors.LimitReached)
        {
            state.LimitHit = true;
            action = state.AccountId is null ? null : ExternalCliActions.Limits;
        }
        else if (code == ExternalCliErrors.NotSignedIn)
        {
            state.AuthRejected = true;
            action = state.AccountId is null ? ExternalCliActions.SignIn : ExternalCliActions.SignInAccount;
        }
        AppendEntry(EntryTypes.Error, new ErrorPayload(code, message, false, action)
        {
            AccountId = state.AccountId,
            ResetsAt = code == ExternalCliErrors.LimitReached ? state.LimitResetsAt : null,
        });
    }

    public override void Usage(long inputTokens, long outputTokens, long cachedInputTokens, decimal? costUsd)
    {
        state.InputTokens = inputTokens;
        state.OutputTokens = outputTokens;
        state.CachedInputTokens = cachedInputTokens;
        if (costUsd is { } usd)
        {
            state.CostMicroUsd = UsageCost.ToMicroUsd(usd);
            state.CostReported = true;
        }
        state.UsageReported = true;
    }

    public override void Completed(bool success, string? errorMessage)
    {
        state.TurnCompleted = true;
        if (!success && state.Outcome is null)
        {
            var code = state.LimitHit ? ExternalCliErrors.LimitReached : state.AuthRejected ? ExternalCliErrors.NotSignedIn : ExternalCliErrors.CliError;
            state.Outcome = new RunOutcome(RunStatus.Failed, code, errorMessage ?? state.LastError ?? "The CLI reported an error.");
        }
    }

    public override void Unmapped(string source, JsonElement evt)
    {
        if (evt.ValueKind == JsonValueKind.Object && evt.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() == CliEvent.Text && (!evt.TryGetProperty("line", out var line) || string.IsNullOrWhiteSpace(line.GetString())))
        {
            return; // blank lines
        }
        var raw = evt.GetRawText();
        var value = raw.Length <= MaxEventChars
            ? evt.Clone()
            : JsonSerializer.SerializeToElement(new { type = evt.ValueKind == JsonValueKind.Object && evt.TryGetProperty("type", out var t) ? t.ToString() : "", truncated = true, size = raw.Length });
        AppendEntry(EntryTypes.ExternalEvent, new ExternalEventPayload(source, value));
    }

    // ---------- the open entry ----------

    /// <summary>Seals the open assistant entry with <paramref name="final"/> (Complete at a turn's end, Aborted on cancel).</summary>
    public void Seal(AssistantMessageState final)
    {
        if (state.Open is null)
        {
            return;
        }
        var op = Touch(state.Open, isNew: false);
        op.Seal = true;
        op.State = final;
        if (final == AssistantMessageState.Complete)
        {
            _sealed.Add(op);
        }
        state.Open = null;
        _openOp = null;
    }

    private OpenExternalEntry Open(string messageId)
    {
        if (state.Open is { } open && open.MessageId == messageId)
        {
            Touch(open, isNew: false);
            return open;
        }
        Seal(AssistantMessageState.Complete);
        var now = time.GetUtcNow();
        var entry = new OpenExternalEntry { MessageId = messageId, CreatedAt = now };
        state.Open = entry;
        Touch(entry, isNew: true);
        return entry;
    }

    /// <summary>The op that writes <paramref name="entry"/> in this batch, added at its first change.</summary>
    private EntryOp Touch(OpenExternalEntry entry, bool isNew)
    {
        if (_openOp is { } existing && existing.Entry == entry)
        {
            return existing;
        }
        var stepStart = EnsureStepStart();
        var op = new EntryOp(this, entry, isNew, stepStart);
        _openOp = op;
        _ops.Add(op.Apply);
        return op;
    }

    private Guid EnsureStep() => state.StepId ?? throw new InvalidOperationException("A tool call opens its message first.");

    /// <summary>The run's step starts with its first assistant entry; returns its ID when this batch starts it.</summary>
    private Guid? EnsureStepStart()
    {
        if (state.StepId is not null)
        {
            return null;
        }
        state.StepId = Guid.CreateVersion7(time.GetUtcNow());
        return state.StepId;
    }

    private void AppendEntry<T>(string type, T payload)
    {
        var now = time.GetUtcNow();
        var runId = state.RunId;
        var threadId = state.ThreadId;
        _ops.Add(tx => ThreadEvents.AppendEntry(tx, threadId, type, payload, runId, now));
    }

    private AssistantMessagePayload Payload(OpenExternalEntry entry, AssistantMessageState messageState) =>
        new(entry.Text, entry.Reasoning, [.. entry.ToolCalls], messageState, new ModelRef(Guid.Empty, state.ModelId), state.StepId ?? Guid.Empty);

    // ---------- commit ----------

    /// <summary>
    /// Stores the images of the collected tool results with <paramref name="store"/> (call ID, index in the result, image);
    /// call before <see cref="Apply"/>. An image it returns null for stays its text placeholder.
    /// </summary>
    public async Task StoreToolImagesAsync(Func<string, int, CliImage, CancellationToken, Task<FileRef?>> store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        foreach (var result in _unresolved)
        {
            var stored = 0;
            for (var i = 0; i < result.Content.Count && stored < CliToolImages.MaxPerResult; i++)
            {
                if (result.Content[i].Image is { } image && await store(result.CallId, i, image, ct) is { } file)
                {
                    result.Files[i] = file;
                    stored++;
                }
            }
        }
        _unresolved.Clear();
    }

    /// <summary>
    /// Copies the workspace images of the messages completed in this batch with <paramref name="store"/> (the CLI's message
    /// ID, the text); call before <see cref="Apply"/>, because a sealed entry does not change.
    /// </summary>
    public async Task StoreMessageImagesAsync(Func<string, string, CancellationToken, Task<MessageImage[]>> store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        foreach (var op in _sealed)
        {
            op.Images = await store(op.Entry.MessageId, op.Entry.Text, ct);
        }
        _sealed.Clear();
    }

    /// <summary>Adds the collected changes to <paramref name="tx"/>, in the order they happened.</summary>
    public void Apply(CommitBuilder tx)
    {
        ArgumentNullException.ThrowIfNull(tx);
        foreach (var op in _ops)
        {
            op(tx);
        }
        _ops.Clear();
        _openOp = null;
    }

    /// <summary>After the commit: new open entries learn their sequence numbers.</summary>
    public void AfterCommit()
    {
        foreach (var (entry, handle) in _appended)
        {
            entry.Seq = handle.Seq();
        }
        _appended.Clear();
    }

    /// <summary>A tool result waiting for its images to be stored.</summary>
    private sealed class ToolResultOp(string callId, IReadOnlyList<CliToolContent> content)
    {
        public string CallId => callId;
        public IReadOnlyList<CliToolContent> Content => content;

        /// <summary>The stored images by their index in <see cref="Content"/>.</summary>
        public Dictionary<int, FileRef> Files { get; } = [];

        /// <summary>Stored images as image content, everything between them as one text, cut at <see cref="MaxToolResultChars"/> in all.</summary>
        public (ToolContent[] Content, bool IsTruncated) Build()
        {
            var parts = new List<ToolContent>();
            var texts = new List<string>();
            var left = MaxToolResultChars;
            var truncated = false;
            void Flush()
            {
                var text = string.Join('\n', texts);
                texts.Clear();
                if (text.Length > left)
                {
                    text = text[..left];
                    truncated = true;
                }
                left -= text.Length;
                if (text.Length > 0)
                {
                    parts.Add(ToolContent.FromText(text));
                }
            }
            for (var i = 0; i < content.Count; i++)
            {
                if (Files.TryGetValue(i, out var file))
                {
                    Flush();
                    parts.Add(ToolContent.FromImage(file));
                }
                else
                {
                    texts.Add(content[i].Text);
                }
            }
            Flush();
            return ([.. parts.DefaultIfEmpty(ToolContent.FromText(""))], truncated);
        }
    }

    private sealed class EntryOp(ExternalRunMapper mapper, OpenExternalEntry entry, bool isNew, Guid? stepStart)
    {
        public OpenExternalEntry Entry => entry;
        public bool Seal { get; set; }
        public AssistantMessageState State { get; set; } = AssistantMessageState.Complete;
        public MessageImage[] Images { get; set; } = [];

        public void Apply(CommitBuilder tx)
        {
            var s = mapper.State;
            var payload = mapper.Payload(entry, Seal ? State : AssistantMessageState.Streaming) with { Images = Images };
            var node = EntryJson.ToNode(payload);
            var entryState = Seal ? EntryState.Sealed : EntryState.Streaming;
            if (isNew)
            {
                var handle = tx.AppendEntry(s.ThreadId, EntryTypes.AssistantMessage, node, s.RunId, streaming: !Seal);
                // The commit names the entry; the state (serialized after this) keeps that ID for a rerun.
                entry.EntryId = handle.EntryId;
                tx.Project(new ThreadActivity(s.ThreadId, entry.CreatedAt));
                ThreadEvents.EmitEntryAppended(tx, s.ThreadId, handle, EntryTypes.AssistantMessage, node, s.RunId, entryState, entry.CreatedAt);
                if (stepStart is { } stepId)
                {
                    var model = new ModelRef(Guid.Empty, s.ModelId);
                    var runId = s.RunId;
                    var at = entry.CreatedAt;
                    tx.Project(seqs => new RunStepStarted(stepId, runId, 0, model, at, seqs.Of(handle)));
                }
                if (!Seal)
                {
                    mapper._appended.Add((entry, handle));
                }
                return;
            }
            var seq = entry.Seq ?? throw new InvalidOperationException("The open entry's sequence number is not known.");
            tx.UpdateStreamingEntry(s.ThreadId, seq, node, Seal);
            ThreadEvents.EmitEntryUpdated(tx, s.ThreadId, new EntryDto(entry.EntryId, seq, EntryTypes.AssistantMessage, entryState, s.RunId, entry.CreatedAt, EntryDto.ToElement(node)));
        }
    }
}
