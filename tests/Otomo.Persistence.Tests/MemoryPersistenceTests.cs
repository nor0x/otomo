using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Shouldly;

namespace Otomo.Persistence.Tests;

/// <summary>Spec 31 MM-02: memory items and reflections on both providers.</summary>
public sealed class MemoryPersistenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Items_round_trip_provenance_and_embedding(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var agentId = await InterceptorAndFilterTests.AddAgentAsync(database, config: new AgentConfig { Memory = new MemorySettings { Enabled = true } });
        var user = new User { UserName = "ada", DisplayName = "Ada" };
        var at = new DateTimeOffset(2026, 12, 25, 9, 30, 0, TimeSpan.Zero);
        var threadId = Guid.CreateVersion7();
        var runId = Guid.CreateVersion7();
        float[] vector = [0.25f, -1.5f, float.Epsilon, 3.0e7f, 0f];
        var item = new MemoryItem
        {
            AgentId = agentId,
            UserId = user.Id,
            Scope = MemoryScope.User,
            Type = MemoryType.Preference,
            Text = "Prefers answers in German.",
            Status = MemoryStatus.Suggested,
            Source = MemorySource.Capture,
            Trust = MemoryTrust.Stated,
            Pinned = true,
            Provenance = [new MemoryProvenance(threadId, 12, runId, at), new MemoryProvenance(threadId, null, null, at.AddMinutes(5))],
            IdempotencyKey = "capture:" + runId,
            Embedding = vector,
            EmbeddingModel = "conn/text-embedding-3-small",
        };
        await using (var db = database.CreateContext())
        {
            db.Users.Add(user);
            db.MemoryItems.Add(item);
            db.MemoryItems.Add(new MemoryItem { AgentId = agentId, Scope = MemoryScope.Agent, Type = MemoryType.Project, Text = "The repo uses pnpm." });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            var loaded = await db.MemoryItems.SingleAsync(i => i.UserId == user.Id, Ct);
            loaded.Provenance.ShouldBe([new MemoryProvenance(threadId, 12, runId, at), new MemoryProvenance(threadId, null, null, at.AddMinutes(5))]);
            loaded.Embedding.ShouldBe(vector);
            loaded.Type.ShouldBe(MemoryType.Preference);
            loaded.Status.ShouldBe(MemoryStatus.Suggested);
            loaded.Pinned.ShouldBeTrue();
            var agentItem = await db.MemoryItems.SingleAsync(i => i.Scope == MemoryScope.Agent, Ct);
            agentItem.Embedding.ShouldBeNull();
            agentItem.Provenance.ShouldBeEmpty();

            // A changed vector is detected and saved.
            loaded.Embedding![0] = 9f;
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            (await db.MemoryItems.SingleAsync(i => i.Id == item.Id, Ct)).Embedding![0].ShouldBe(9f);
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Idempotency_keys_are_unique_per_agent_and_optional(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var first = await InterceptorAndFilterTests.AddAgentAsync(database, "Ada");
        var second = await InterceptorAndFilterTests.AddAgentAsync(database, "Grace");
        await using (var db = database.CreateContext())
        {
            db.MemoryItems.Add(Item(first, "call-1"));
            db.MemoryItems.Add(Item(second, "call-1"));
            db.MemoryItems.Add(Item(first, null));
            db.MemoryItems.Add(Item(first, null));
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            db.MemoryItems.Add(Item(first, "call-1"));
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        static MemoryItem Item(Guid agentId, string? key) =>
            new() { AgentId = agentId, Scope = MemoryScope.Agent, Type = MemoryType.Fact, Text = "x", IdempotencyKey = key };
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Reflections_round_trip_their_report_and_are_unique_per_occurrence(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var agentId = await InterceptorAndFilterTests.AddAgentAsync(database);
        var watermark = new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero);
        var change = new MemoryReportChange(Guid.CreateVersion7(), "Prefers German.", [Guid.CreateVersion7()]);
        await using (var db = database.CreateContext())
        {
            db.MemoryReflections.Add(new MemoryReflection
            {
                AgentId = agentId,
                OccurrenceKey = "2026-12-25",
                Status = MemoryReflectionStatus.Completed,
                Watermark = watermark,
                Report = new MemoryReflectionReport { Added = [change] },
            });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            var loaded = await db.MemoryReflections.SingleAsync(Ct);
            loaded.Watermark.ShouldBe(watermark);
            var added = loaded.Report.ShouldNotBeNull().Added.ShouldHaveSingleItem();
            added.ItemId.ShouldBe(change.ItemId);
            added.ThreadIds.ShouldBe(change.ThreadIds);
            loaded.Report.Forgotten.ShouldBeEmpty();

            db.MemoryReflections.Add(new MemoryReflection { AgentId = agentId, OccurrenceKey = "2026-12-25", Status = MemoryReflectionStatus.Running });
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Deleting_an_agent_deletes_its_memory(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var agentId = await InterceptorAndFilterTests.AddAgentAsync(database);
        await using (var db = database.CreateContext())
        {
            db.MemoryItems.Add(new MemoryItem { AgentId = agentId, Scope = MemoryScope.Agent, Type = MemoryType.Fact, Text = "x" });
            db.MemoryReflections.Add(new MemoryReflection { AgentId = agentId, OccurrenceKey = "manual-1" });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            await db.AgentVersions.Where(v => v.AgentId == agentId).ExecuteDeleteAsync(Ct);
            await db.Agents.Where(a => a.Id == agentId).ExecuteDeleteAsync(Ct);
            (await db.MemoryItems.CountAsync(Ct)).ShouldBe(0);
            (await db.MemoryReflections.CountAsync(Ct)).ShouldBe(0);
        }
    }
}
