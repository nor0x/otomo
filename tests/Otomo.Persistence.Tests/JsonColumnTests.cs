using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class JsonColumnTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Json_columns_round_trip(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var connectionId = Guid.CreateVersion7();
        var config = new AgentConfig
        {
            Instructions = "Be helpful",
            Variables = new() { ["team"] = "infra" },
            Model = new ModelSelection { Primary = new ModelRef(connectionId, "gpt-x"), Temperature = 0.2 },
            SkillIds = [Guid.CreateVersion7()],
            McpServers = [new McpBinding(Guid.CreateVersion7(), ["search"])],
            Approval = new ApprovalPolicy { Mode = ApprovalMode.Auto, Allow = ["shell:git *"] },
            Limits = new RunLimits { MaxCostUsd = 1.5m },
        };
        var agentId = await InterceptorAndFilterTests.AddAgentAsync(database, config: config);
        var schema = JsonElement.Parse("""{"type":"object","properties":{"q":{"type":"string"}}}""");

        await using (var db = database.CreateContext())
        {
            db.SandboxTemplates.Add(new SandboxTemplate
            {
                Name = "node",
                BaseImage = "otomo-sandbox-full:dev",
                EnvVars = new() { ["NODE_ENV"] = "development" },
                SecretEnvVars = new() { ["GITHUB_TOKEN"] = Guid.CreateVersion7() },
                Repos = [new TemplateRepo("https://example.com/repo.git", "main", "/workspace/repo", null)],
            });
            db.McpServers.Add(new McpServer
            {
                Name = "search",
                Transport = McpTransport.Http,
                ToolCache = [new McpToolInfo("search", "Search the web", schema, null)],
            });
            db.InputRequests.Add(new InputRequest
            {
                AgentId = agentId,
                ThreadId = Guid.CreateVersion7(),
                RunId = Guid.CreateVersion7(),
                Kind = InputRequestKind.Question,
                Payload = JsonElement.Parse("""{"kind":"Question","prompt":"Which one?"}"""),
            });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = database.CreateContext())
        {
            var version = await db.AgentVersions.SingleAsync(v => v.AgentId == agentId, Ct);
            JsonSerializer.Serialize(version.Config, OtomoJson.Options).ShouldBe(JsonSerializer.Serialize(config, OtomoJson.Options));

            var template = await db.SandboxTemplates.SingleAsync(Ct);
            template.EnvVars["NODE_ENV"].ShouldBe("development");
            template.Repos.Single().Branch.ShouldBe("main");

            var mcp = await db.McpServers.SingleAsync(Ct);
            mcp.ToolCache.Single().InputSchema.GetProperty("type").GetString().ShouldBe("object");

            var request = await db.InputRequests.SingleAsync(Ct);
            request.Payload.GetProperty("prompt").GetString().ShouldBe("Which one?");
            request.Response.ShouldBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Changing_a_collection_inside_a_json_column_is_saved(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        await using (var db = database.CreateContext())
        {
            db.ProviderConnections.Add(new ProviderConnection { Name = "local", Kind = ProviderKind.Ollama });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            var connection = await db.ProviderConnections.SingleAsync(Ct);
            connection.ExtraHeaders["X-Test"] = "1";
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            (await db.ProviderConnections.SingleAsync(Ct)).ExtraHeaders["X-Test"].ShouldBe("1");
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Timestamps_can_be_ordered_and_compared(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        await using (var db = database.CreateContext())
        {
            foreach (var minutes in new[] { 30, 10, 20 })
            {
                db.UsageRecords.Add(new UsageRecord { ModelId = $"m{minutes}", CreatedAt = TestKit.TestClock.Start.AddMinutes(minutes) });
            }
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            var cutoff = TestKit.TestClock.Start.AddMinutes(15);
            var ordered = await db.UsageRecords.Where(u => u.CreatedAt > cutoff).OrderBy(u => u.CreatedAt).Select(u => u.ModelId).ToListAsync(Ct);
            ordered.ShouldBe(["m20", "m30"]);
        }
    }
}
