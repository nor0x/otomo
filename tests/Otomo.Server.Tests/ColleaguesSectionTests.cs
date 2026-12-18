using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 23 AF-14: the colleagues section lists up to 30 mentionable agents, ordered by slug.</summary>
public sealed class ColleaguesSectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Section(string systemPrompt)
    {
        var start = systemPrompt.IndexOf("# Colleagues", StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }
        var end = systemPrompt.IndexOf("\n# ", start + 1, StringComparison.Ordinal);
        return end < 0 ? systemPrompt[start..] : systemPrompt[start..end];
    }

    private static async Task<string> SystemPromptAsync(HttpClient client, AgentScripts scripts, Guid agentId, string key)
    {
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "who is there?")).RunId, RunStatus.Completed);
        return scripts.Calls[key].OrderBy(c => c.Messages.Count).Last().Messages[0].Text;
    }

    [Fact]
    public async Task Up_to_30_mentionable_agents_by_slug_and_none_when_alone_or_switched_off()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var host = await AgentScripts.CreateAgentAsync(client, "host", "Host");

        // Alone in the workspace: no section.
        Section(await SystemPromptAsync(client, scripts, host.Id, "host")).ShouldBe("");

        await using (var db = app.CreateDbContext())
        {
            for (var i = 31; i >= 0; i--)
            {
                Add(db, $"Agent {i:D2}", $"a-{i:D2}", $"Does task {i}.");
            }
            Add(db, "Off", "a-0-off").Enabled = false;
            Add(db, "Gone", "a-0-gone").ArchivedAt = DateTimeOffset.UtcNow;
            Add(db, "External", "a-0-ext").HarnessKind = HarnessKind.ExternalCli;
            await db.SaveChangesAsync(Ct);
        }
        scripts.Calls.Clear();
        var section = Section(await SystemPromptAsync(client, scripts, host.Id, "host"));
        var lines = section.Split('\n').Where(l => l.StartsWith("- @", StringComparison.Ordinal)).ToList();
        lines.Count.ShouldBe(30);
        lines[0].ShouldBe("- @a-00 — Agent 00: Does task 0.");
        lines[^1].ShouldBe("- @a-29 — Agent 29: Does task 29.");
        section.ShouldNotContain("@host");
        section.ShouldNotContain("a-0-");
        section.ShouldContain("You cannot contact them yourself.");

        // Switched off: no section.
        var quiet = await AgentScripts.CreateAgentAsync(client, "quiet", "Quiet", new AgentConfig { Colleagues = new ColleaguesConfig { Enabled = false } });
        Section(await SystemPromptAsync(client, scripts, quiet.Id, "quiet")).ShouldBe("");
    }

    private static Agent Add(OtomoDbContext db, string name, string slug, string description = "")
    {
        var agent = new Agent { Name = name, Slug = slug, Description = description };
        var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = new AgentConfig() };
        agent.CurrentVersionId = version.Id;
        db.Agents.Add(agent);
        db.AgentVersions.Add(version);
        return agent;
    }
}
