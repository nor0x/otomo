using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>
/// The home data of <c>homeApi</c> 1 (spec 26 §5.3): one model for templates, script blocks and the validator. Each
/// property is a scope; a scope the caller did not ask for is null. Values that otomo does not record are null too
/// (spec 26 §9.1 lists them).
/// </summary>
public sealed record HomeDataDto(
    HomeUserDto? User,
    HomeWorkspaceDto? Workspace,
    DateTimeOffset? Now,
    IReadOnlyList<HomeAgentDto>? Agents,
    HomeInboxDto? Inbox,
    HomeThreadsDto? Threads,
    IReadOnlyList<HomeDelegationDto>? Delegations,
    HomeJobsDto? Jobs,
    HomeArtifactsDto? Artifacts,
    HomeKnowledgeDto? Knowledge,
    IReadOnlyList<HomePromptDto>? Prompts,
    HomeUsageDto? Usage);

/// <summary><c>partOfDay</c> is <c>morning</c>, <c>afternoon</c>, <c>evening</c> or <c>night</c> in <c>timeZone</c>.</summary>
public sealed record HomeUserDto(string Name, string PartOfDay, string Greeting, string Locale, string TimeZone);

public sealed record HomeWorkspaceDto(string Name);

/// <summary>An agent in rail order; <c>group</c> is the room's (spec 23): <c>needsYou</c>, <c>working</c>, <c>around</c> or <c>resting</c>.</summary>
public sealed record HomeAgentDto(
    Guid Id,
    string Slug,
    string Name,
    string Description,
    AgentStatus Status,
    string Group,
    string? Activity,
    DateTimeOffset? ActivitySince,
    DateTimeOffset? LastActiveAt,
    string AvatarSeed,
    int Pending,
    IReadOnlyList<Guid> DelegatingTo,
    bool HasComputer,
    string Screen,
    HomeAgentStatsDto Stats);

/// <summary>Today is the workspace's local day.</summary>
public sealed record HomeAgentStatsDto(int Threads, int RunsToday, long TokensToday, decimal CostToday);

public sealed record HomeInboxDto(int Count, IReadOnlyList<HomeInboxItemDto> Items);

/// <summary><c>kind</c> is <c>approval</c> or <c>question</c>.</summary>
public sealed record HomeInboxItemDto(Guid Id, string Kind, Guid AgentId, string Summary, DateTimeOffset CreatedAt);

public sealed record HomeThreadsDto(IReadOnlyList<HomeThreadDto> Recent);

/// <summary><c>state</c> is <c>running</c>, <c>waiting</c>, <c>idle</c> or <c>failed</c>.</summary>
public sealed record HomeThreadDto(
    Guid Id, string Title, Guid AgentId, IReadOnlyList<Guid> GuestIds, string State, DateTimeOffset UpdatedAt, string? LastMessagePreview);

/// <summary>
/// A delegation is the child run another agent's <c>delegate_to_agent</c> started: <c>id</c> is that run. <c>mode</c>
/// is <c>wait</c> or <c>async</c>; <c>state</c> is <c>queued</c>, <c>running</c>, <c>waiting</c>, <c>succeeded</c>,
/// <c>failed</c> or <c>cancelled</c>.
/// </summary>
public sealed record HomeDelegationDto(
    Guid Id, Guid FromAgentId, Guid ToAgentId, string Mode, string State, string Task, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

public sealed record HomeJobsDto(IReadOnlyList<HomeUpcomingJobDto> Upcoming, IReadOnlyList<HomeJobRunDto> Recent);

public sealed record HomeUpcomingJobDto(Guid Id, string Name, Guid AgentId, DateTimeOffset NextRunAt);

public sealed record HomeJobRunDto(Guid JobId, JobRunStatus State, DateTimeOffset? EndedAt);

public sealed record HomeArtifactsDto(IReadOnlyList<HomeArtifactDto> Pinned, IReadOnlyList<HomeArtifactDto> Recent);

public sealed record HomeArtifactDto(Guid Id, string Title, OutputKind Kind, Guid AgentId, DateTimeOffset UpdatedAt, string? ThumbnailUrl);

public sealed record HomeKnowledgeDto(IReadOnlyList<HomeKnowledgeBaseDto> Bases);

public sealed record HomeKnowledgeBaseDto(Guid Id, string Name, int Documents, long? Entities, DateTimeOffset UpdatedAt, IReadOnlyList<Guid> AgentIds);

public sealed record HomePromptDto(Guid Id, string Name, string Description, Guid? AgentId);

public sealed record HomeUsageDto(HomeUsageTotalsDto Today, HomeUsageTotalsDto Week, IReadOnlyList<HomeAgentUsageDto> ByAgent);

/// <summary>Tokens are input plus output; cost is in <c>currency</c> (otomo records USD).</summary>
public sealed record HomeUsageTotalsDto(long Tokens, decimal Cost, string Currency);

public sealed record HomeAgentUsageDto(Guid AgentId, long Tokens, decimal Cost);
