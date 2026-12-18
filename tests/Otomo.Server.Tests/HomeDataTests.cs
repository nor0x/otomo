using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Fake;
using Otomo.Server.Home;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-04: home data with scopes, the catalog, and the computer snapshot that never wakes a sandbox and is not
/// activity.
/// </summary>
public sealed class HomeDataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HomeDataDto> DataAsync(HttpClient client, string? scopes = null)
    {
        var response = await client.GetAsync(scopes is null ? "/api/home/data" : $"/api/home/data?scopes={scopes}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<HomeDataDto>(OtomoJson.Options, Ct))!;
    }

    [Fact]
    public async Task Home_data_has_every_scope_and_scopes_limit_it()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var ada = await CreateAgentAsync(client, name: "Ada");
        var kai = await CreateAgentAsync(client, name: "Kai");
        var thread = await CreateThreadAsync(client, kai, "Fix the login bug");
        await using (var db = app.CreateDbContext())
        {
            db.InputRequests.Add(new InputRequest
            {
                AgentId = kai,
                ThreadId = thread.Id,
                RunId = Guid.CreateVersion7(),
                Kind = InputRequestKind.Question,
                Payload = JsonSerializer.SerializeToElement(new { kind = "Question", prompt = "Which branch?" }),
            });
            db.SlashCommands.Add(new SlashCommand { Name = "summarize", Description = "Summarize", PromptTemplate = "Summarize {{input}}" });
            db.SlashCommands.Add(new SlashCommand { Name = "off", Description = "Off", PromptTemplate = "x", Enabled = false });
            await db.SaveChangesAsync(Ct);
        }
        // The user's rail order puts Kai first.
        var (layout, etag) = await PreferenceTests.GetAsync(client, "layout");
        var rail = JsonSerializer.SerializeToNode(layout.Value)!.AsObject();
        rail["rail"] = new System.Text.Json.Nodes.JsonObject { ["agentIds"] = new System.Text.Json.Nodes.JsonArray(kai.ToString()) };
        (await PreferenceTests.PutAsync(client, "layout", rail, etag)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var data = await DataAsync(client);
        data.User!.Name.ShouldNotBeNullOrEmpty();
        data.User.PartOfDay.ShouldBeOneOf("morning", "afternoon", "evening", "night");
        data.User.Greeting.ShouldStartWith("Good ");
        data.Workspace!.Name.ShouldNotBeNullOrEmpty();
        data.Now.ShouldBe(app.Clock.GetUtcNow());
        data.Agents!.Select(a => a.Name).ShouldBe(["Kai", "Ada"]);
        var kaiData = data.Agents![0];
        kaiData.Group.ShouldBe("needsYou");
        kaiData.Pending.ShouldBe(1);
        kaiData.Stats.Threads.ShouldBe(1);
        kaiData.Screen.ShouldBe("none");
        data.Agents![1].Group.ShouldBe("around");
        data.Inbox!.Count.ShouldBe(1);
        data.Inbox.Items.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            i => i.Kind.ShouldBe("question"),
            i => i.Summary.ShouldBe("Which branch?"),
            i => i.AgentId.ShouldBe(kai));
        data.Threads!.Recent.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            t => t.Title.ShouldBe("Fix the login bug"),
            t => t.State.ShouldBe("idle"));
        data.Delegations.ShouldNotBeNull().ShouldBeEmpty();
        data.Jobs!.Upcoming.ShouldBeEmpty();
        data.Artifacts!.Pinned.ShouldBeEmpty();
        data.Knowledge!.Bases.ShouldBeEmpty();
        data.Prompts!.Select(p => p.Name).ShouldBe(["summarize"]);
        data.Usage!.Today.Currency.ShouldBe("USD");

        var some = await DataAsync(client, "agents,inbox");
        some.Agents.ShouldNotBeNull();
        some.Inbox.ShouldNotBeNull();
        some.User.ShouldBeNull();
        some.Threads.ShouldBeNull();
        some.Usage.ShouldBeNull();
        some.Now.ShouldBeNull();

        await (await client.GetAsync("/api/home/data?scopes=agents,secrets", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_scope");
        _ = ada;
    }

    /// <summary>
    /// Every property of the home data, walked through the DTO types: none can hold a secret, a configuration, a prompt
    /// template, tool arguments or a request payload.
    /// </summary>
    [Fact]
    public void Home_data_has_no_secret_fields()
    {
        string[] forbidden = ["secret", "key", "token", "password", "config", "template", "payload", "argument", "env", "credential", "header", "email"];
        var seen = new HashSet<Type>();
        var names = new List<string>();
        void Walk(Type type, string path)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            {
                Walk(type.GetGenericArguments()[0], path + "[]");
                return;
            }
            if (type.Namespace != typeof(HomeDataDto).Namespace || !seen.Add(type))
            {
                type.ShouldNotBe(typeof(JsonElement), path);
                type.ShouldNotBe(typeof(object), path);
                return;
            }
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                names.Add($"{path}.{property.Name}");
                Walk(property.PropertyType, $"{path}.{property.Name}");
            }
        }
        Walk(typeof(HomeDataDto), "data");
        names.Count.ShouldBeGreaterThan(60);
        foreach (var name in names)
        {
            var leaf = name[(name.LastIndexOf('.') + 1)..];
            // Token counts are numbers, not credentials.
            if (leaf is "Tokens" or "TokensToday")
            {
                continue;
            }
            forbidden.ShouldNotContain(f => leaf.Contains(f, StringComparison.OrdinalIgnoreCase), name);
        }
        names.ShouldContain("data.Usage.Today.Tokens");
    }

    [Fact]
    public async Task The_catalog_lists_blocks_tokens_scopes_the_data_schema_and_the_allow_list()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var catalog = (await client.GetFromJsonAsync<JsonElement>("/api/home/catalog", Ct));
        catalog.GetProperty("homeApi").GetInt32().ShouldBe(1);
        var blocks = catalog.GetProperty("blocks").EnumerateArray().ToList();
        blocks.Count.ShouldBe(HomeCatalog.Blocks.Count);
        var agent = blocks.Single(b => b.GetProperty("name").GetString() == "agent");
        agent.GetProperty("options").GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldContain("agent");
        agent.GetProperty("data").EnumerateArray().Select(e => e.GetString()).ShouldBe(["agents"]);
        catalog.GetProperty("tokens").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ShouldContain("surface-foreground");
        catalog.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).ShouldBe(HomeCatalog.Scopes);
        catalog.GetProperty("filters").EnumerateArray().Select(s => s.GetString()).ShouldContain("relative_time");
        var schema = catalog.GetProperty("dataSchema").GetProperty("properties");
        foreach (var scope in HomeCatalog.Scopes)
        {
            schema.TryGetProperty(scope, out _).ShouldBeTrue(scope);
        }
        catalog.GetProperty("allowList").GetProperty("elements").EnumerateArray().Select(e => e.GetString()).ShouldContain("otomo-block");
    }

    /// <summary>The sample data the validator renders against has the shape of the real home data.</summary>
    [Fact]
    public void The_sample_data_matches_the_home_data_dto()
    {
        var sample = HomeCatalog.SampleData.Deserialize<HomeDataDto>(OtomoJson.Options)!;
        sample.Agents!.Count.ShouldBe(3);
        sample.Agents[1].Status.ShouldBe(AgentStatus.WaitingForInput);
        sample.Jobs!.Recent[0].State.ShouldBe(JobRunStatus.Succeeded);
        sample.Usage!.Today.Currency.ShouldBe("USD");
    }

    // ---- computer snapshots ----

    [Fact]
    public async Task Snapshots_come_only_from_a_running_screen_and_never_wake_the_sandbox()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, agentId, sandboxId) = await BrowserEndpointTests.SetUpAsync(app, BrowserMode.Headful);
        var url = $"/api/agents/{agentId}/computer/snapshot";

        // Not started: nothing starts it.
        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "no_screen");
        app.Provider().EnsureCalls.ShouldBe(0);
        (await DataAsync(client, "agents")).Agents!.Single().Screen.ShouldBe("none");

        await app.Manager().GetSessionAsync(agentId, Ct);
        var browser = app.Provider().Session(sandboxId).Browser;
        // Running, but no display yet.
        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "no_screen");
        (await DataAsync(client, "agents")).Agents!.Single().Screen.ShouldBe("live");

        await browser.StartAsync(BrowserModes.Headful, Ct);
        await using (var db = app.CreateDbContext())
        {
            var before = (await db.Sandboxes.AsNoTracking().FirstAsync(s => s.Id == sandboxId, Ct)).LastActiveAt;
            app.Clock.Advance(TimeSpan.FromMinutes(5));
            var response = await client.GetAsync(url, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            response.Content.Headers.ContentType!.MediaType.ShouldBe("image/jpeg");
            response.Headers.CacheControl!.NoStore.ShouldBeTrue();
            (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(FakeSandboxBrowser.Frames[0]);
            browser.Calls.ShouldContain(c => c.Op == "screenSnapshot" && (int)c.Request! == 640);
            (await db.Sandboxes.AsNoTracking().FirstAsync(s => s.Id == sandboxId, Ct)).LastActiveAt.ShouldBe(before);
        }

        // Suspended: no snapshot, and the sandbox stays asleep.
        await app.Manager().StopAsync(sandboxId, SandboxStatus.Suspended, removeContainer: false, Ct);
        var ensures = app.Provider().EnsureCalls;
        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "no_screen");
        app.Provider().EnsureCalls.ShouldBe(ensures);
        app.Provider().RunningSandboxes.ShouldBeEmpty();
        await using (var db = app.CreateDbContext())
        {
            (await db.Sandboxes.AsNoTracking().FirstAsync(s => s.Id == sandboxId, Ct)).Status.ShouldBe(SandboxStatus.Suspended);
        }
        (await DataAsync(client, "agents")).Agents!.Single().Screen.ShouldBe("asleep");

        await (await client.GetAsync($"/api/agents/{Guid.CreateVersion7()}/computer/snapshot", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "agent_not_found");
    }
}
