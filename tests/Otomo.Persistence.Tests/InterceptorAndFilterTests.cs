using Microsoft.EntityFrameworkCore;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class InterceptorAndFilterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Saving_stamps_workspace_timestamps_and_user(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var workspaceId = await database.AddWorkspaceAsync();
        var userId = Guid.CreateVersion7();

        await using (var db = database.CreateContext(new FixedWorkspaceContext(workspaceId, userId)))
        {
            db.SlashCommands.Add(new SlashCommand { Name = "summarize", PromptTemplate = "Summarize {{input}}" });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = database.CreateContext(new FixedWorkspaceContext(workspaceId)))
        {
            var saved = await db.SlashCommands.SingleAsync(Ct);
            saved.WorkspaceId.ShouldBe(workspaceId);
            saved.CreatedAt.ShouldBe(TestClock.Start);
            saved.UpdatedAt.ShouldBe(TestClock.Start);
            saved.CreatedByUserId.ShouldBe(userId);

            database.Clock.AdvanceMinutes(5);
            saved.Description = "changed";
            await db.SaveChangesAsync(Ct);
            saved.UpdatedAt.ShouldBe(TestClock.Start.AddMinutes(5));
            saved.CreatedAt.ShouldBe(TestClock.Start);
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Queries_only_see_rows_of_the_current_workspace(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var a = await database.AddWorkspaceAsync();
        var b = await database.AddWorkspaceAsync();

        await using (var db = database.CreateContext(new FixedWorkspaceContext(a)))
        {
            db.SlashCommands.Add(new SlashCommand { Name = "in-a" });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext(new FixedWorkspaceContext(b)))
        {
            db.SlashCommands.Add(new SlashCommand { Name = "in-b" });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = database.CreateContext(new FixedWorkspaceContext(a)))
        {
            (await db.SlashCommands.Select(c => c.Name).ToListAsync(Ct)).ShouldBe(["in-a"]);
            (await db.SlashCommands.IgnoreQueryFilters().CountAsync(Ct)).ShouldBe(2);
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Stale_concurrency_stamp_throws(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var job = new Job { Name = "Nightly", PromptTemplate = "Run", AgentId = await AddAgentAsync(database) };
        await using (var db = database.CreateContext())
        {
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
        }

        await using var first = database.CreateContext();
        await using var second = database.CreateContext();
        var copy1 = await first.Jobs.SingleAsync(j => j.Id == job.Id, Ct);
        var copy2 = await second.Jobs.SingleAsync(j => j.Id == job.Id, Ct);

        copy1.Name = "First";
        await first.SaveChangesAsync(Ct);
        copy1.ConcurrencyStamp.ShouldBe(1);

        copy2.Name = "Second";
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
    }

    internal static async Task<Guid> AddAgentAsync(TestDatabase database, string name = "Researcher", AgentConfig? config = null)
    {
        await using var db = database.CreateContext();
        var agent = new Agent { Name = name, Slug = name.ToLowerInvariant() };
        var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = config ?? new AgentConfig() };
        agent.CurrentVersionId = version.Id;
        db.Agents.Add(agent);
        await db.SaveChangesAsync(Ct);
        db.AgentVersions.Add(version);
        await db.SaveChangesAsync(Ct);
        return agent.Id;
    }
}
