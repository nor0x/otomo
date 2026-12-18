using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Runtime.Projections;

namespace Otomo.Runtime;

/// <summary>
/// Appends entries together with what announces them: <c>LastEntryAt</c> (projection) and <c>entry.appended</c> with the
/// sequence number the commit assigns (spec 03 §5.7). Everything lands in one commit.
/// </summary>
public static class ThreadEvents
{
    public static EntryHandle AppendEntry<T>(CommitBuilder tx, Guid threadId, string type, T payload, Guid? runId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var node = EntryJson.ToNode(payload);
        var handle = tx.AppendEntry(threadId, type, node, runId);
        tx.Project(new ThreadActivity(threadId, now));
        EmitEntryAppended(tx, threadId, handle, type, node, runId, EntryState.Sealed, now);
        return handle;
    }

    /// <summary><c>entry.appended</c> for an entry appended earlier in the same commit.</summary>
    public static void EmitEntryAppended(
        CommitBuilder tx, Guid threadId, EntryHandle entry, string type, System.Text.Json.Nodes.JsonNode payload, Guid? runId, EntryState state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var element = EntryDto.ToElement(payload);
        tx.Emit(RuntimeTopics.Thread(threadId), RuntimeEvents.EntryAppended, seqs =>
        {
            var seq = seqs.Of(entry);
            return new EntryEventData(threadId, seq, new EntryDto(entry.EntryId, seq, type, state, runId, now, element));
        });
    }

    /// <summary><c>entry.updated</c>: a streaming entry got its final payload.</summary>
    public static void EmitEntryUpdated(CommitBuilder tx, Guid threadId, EntryDto entry)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(entry);
        tx.Emit(RuntimeTopics.Thread(threadId), RuntimeEvents.EntryUpdated, new EntryEventData(threadId, entry.Seq, entry));
    }

    /// <summary><c>thread.updated</c> to the workspace and the agent's topic.</summary>
    public static void EmitThreadUpdated(CommitBuilder tx, AgentThread thread, string? title = null, DateTimeOffset? lastEntryAt = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(thread);
        var data = new ThreadUpdatedEventData(thread.Id, thread.AgentId, title ?? thread.Title, lastEntryAt ?? thread.LastEntryAt, thread.ArchivedAt is not null);
        tx.Emit(RuntimeTopics.Workspace, RuntimeEvents.ThreadUpdated, data);
        tx.Emit(RuntimeTopics.Agent(thread.AgentId), RuntimeEvents.ThreadUpdated, data);
    }

    public static void EmitRunStatus(CommitBuilder tx, RunStatusEventData data)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(data);
        tx.Emit(RuntimeTopics.Thread(data.ThreadId), RuntimeEvents.RunStatus, data);
        tx.Emit(RuntimeTopics.Run(data.RunId), RuntimeEvents.RunStatus, data);
        tx.Emit(RuntimeTopics.Workspace, RuntimeEvents.RunStatus, data);
    }

    public static void EmitToolCallStatus(CommitBuilder tx, Guid threadId, ToolCallStatusEventData data)
    {
        ArgumentNullException.ThrowIfNull(tx);
        tx.Emit(RuntimeTopics.Thread(threadId), RuntimeEvents.ToolCallStatus, data);
        // The guest turn card of a host thread follows a guest run on its run topic (spec 23 §7.6).
        tx.Emit(RuntimeTopics.Run(data.RunId), RuntimeEvents.ToolCallStatus, data);
    }
}
