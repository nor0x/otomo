using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Agents;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 23 AF-09: <c>GET /api/agents/{id}/profile</c>.</summary>
public sealed class AgentProfileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string SecretName = "PROFILE_SECRET_NAME_42";
    private const string McpUrl = "https://mcp.profile-test.example/hidden-path";

    public static TheoryData<DatabaseProvider> Providers => TestDatabase.Providers;

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Every_block_is_filled_from_the_workspace(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await using var app = database.Provider == DatabaseProvider.Sqlite
            ? new OtomoAppFactory()
            : new OtomoAppFactory(new Dictionary<string, string?>
            {
                ["Otomo:Database:Provider"] = "Postgres",
                ["Otomo:Database:ConnectionString"] = database.ConnectionString,
                ["Otomo:Knowledge:Backend"] = "Sqlite",
            });
        var client = await app.AuthenticatedClientAsync();
        // Whole seconds: PostgreSQL keeps microseconds, not ticks.
        var now = app.Clock.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        var seeded = await SeedAsync(app, now);

        var response = await client.GetAsync($"/api/agents/{seeded.Ada}/profile", Ct);
        var json = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, json);
        var profile = JsonSerializer.Deserialize<AgentProfileDto>(json, OtomoJson.Options)!;

        profile.Agent.Id.ShouldBe(seeded.Ada);
        profile.Agent.Name.ShouldBe("Ada");
        profile.Harness.ShouldBe(HarnessKind.Native);
        profile.Model.ShouldBe(new ProfileModelDto("Profile connection", "m1", "Model One"));

        profile.Knows.KnowledgeBases.ShouldBe([new ProfileKnowledgeBaseDto(seeded.KnowledgeBase, "Market notes", 412, KnowledgeBaseStatus.Ready)]);
        profile.Knows.AutoRetrieve.ShouldBeTrue();
        profile.Knows.AllowWrite.ShouldBeFalse();

        profile.Can.Skills.ShouldBe([new ProfileSkillDto(seeded.Skill, "profile-pdf", "Reads and writes PDF files")]);
        profile.Can.McpServers.ShouldBe([new ProfileMcpServerDto(seeded.McpServer, "github", 2)]);
        profile.Can.ToolGroups.Select(g => (g.Group, g.Enabled)).ShouldBe([
            ("files", true), ("shell", true), ("web", true), ("browser", true), ("knowledge", true), ("output", true), ("agents", true),
        ]);

        profile.Makes.OutputType.ShouldBe(new ProfileOutputTypeDto(seeded.OutputType, "Market report", OutputKind.Markdown));
        profile.Makes.ArtifactCount.ShouldBe(4);
        profile.Makes.RecentArtifacts.Count.ShouldBe(3);
        profile.Makes.RecentArtifacts.ShouldAllBe(a => a.AgentId == seeded.Ada && !a.Archived);

        profile.Routines.ShouldBe([new ProfileRoutineDto(seeded.Job, "Morning briefing", true, now.AddHours(9), JobRunStatus.Succeeded)]);

        profile.WorksWith.ColleaguesEnabled.ShouldBeTrue();
        profile.WorksWith.Delegation.Enabled.ShouldBeTrue();
        profile.WorksWith.Delegation.AllowedAgentIds.ShouldBe([seeded.Researcher]);
        // Both directions within 30 days: Ada → Researcher twice, Mia → Ada once, Ada mentioned Mia once; Old is too old.
        profile.WorksWith.Recent.Select(c => (c.Name, c.Slug, c.Mentions, c.Delegations)).ShouldBe([
            ("Mia", "mia", 1, 1), ("Researcher", "researcher", 0, 2),
        ]);
        profile.WorksWith.Recent.ShouldAllBe(c => !string.IsNullOrEmpty(c.AvatarSeed));

        profile.Computer.Sandbox.ShouldNotBeNull();
        profile.Computer.Sandbox.Status.ShouldBe(SandboxStatus.Running);
        profile.Computer.Sandbox.TemplateName.ShouldBe(seeded.TemplateName);
        profile.Computer.BrowserMode.ShouldBe(BrowserMode.Headless);

        // Ada ran twice in the last 7 days (a delegation to Researcher, one from Mia); 9,000 µ$ of usage is older.
        profile.Stats.Threads.ShouldBe(2);
        profile.Stats.Runs7d.ShouldBe(2);
        profile.Stats.Cost7d.ShouldBe(0.0015m);

        // Names and counts only: no secret names, no MCP server URLs.
        json.ShouldNotContain(SecretName);
        json.ShouldNotContain("profile-test.example");

        // The other agents see the same delegations from their side.
        var researcher = await GetAsync(client, seeded.Researcher);
        researcher.WorksWith.Recent.Select(c => (c.Name, c.Delegations)).ShouldBe([("Ada", 2)]);
        researcher.Computer.Sandbox.ShouldBeNull();
        researcher.Stats.Cost7d.ShouldBeNull();
    }

    [Fact]
    public async Task A_plain_agent_has_empty_blocks_and_an_unknown_agent_is_not_found()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        Guid plain;
        await using (var db = app.CreateDbContext())
        {
            plain = AddAgent(db, "Plain", "plain", new AgentConfig { Tools = new ToolSettings { EnabledBuiltins = [] } });
            await db.SaveChangesAsync(Ct);
        }

        var profile = await GetAsync(client, plain);
        profile.Knows.KnowledgeBases.ShouldBeEmpty();
        profile.Can.Skills.ShouldBeEmpty();
        profile.Can.McpServers.ShouldBeEmpty();
        profile.Can.ToolGroups.ShouldAllBe(g => !g.Enabled);
        profile.Makes.OutputType.ShouldBeNull();
        profile.Makes.RecentArtifacts.ShouldBeEmpty();
        profile.Routines.ShouldBeEmpty();
        profile.WorksWith.Recent.ShouldBeEmpty();
        profile.Computer.Sandbox.ShouldBeNull();
        profile.Stats.ShouldBe(new ProfileStatsDto(0, 0, null));

        await (await client.GetAsync($"/api/agents/{Guid.CreateVersion7()}/profile", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "agent_not_found");
    }

    [Fact]
    public async Task The_agent_list_says_what_each_agent_uses()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        var seeded = await SeedAsync(app, app.Clock.GetUtcNow());

        var response = await client.GetAsync("/api/agents", Ct);
        var json = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, json);
        var page = JsonSerializer.Deserialize<Api.CursorPage<Endpoints.AgentSummaryDto>>(json, OtomoJson.Options)!;

        var ada = page.Items.Single(a => a.Id == seeded.Ada).Uses!;
        ada.SkillIds.ShouldBe([seeded.Skill]);
        ada.KnowledgeBaseIds.ShouldBe([seeded.KnowledgeBase]);
        ada.McpServerIds.ShouldBe([seeded.McpServer]);
        ada.OutputTypeId.ShouldBe(seeded.OutputType);
        // No template configured: the workspace default.
        ada.SandboxTemplateId.ShouldBe(WellKnownIds.DefaultSandboxTemplate);
        var researcher = page.Items.Single(a => a.Id == seeded.Researcher).Uses!;
        researcher.ShouldBe(new Endpoints.AgentUsesDto([], [], [], null, null), new UsesComparer());
        json.ShouldNotContain(SecretName);
    }

    private sealed class UsesComparer : IEqualityComparer<Endpoints.AgentUsesDto>
    {
        public bool Equals(Endpoints.AgentUsesDto? x, Endpoints.AgentUsesDto? y) =>
            x is not null && y is not null && x.SkillIds.SequenceEqual(y.SkillIds) && x.KnowledgeBaseIds.SequenceEqual(y.KnowledgeBaseIds)
            && x.McpServerIds.SequenceEqual(y.McpServerIds) && x.OutputTypeId == y.OutputTypeId && x.SandboxTemplateId == y.SandboxTemplateId;

        public int GetHashCode(Endpoints.AgentUsesDto obj) => 0;
    }

    private sealed record Seeded(
        Guid Ada, Guid Researcher, Guid KnowledgeBase, Guid Skill, Guid McpServer, Guid OutputType, Guid Job, string TemplateName);

    private static async Task<Seeded> SeedAsync(OtomoAppFactory app, DateTimeOffset now)
    {
        await using var db = app.CreateDbContext();
        var connection = new ProviderConnection { Name = "Profile connection", Kind = ProviderKind.Fake };
        db.ProviderConnections.Add(connection);
        db.ModelInfos.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "m1", DisplayName = "Model One", Source = ModelInfoSource.Manual });
        var secret = new Secret { Name = SecretName, Kind = SecretKind.Token, CipherText = [1, 2, 3], Hint = "…42" };
        db.Secrets.Add(secret);
        var kb = new KnowledgeBase { Name = "Market notes", DocumentCount = 412, Status = KnowledgeBaseStatus.Ready };
        var skill = new Skill { Name = "profile-pdf", Description = "Reads and writes PDF files", SkillMd = "# profile-pdf" };
        var mcp = new McpServer
        {
            Name = "github",
            Transport = McpTransport.Http,
            Url = McpUrl,
            SecretHeaders = new() { ["Authorization"] = secret.Id },
            ToolCache = [Tool("search"), Tool("issues"), Tool("pulls")],
        };
        var output = new OutputType { Name = "Market report", Kind = OutputKind.Markdown };
        db.AddRange(kb, skill, mcp, output);
        var template = await db.SandboxTemplates.SingleAsync(t => t.Id == WellKnownIds.DefaultSandboxTemplate, Ct);

        var researcher = AddAgent(db, "Researcher", "researcher", new AgentConfig());
        var mia = AddAgent(db, "Mia", "mia", new AgentConfig());
        var old = AddAgent(db, "Old", "old", new AgentConfig());
        var ada = AddAgent(db, "Ada", "ada", new AgentConfig
        {
            Model = new ModelSelection { Primary = new ModelRef(connection.Id, "m1") },
            SkillIds = [skill.Id],
            McpServers = [new McpBinding(mcp.Id, ["search", "pulls"])],
            Knowledge = new KnowledgeSettings { KnowledgeBaseIds = [kb.Id], AutoRetrieve = true },
            OutputTypeId = output.Id,
            Sandbox = new SandboxSettings { Enabled = true },
            Browser = new BrowserSettings { Mode = BrowserMode.Headless },
            Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet, .. BuiltinToolNames.SandboxSet] },
            Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = [researcher] },
        });
        db.Sandboxes.Add(new Otomo.Core.Entities.Sandbox { AgentId = ada, TemplateId = template.Id, Status = SandboxStatus.Running, VolumeName = "v" });

        for (var i = 0; i < 4; i++)
        {
            db.Artifacts.Add(new Artifact { AgentId = ada, Kind = OutputKind.Markdown, Title = $"Report {i}" });
        }
        db.Artifacts.Add(new Artifact { AgentId = ada, Kind = OutputKind.Markdown, Title = "Archived", ArchivedAt = now });
        db.Artifacts.Add(new Artifact { AgentId = mia, Kind = OutputKind.Markdown, Title = "Mia's" });

        var job = new Job { AgentId = ada, Name = "Morning briefing", PromptTemplate = "Brief me", Enabled = true };
        db.Jobs.AddRange(job, new Job { AgentId = ada, Name = "Gone", PromptTemplate = "x", ArchivedAt = now });
        db.JobTriggers.AddRange(
            new JobTrigger { JobId = job.Id, Kind = JobTriggerKind.Cron, CronExpression = "0 7 * * 1-5", Enabled = true, NextFireAt = now.AddHours(9) },
            new JobTrigger { JobId = job.Id, Kind = JobTriggerKind.Cron, CronExpression = "0 7 * * 6", Enabled = false, NextFireAt = now.AddHours(1) });
        db.JobRuns.AddRange(
            new JobRun { JobId = job.Id, OccurrenceKey = "a", Status = JobRunStatus.Failed, CreatedAt = now.AddDays(-2) },
            new JobRun { JobId = job.Id, OccurrenceKey = "b", Status = JobRunStatus.Succeeded, CreatedAt = now.AddDays(-1) });

        var adaThread = new AgentThread { AgentId = ada, Title = "Chat" };
        db.Threads.AddRange(adaThread, new AgentThread { AgentId = ada, Title = "Second" }, new AgentThread { AgentId = ada, Title = "Gone", ArchivedAt = now });
        // Ada delegates to Researcher twice (once 10 days ago), Mia delegates to Ada once, Ada delegated to Old 40 days ago.
        Delegate(db, ada, researcher, adaThread.Id, now.AddDays(-1));
        Delegate(db, ada, researcher, adaThread.Id, now.AddDays(-10));
        Delegate(db, mia, ada, adaThread.Id, now.AddDays(-2));
        Delegate(db, ada, old, adaThread.Id, now.AddDays(-40));
        // Ada's chat mentioned Mia once (a guest run in Mia's guest thread for it), and Old 40 days ago.
        Mention(db, adaThread.Id, mia, now.AddDays(-3));
        Mention(db, adaThread.Id, old, now.AddDays(-40));

        db.UsageRecords.AddRange(
            new UsageRecord { AgentId = ada, ConnectionId = connection.Id, ModelId = "m1", CostMicroUsd = 1_000, CreatedAt = now.AddDays(-1) },
            new UsageRecord { AgentId = ada, ConnectionId = connection.Id, ModelId = "m1", CostMicroUsd = 500, CreatedAt = now.AddDays(-3) },
            new UsageRecord { AgentId = ada, ConnectionId = connection.Id, ModelId = "m1", CostMicroUsd = 9_000, CreatedAt = now.AddDays(-8) });
        await db.SaveChangesAsync(Ct);
        return new Seeded(ada, researcher, kb.Id, skill.Id, mcp.Id, output.Id, job.Id, template.Name);
    }

    private static Guid AddAgent(OtomoDbContext db, string name, string slug, AgentConfig config)
    {
        var agent = new Agent { Name = name, Slug = slug };
        var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = config };
        agent.CurrentVersionId = version.Id;
        db.Agents.Add(agent);
        db.AgentVersions.Add(version);
        return agent.Id;
    }

    private static void Mention(OtomoDbContext db, Guid hostThreadId, Guid guest, DateTimeOffset at)
    {
        var guestThread = new AgentThread { AgentId = guest, Title = "With Ada: Chat", Origin = ThreadOrigin.Mention, ParentThreadId = hostThreadId };
        db.Threads.Add(guestThread);
        db.Runs.Add(new Run { AgentId = guest, ThreadId = guestThread.Id, Origin = RunOrigin.Mention, Status = RunStatus.Completed, CreatedAt = at });
    }

    private static void Delegate(OtomoDbContext db, Guid from, Guid to, Guid threadId, DateTimeOffset at)
    {
        var parent = new Run { AgentId = from, ThreadId = threadId, Status = RunStatus.Completed, CreatedAt = at };
        var child = new Run { AgentId = to, ThreadId = threadId, Origin = RunOrigin.Delegation, ParentRunId = parent.Id, Status = RunStatus.Completed, CreatedAt = at };
        db.Runs.AddRange(parent, child);
    }

    private static McpToolInfo Tool(string name) => new(name, null, JsonElement.Parse("{}"), null);

    private static async Task<AgentProfileDto> GetAsync(HttpClient client, Guid id)
    {
        var response = await client.GetAsync($"/api/agents/{id}/profile", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AgentProfileDto>(OtomoJson.Options, Ct))!;
    }
}
