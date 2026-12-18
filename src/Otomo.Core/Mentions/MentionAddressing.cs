using Otomo.Core.Entries;

namespace Otomo.Core.Mentions;

/// <summary>Why a mention was ignored (spec 23 §5.1, <c>ignoredMentions[].reason</c>).</summary>
public static class MentionIgnoreReasons
{
    public const string NotFound = "not_found";
    public const string Archived = "archived";
    public const string Disabled = "disabled";
    public const string ExternalCli = "external_cli";
    public const string GuestBusy = "guest_busy";
    public const string TooMany = "too_many";
}

/// <summary>What the addressing needs to know about a mentioned agent.</summary>
public sealed record MentionCandidate(Guid AgentId, string Slug, bool Enabled, bool Archived, HarnessKind Harness);

public sealed record IgnoredMention(string Slug, string Reason);

/// <summary>
/// The addressed agents of one message (spec 23 §6.4.3–4): <see cref="Mentions"/> are the valid mentions, <see cref="Guests"/>
/// the addressed agents other than the host in the order they were mentioned.
/// </summary>
public sealed record MentionResolution(
    IReadOnlyList<MentionRef> Mentions,
    IReadOnlyList<IgnoredMention> Ignored,
    IReadOnlyList<Guid> Guests,
    bool AddressesHost)
{
    public static MentionResolution None { get; } = new([], [], [], true);
}

/// <summary>Validity and addressing of parsed mentions (spec 23 §6.4).</summary>
public static class MentionAddressing
{
    /// <summary>At most this many guests per message; further ones are ignored (<c>too_many</c>).</summary>
    public const int MaxGuests = 5;

    /// <param name="mentions">From <see cref="MentionParser.Parse"/>.</param>
    /// <param name="candidates">The agents with the mentioned slugs, keyed by slug.</param>
    /// <param name="hostAgentId">The thread's agent.</param>
    /// <param name="hostHarness">Threads of external CLI agents take no guests.</param>
    /// <param name="guestBusy">True when the agent's guest thread for this host thread has an active run.</param>
    public static MentionResolution Resolve(
        IReadOnlyList<ParsedMention> mentions,
        IReadOnlyDictionary<string, MentionCandidate> candidates,
        Guid hostAgentId,
        HarnessKind hostHarness,
        Func<Guid, bool> guestBusy)
    {
        ArgumentNullException.ThrowIfNull(mentions);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(guestBusy);
        if (mentions.Count == 0)
        {
            return MentionResolution.None;
        }
        var valid = new List<MentionRef>();
        var ignored = new List<IgnoredMention>();
        var guests = new List<Guid>();
        var host = false;
        foreach (var mention in mentions)
        {
            if (!candidates.TryGetValue(mention.Slug, out var agent))
            {
                ignored.Add(new IgnoredMention(mention.Slug, MentionIgnoreReasons.NotFound));
                continue;
            }
            if (agent.AgentId == hostAgentId)
            {
                host = true;
                valid.Add(new MentionRef(agent.AgentId, agent.Slug, mention.Start, mention.Length));
                continue;
            }
            var reason = agent.Archived ? MentionIgnoreReasons.Archived
                : !agent.Enabled ? MentionIgnoreReasons.Disabled
                : hostHarness != HarnessKind.Native || agent.Harness != HarnessKind.Native ? MentionIgnoreReasons.ExternalCli
                : guestBusy(agent.AgentId) ? MentionIgnoreReasons.GuestBusy
                : guests.Count >= MaxGuests ? MentionIgnoreReasons.TooMany
                : null;
            if (reason is not null)
            {
                ignored.Add(new IgnoredMention(mention.Slug, reason));
                continue;
            }
            guests.Add(agent.AgentId);
            valid.Add(new MentionRef(agent.AgentId, agent.Slug, mention.Start, mention.Length));
        }
        return valid.Count == 0
            ? new MentionResolution([], ignored, [], true)
            : new MentionResolution(valid, ignored, guests, host);
    }
}
