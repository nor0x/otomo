namespace Otomo.Durable;

/// <summary>The runnable rules of spec 07 §6.1, shared by all storages so they behave the same.</summary>
internal static class Scheduling
{
    /// <summary>How long a fresh claim holds the task; the worker then renews with its definition's lease.</summary>
    public static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether the task can be claimed now. Sleeping tasks wake on their timer, on their waits (any signal, or all of them for
    /// children), or when asked to cancel. A sleeping task with an error is backing off after a failed phase: only the timer
    /// (or a cancel) wakes it.
    /// </summary>
    public static bool IsRunnable(TaskRecord task, DateTimeOffset now, IReadOnlyCollection<SignalRecord> unconsumed) => task.Status switch
    {
        DurableTaskStatus.Pending => true,
        DurableTaskStatus.Running => task.LeaseExpiresAt is null || task.LeaseExpiresAt < now,
        DurableTaskStatus.Sleeping => task.CancelRequested
            || (task.WakeAt is { } wake && wake <= now)
            || (task.Error is null && WaitsSatisfied(task.Waits, unconsumed)),
        _ => false,
    };

    public static bool WaitsSatisfied(TaskWaits? waits, IReadOnlyCollection<SignalRecord> unconsumed)
    {
        if (waits is null || waits.Signals.Count == 0)
        {
            return false;
        }
        return waits.All
            ? waits.Signals.All(w => unconsumed.Any(s => Matches(w, s)))
            : waits.Signals.Any(w => unconsumed.Any(s => Matches(w, s)));
    }

    /// <summary>The unconsumed signals that match the task's waits: the phase's <c>WakeSignals</c>.</summary>
    public static IReadOnlyList<SignalRecord> WakeSignals(TaskWaits? waits, IEnumerable<SignalRecord> unconsumed) =>
        waits is null ? [] : [.. unconsumed.Where(s => waits.Signals.Any(w => Matches(w, s))).OrderBy(s => s.CreatedAt)];

    /// <summary>The children a task waits for (<see cref="BuiltinSignals.Child"/> waits).</summary>
    public static IReadOnlyList<Guid> AwaitedChildren(TaskWaits? waits) =>
        waits is null ? [] : [.. waits.Signals.Where(w => w.SignalName == BuiltinSignals.Child && Guid.TryParse(w.Key, out _)).Select(w => Guid.Parse(w.Key))];

    /// <summary>The task as claimed by <paramref name="owner"/>.</summary>
    public static TaskRecord Claim(TaskRecord task, string owner, DateTimeOffset now) => task with
    {
        Status = DurableTaskStatus.Running,
        LeaseOwner = owner,
        LeaseExpiresAt = now + ClaimLease,
        RestartCount = task.Status == DurableTaskStatus.Running ? task.RestartCount + 1 : task.RestartCount,
        PhaseAttempt = task.PhaseAttempt + 1,
        RowVersion = task.RowVersion + 1,
        UpdatedAt = now,
    };

    /// <summary>Applies an <see cref="UpdateTaskOp"/> to the guard's task.</summary>
    public static TaskRecord Apply(TaskRecord task, TaskUpdate update, DateTimeOffset now) => task with
    {
        Status = update.Status,
        Phase = update.Phase,
        State = update.State.DeepClone(),
        KindVersion = update.KindVersion ?? task.KindVersion,
        WakeAt = update.WakeAt,
        Waits = update.Waits,
        Result = update.Result?.DeepClone(),
        Error = update.Error,
        PhaseAttempt = update.PhaseAttempt ?? task.PhaseAttempt,
        LeaseOwner = update.KeepLease ? task.LeaseOwner : null,
        LeaseExpiresAt = update.KeepLease ? task.LeaseExpiresAt : null,
        RowVersion = task.RowVersion + 1,
        UpdatedAt = now,
        CompletedAt = update.Status.IsTerminal() ? now : null,
    };

    /// <summary>Whether a guarded commit may touch its task.</summary>
    public static bool GuardHolds(TaskRecord task, TaskGuard guard) =>
        task.Status == DurableTaskStatus.Running && task.LeaseOwner == guard.Owner && task.RowVersion == guard.RowVersion;

    /// <summary>The result stored on a submission when its task ends.</summary>
    public static System.Text.Json.Nodes.JsonObject SubmissionResult(TaskRecord task) => new()
    {
        ["status"] = task.Status.ToString(),
        ["result"] = task.Result?.DeepClone(),
        ["error"] = task.Error is null ? null : new System.Text.Json.Nodes.JsonObject { ["code"] = task.Error.Code, ["message"] = task.Error.Message },
    };

    public static IEnumerable<TaskRecord> Order(IEnumerable<TaskRecord> tasks) =>
        tasks.OrderBy(t => t.Priority).ThenBy(t => t.CreatedAt).ThenBy(t => t.Id);

    private static bool Matches(SignalWait wait, SignalRecord signal) => wait.SignalName == signal.Name && wait.Key == signal.Key;
}
