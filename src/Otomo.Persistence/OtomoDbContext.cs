using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable.EntityFrameworkCore;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence;

/// <summary>
/// The relational store (spec 02 §5.1). Every <see cref="WorkspaceEntity"/> is filtered to
/// <see cref="CurrentWorkspaceId"/>; only scheduler, reaper and retention code may use <c>IgnoreQueryFilters()</c>.
/// </summary>
public sealed class OtomoDbContext(DbContextOptions<OtomoDbContext> options, IWorkspaceContext workspace)
    : IdentityDbContext<User, IdentityRole<Guid>, Guid>(options)
{
    public IWorkspaceContext Workspace { get; } = workspace;

    /// <summary>Read by the global query filters; evaluated per context instance.</summary>
    public Guid CurrentWorkspaceId => Workspace.WorkspaceId;

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceMember> WorkspaceMembers => Set<WorkspaceMember>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentVersion> AgentVersions => Set<AgentVersion>();
    public DbSet<AgentRuntimeState> AgentRuntimeStates => Set<AgentRuntimeState>();
    public DbSet<AgentThread> Threads => Set<AgentThread>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<ThreadGuest> ThreadGuests => Set<ThreadGuest>();
    public DbSet<RunStep> RunSteps => Set<RunStep>();
    public DbSet<ToolCall> ToolCalls => Set<ToolCall>();
    public DbSet<InputRequest> InputRequests => Set<InputRequest>();
    public DbSet<FileObject> Files => Set<FileObject>();
    public DbSet<Artifact> Artifacts => Set<Artifact>();
    public DbSet<ArtifactVersion> ArtifactVersions => Set<ArtifactVersion>();
    public DbSet<Sandbox> Sandboxes => Set<Sandbox>();
    public DbSet<SandboxTemplate> SandboxTemplates => Set<SandboxTemplate>();
    public DbSet<ProviderConnection> ProviderConnections => Set<ProviderConnection>();
    public DbSet<ModelInfo> ModelInfos => Set<ModelInfo>();
    public DbSet<Secret> Secrets => Set<Secret>();
    public DbSet<CliAccount> CliAccounts => Set<CliAccount>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<McpServer> McpServers => Set<McpServer>();
    public DbSet<KnowledgeBase> KnowledgeBases => Set<KnowledgeBase>();
    public DbSet<KnowledgeDocument> KnowledgeDocuments => Set<KnowledgeDocument>();
    public DbSet<OutputType> OutputTypes => Set<OutputType>();
    public DbSet<MemoryItem> MemoryItems => Set<MemoryItem>();
    public DbSet<MemoryReflection> MemoryReflections => Set<MemoryReflection>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobTrigger> JobTriggers => Set<JobTrigger>();
    public DbSet<JobRun> JobRuns => Set<JobRun>();
    public DbSet<SlashCommand> SlashCommands => Set<SlashCommand>();
    public DbSet<HomePack> HomePacks => Set<HomePack>();
    public DbSet<HomePackVersion> HomePackVersions => Set<HomePackVersion>();
    public DbSet<HomeBlockStorage> HomeBlockStorage => Set<HomeBlockStorage>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<UsageRecord> UsageRecords => Set<UsageRecord>();
    public DbSet<LogEvent> LogEvents => Set<LogEvent>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<JsonElement>().HaveConversion<JsonElementConverter, JsonElementComparer>();
        if (Database.IsSqlite())
        {
            configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
        }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        IdentityTables.Configure(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(OtomoDbContext).Assembly);
        builder.ApplyDurableModel(Database.IsNpgsql() ? "jsonb" : null); // the durable_* tables (spec 07 §4)
        ModelConventions.ApplyEnumsAsStrings(builder);
        ModelConventions.ApplyJsonColumnTypes(builder, Database.IsNpgsql());
        ModelConventions.ApplyWorkspaceFilters(builder, this);
    }
}
