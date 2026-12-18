using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Core.Mentions;
using Otomo.Durable;

namespace Otomo.Runtime.Mentions;

/// <summary>What the router hands the mention task of one message (spec 23 §6.4.5).</summary>
/// <param name="HostThreadId">The thread the message was sent to.</param>
/// <param name="HostAgentId">The thread's agent.</param>
/// <param name="MentionEntryId">The message's <c>user.message</c> entry; its seq is read when the task starts.</param>
/// <param name="HostRunId">The deferred host run, when the host was mentioned too.</param>
/// <param name="Guests">The guest agents, in the order they were mentioned.</param>
/// <param name="UserId">The user who sent the message.</param>
public sealed record MentionTaskStart(
    Guid HostThreadId, Guid HostAgentId, Guid MentionEntryId, Guid? HostRunId, IReadOnlyList<Guid> Guests, Guid? UserId);

/// <summary>Starts the mention task (<c>otomo.mention</c>) in the router's commit. Absent on servers without mentions.</summary>
public interface IMentionTaskStarter
{
    /// <summary>Adds the task's start to <paramref name="tx"/> and returns its ID.</summary>
    Guid Start(CommitBuilder tx, MentionTaskStart start);
}

/// <summary>A guest turn the message started; <see cref="GuestThreadId"/> is null until the guest's first turn creates it.</summary>
public sealed record GuestTurnRef(Guid AgentId, Guid? GuestThreadId);

/// <summary>
/// The mention part of a submission's result (spec 23 §5.1), stored with the submission so a repeat of the request returns it
/// too. Only for submissions sent with <c>parseMentions</c>.
/// </summary>
public sealed record SubmissionMentions(
    IReadOnlyList<MentionRef> Mentions,
    IReadOnlyList<IgnoredMention> IgnoredMentions,
    IReadOnlyList<GuestTurnRef> GuestTurns,
    bool HostAddressed)
{
    private const string Key = "mentions";

    public JsonObject ToResult() => new() { [Key] = JsonSerializer.SerializeToNode(this, OtomoJson.Options) };

    public static SubmissionMentions? FromResult(JsonObject? result) =>
        result?[Key]?.Deserialize<SubmissionMentions>(OtomoJson.Options);
}
