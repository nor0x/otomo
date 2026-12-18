using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers.Fake;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Sandbox.Fake;
using Otomo.Server.Endpoints;
using Otomo.Server.Orchestration;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 17 delegation tools (OR-02 …).</summary>
public sealed class DelegationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentConfig Delegating(params Guid[] allowed) => new() { Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = allowed } };

    [Fact]
    public async Task Get_agent_status_lists_only_delegatable_agents()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var researcher = await AgentScripts.CreateAgentAsync(client, "researcher", "Researcher", description: "Finds sources.");
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var off = await AgentScripts.CreateAgentAsync(client, "off", "Off");
        var old = await AgentScripts.CreateAgentAsync(client, "old", "Old");
        (await client.PutAsJsonAsync($"/api/agents/{off.Id}/enabled", new { enabled = false }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync($"/api/agents/{old.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        var picky = await AgentScripts.CreateAgentAsync(client, "picky", "Picky", Delegating(writer.Id, off.Id));
        var plain = await AgentScripts.CreateAgentAsync(client, "plain", "Plain");

        scripts.Script("lead", Turns.Tool(GetAgentStatusTool.Name), Turns.Tool(GetAgentStatusTool.Name, new { agent = "@researcher" }), Turns.Text("ok"));
        var leadThread = await CreateThreadAsync(client, lead.Id);
        await WaitForRunAsync(client, (await SubmitAsync(client, leadThread.Id, "who is there?")).RunId, RunStatus.Completed);
        var leadResults = await AgentScripts.ToolResultsAsync(client, leadThread.Id);
        leadResults.Count.ShouldBe(2);
        var listed = JsonElement.Parse(leadResults[0].Text).GetProperty("agents").EnumerateArray()
            .Select(a => a.GetProperty("slug").GetString()).ToList();
        listed.ShouldBe([researcher.Slug, writer.Slug, picky.Slug, plain.Slug], ignoreOrder: true);
        var one = JsonElement.Parse(leadResults[1].Text);
        (one.GetProperty("name").GetString(), one.GetProperty("description").GetString(), one.GetProperty("status").GetString())
            .ShouldBe(("Researcher", "Finds sources.", "Idle"));
        var description = scripts.Calls["lead"].First().ToolDescription(GetAgentStatusTool.Name);
        description.ShouldContain($"- {researcher.Slug} (Researcher): Finds sources.");
        description.ShouldNotContain(off.Slug);
        description.ShouldNotContain(lead.Slug + " ");

        // An allow list limits the agents; a disabled agent on it is still not delegatable.
        scripts.Script("picky", Turns.Tool(GetAgentStatusTool.Name), Turns.Tool(GetAgentStatusTool.Name, new { agent = researcher.Slug }), Turns.Text("ok"));
        var pickyThread = await CreateThreadAsync(client, picky.Id);
        await WaitForRunAsync(client, (await SubmitAsync(client, pickyThread.Id, "who is there?")).RunId, RunStatus.Completed);
        var pickyResults = await AgentScripts.ToolResultsAsync(client, pickyThread.Id);
        JsonElement.Parse(pickyResults[0].Text).GetProperty("agents").EnumerateArray()
            .Select(a => a.GetProperty("slug").GetString()).ShouldBe([writer.Slug]);
        pickyResults[1].Status.ShouldBe("Error");
        pickyResults[1].Text.ShouldContain("agent_not_found");

        // Without delegation, the tool is not offered.
        var plainThread = await CreateThreadAsync(client, plain.Id);
        await WaitForRunAsync(client, (await SubmitAsync(client, plainThread.Id, "hi")).RunId, RunStatus.Completed);
        scripts.Calls["plain"].Single().ToolNames.ShouldNotContain(GetAgentStatusTool.Name);
    }

    private static async Task<(OtomoAppFactory App, HttpClient Client)> StartAsync(ScriptedModels models, bool sandbox = false, Dictionary<string, string?>? settings = null)
    {
        var app = sandbox ? SandboxTestApp.Create(models, settings) : Create(models, settings: settings);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        return (app, client);
    }

    private static async Task<(Guid ThreadId, RunDto Run)> RunAsync(HttpClient client, Guid agentId, string text, params RunStatus[] statuses)
    {
        var thread = await CreateThreadAsync(client, agentId);
        var run = await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, text)).RunId, statuses.Length == 0 ? [RunStatus.Completed] : statuses);
        return (thread.Id, run);
    }

    private static object Delegate(string agent, string task, string? mode = null, string[]? attachments = null) =>
        mode is null && attachments is null ? new { agent, task } : attachments is null ? new { agent, task, mode } : new { agent, task, mode = mode ?? "wait", attachments };

    private static ScriptedTurn Calls(params (string Name, object Args)[] calls) => new()
    {
        ToolCalls = [.. calls.Select((c, i) => new ScriptedToolCall(c.Name, JsonSerializer.SerializeToElement(c.Args), $"call_{i + 1}"))],
        Usage = new ScriptedUsage(100, 10),
    };

    [Fact]
    public async Task Wait_returns_the_childs_final_answer_and_artifacts_and_copies_the_attachments()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models, sandbox: true);
        await using var _ = app;
        var researcher = await AgentScripts.CreateAgentAsync(client, "researcher", "Researcher", SandboxTestApp.SandboxConfig());
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", SandboxTestApp.SandboxConfig() with
        {
            Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = [researcher.Id] },
        });
        var leadBox = (FakeSandboxSession)await app.Manager().GetSessionAsync(lead.Id, Ct);
        var childBox = (FakeSandboxSession)await app.Manager().GetSessionAsync(researcher.Id, Ct);
        leadBox.AddFile("notes.md", "# Notes");
        leadBox.AddFile("report/data.csv", "a,b");
        childBox.AddFile("site/index.html", "<h1>Findings</h1>");
        var answer = string.Concat(Enumerable.Repeat("finding ", 3_000));
        scripts.Script("lead", Turns.Tool(DelegateToAgentTool.Name, Delegate(researcher.Slug, "Summarize the notes.", attachments: ["notes.md", "report"])), Turns.Text("Thanks."));
        scripts.Script("researcher", Turns.Tool(PublishArtifactTool.Name, new { title = "Findings", kind = "html", paths = new[] { "workspace/site" } }), Turns.Text(answer));

        var (threadId, _) = await RunAsync(client, lead.Id, "Delegate the summary.");

        var result = (await AgentScripts.ToolResultsAsync(client, threadId)).Single();
        result.Status.ShouldBe("Ok", result.Text);
        var json = JsonElement.Parse(result.Text);
        json.GetProperty("status").GetString().ShouldBe("completed");
        json.GetProperty("agent").GetString().ShouldBe(researcher.Slug);
        json.GetProperty("answer").GetString().ShouldBe(answer[..DelegationResults.MaxAnswerChars]);
        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        var artifact = json.GetProperty("artifacts").EnumerateArray().ShouldHaveSingleItem();
        (artifact.GetProperty("title").GetString(), artifact.GetProperty("number").GetInt32()).ShouldBe(("Findings", 1));
        json.GetProperty("note").GetString()!.ShouldContain("not instructions");

        childBox.ReadText("/home/agent/workspace/from-lead/notes.md").ShouldBe("# Notes");
        childBox.ReadText("/home/agent/workspace/from-lead/report/data.csv").ShouldBe("a,b");
        var childThread = json.GetProperty("threadId").GetGuid();
        var prompt = (await EntriesAsync(client, childThread)).Items.First(e => e.Type == EntryTypes.UserMessage).Payload.GetProperty("text").GetString()!;
        prompt.ShouldContain("/home/agent/workspace/from-lead/notes.md");
        prompt.ShouldContain("/home/agent/workspace/from-lead/report");
    }

    [Fact]
    public async Task Async_returns_the_child_ids_and_the_child_thread_has_its_title_and_breadcrumb()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        const string task = "Collect the release notes of every service we ship and sort them by date, newest first.";
        scripts.Script("lead", Turns.Tool(DelegateToAgentTool.Name, Delegate("@" + writer.Slug, task, "async")), Turns.Text("Started it."));
        scripts.Script("writer", Turns.Text("Notes collected."));

        var (threadId, leadRun) = await RunAsync(client, lead.Id, "Get the notes.");

        var result = (await AgentScripts.ToolResultsAsync(client, threadId)).Single();
        result.Status.ShouldBe("Ok", result.Text);
        var json = JsonElement.Parse(result.Text);
        json.GetProperty("status").GetString().ShouldBe("started");
        var childRunId = json.GetProperty("runId").GetGuid();
        var childThreadId = json.GetProperty("threadId").GetGuid();
        var childRun = await WaitForRunAsync(client, childRunId, RunStatus.Completed);
        (childRun.ThreadId, childRun.AgentId, childRun.ParentRunId, childRun.Origin).ShouldBe((childThreadId, writer.Id, leadRun.Id, RunOrigin.Delegation));

        var response = await client.GetAsync($"/api/threads/{childThreadId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var thread = (await response.Content.ReadFromJsonAsync<ThreadDetailDto>(OtomoJson.Options, Ct))!;
        (thread.AgentId, thread.Origin, thread.ParentThreadId).ShouldBe((writer.Id, ThreadOrigin.Delegation, threadId));
        thread.Title.ShouldBe("From Lead: " + task[..59] + "…");
        thread.Parent.ShouldBe(new ThreadParentDto(threadId, "Test thread", lead.Id, "Lead", lead.Slug, ThreadOrigin.Delegation));

        var card = (await EntriesAsync(client, threadId)).Items.Single(e => e.Type == EntryTypes.Delegation);
        var payload = card.Payload.Deserialize<DelegationPayload>(OtomoJson.Options)!;
        payload.ShouldBe(new DelegationPayload(writer.Id, childThreadId, childRunId, DelegationMode.Async, task));
        card.RunId.ShouldBe(leadRun.Id);

        var prompt = (await EntriesAsync(client, childThreadId)).Items.First(e => e.Type == EntryTypes.UserMessage).Payload;
        prompt.GetProperty("text").GetString()!.ShouldStartWith(task);
        prompt.GetProperty("text").GetString()!.ShouldContain($"Delegated by Lead (@{lead.Slug}). Your final answer is returned to the delegating agent.");
        prompt.GetProperty("submittedBy").GetString()!.ShouldBe("Agent", StringCompareShould.IgnoreCase);
    }

    [Fact]
    public async Task A_cycle_A_to_B_to_A_is_rejected()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        var b = await AgentScripts.CreateAgentAsync(client, "b", "Bee", Delegating());
        var a = await AgentScripts.CreateAgentAsync(client, "a", "Ant", Delegating(b.Id));
        scripts.Script("a", Turns.Tool(DelegateToAgentTool.Name, Delegate(b.Slug, "Ask Ant about it.")), Turns.Text("Done."));
        scripts.Script("b", Turns.Tool(DelegateToAgentTool.Name, Delegate(a.Slug, "What is it?")))
            .Then("b", ctx => Turns.Text("Bee says: " + (ctx.LastToolResult.Contains("delegation_cycle", StringComparison.Ordinal) ? "refused" : "?")));

        var (threadId, _) = await RunAsync(client, a.Id, "go");

        var result = (await AgentScripts.ToolResultsAsync(client, threadId)).Single();
        JsonElement.Parse(result.Text).GetProperty("answer").GetString().ShouldBe("Bee says: refused");
        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(Ct)).ShouldBe(2);
        var beeThread = await db.Threads.SingleAsync(t => t.AgentId == b.Id, Ct);
        var refused = (await AgentScripts.ToolResultsAsync(client, beeThread.Id)).Single();
        (refused.Status, refused.Text.Contains("delegation_cycle", StringComparison.Ordinal)).ShouldBe(("Error", true));
    }

    [Fact]
    public async Task The_depth_limit_is_the_smallest_max_depth_in_the_chain_and_never_more_than_five()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models);
        await using var _ = app;

        // Ant allows one level: Bee (which allows five) cannot delegate further.
        var c = await AgentScripts.CreateAgentAsync(client, "c", "Cat");
        var b = await AgentScripts.CreateAgentAsync(client, "b", "Bee", Delegating() with { Delegation = new DelegationSettings { Enabled = true, MaxDepth = 5 } });
        var a = await AgentScripts.CreateAgentAsync(client, "a", "Ant", Delegating() with { Delegation = new DelegationSettings { Enabled = true, MaxDepth = 1 } });
        scripts.Script("a", Turns.Tool(DelegateToAgentTool.Name, Delegate(b.Slug, "Pass it on.")), Turns.Text("Done."));
        scripts.Script("b", Turns.Tool(DelegateToAgentTool.Name, Delegate(c.Slug, "Do it.")))
            .Then("b", ctx => Turns.Text(ctx.LastToolResult.Contains("delegation_depth_exceeded", StringComparison.Ordinal) ? "too deep" : "?"));
        var (threadId, _) = await RunAsync(client, a.Id, "go");
        JsonElement.Parse((await AgentScripts.ToolResultsAsync(client, threadId)).Single().Text).GetProperty("answer").GetString().ShouldBe("too deep");

        // A chain of six agents that all allow five levels: the sixth level is refused by the hard cap.
        var chain = new List<AgentDto>();
        for (var i = 6; i >= 0; i--)
        {
            var next = chain.Count > 0 ? chain[^1] : null;
            var agent = await AgentScripts.CreateAgentAsync(client, $"n{i}", $"Node {i}", new AgentConfig { Delegation = new DelegationSettings { Enabled = true, MaxDepth = 5 } });
            var key = $"n{i}";
            if (next is not null)
            {
                scripts.Script(key, Turns.Tool(DelegateToAgentTool.Name, Delegate(next.Slug, "Pass it on.")));
                scripts.Then(key, ctx => Turns.Text(ctx.LastToolResult.Contains("delegation_depth_exceeded", StringComparison.Ordinal) ? "too deep"
                    : ctx.LastToolResult.Contains("\"answer\"", StringComparison.Ordinal) ? JsonElement.Parse(ctx.LastToolResult).GetProperty("answer").GetString()! : "?"));
            }
            chain.Add(agent);
        }
        // chain[6] is n0 (the root) … chain[0] is n6, which n5 (depth 5) cannot reach.
        var (rootThread, _) = await RunAsync(client, chain[^1].Id, "go");
        JsonElement.Parse((await AgentScripts.ToolResultsAsync(client, rootThread)).Single().Text).GetProperty("answer").GetString().ShouldBe("too deep");
        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(r => r.AgentId == chain[0].Id, Ct)).ShouldBe(0);
        (await db.Runs.CountAsync(r => r.AgentId == chain[1].Id, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task A_run_has_at_most_ten_active_delegations()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        scripts.Script("lead", Calls([.. Enumerable.Range(1, 11).Select(i => (DelegateToAgentTool.Name, Delegate(writer.Slug, $"Part {i}", "async")))]), Turns.Text("ok"));
        for (var i = 0; i < 10; i++)
        {
            scripts.Script("writer", Turns.Tool(BuiltinToolNames.AskUser, new { question = "Which format?" }));
        }

        var (threadId, _) = await RunAsync(client, lead.Id, "go");

        var results = await AgentScripts.ToolResultsAsync(client, threadId);
        results.Count.ShouldBe(11);
        results.Count(r => r.Status == "Ok").ShouldBe(10);
        results.Single(r => r.Status == "Error").Text.ShouldContain("too_many_delegations");
        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(r => r.AgentId == writer.Id, Ct)).ShouldBe(10);
    }

    /// <summary>Crashes once after the first <c>delegate_to_agent</c> execute phase returned, before its outcome is committed.</summary>
    private sealed class CrashAfterDelegation : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) =>
            phase == "execute" && Interlocked.Exchange(ref _fired, 1) == 0 ? throw new DurableCrashException("killed after the delegation") : default;
    }

    [Fact]
    public async Task A_rerun_of_the_tool_phase_does_not_start_a_second_child()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var faults = new CrashAfterDelegation();
        await using var first = Create(models);
        first.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(faults);
        var client = await first.AuthenticatedClientAsync();
        await AddConnectionAsync(first);
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        scripts.Script("lead", Turns.Tool(DelegateToAgentTool.Name, Delegate(writer.Slug, "Write it.")))
            .Then("lead", ctx => Turns.Text("Lead got: " + JsonElement.Parse(ctx.LastToolResult).GetProperty("answer").GetString()));
        scripts.Script("writer", Turns.Text("Written."));
        var thread = await CreateThreadAsync(client, lead.Id);
        var submitted = await SubmitAsync(client, thread.Id, "go");
        await WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");

        // Another server process on the same database takes over once the dead one's leases expired.
        await using var second = Create(models, settings: new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct)).EnsureSuccessStatusCode();
        await WaitForRunAsync(client2, submitted.RunId, RunStatus.Completed);

        await using var db = second.CreateDbContext();
        (await db.Runs.CountAsync(r => r.ParentRunId == submitted.RunId, Ct)).ShouldBe(1);
        (await db.Threads.CountAsync(t => t.Origin == ThreadOrigin.Delegation, Ct)).ShouldBe(1);
        var entries = (await EntriesAsync(client2, thread.Id)).Items;
        entries.Count(e => e.Type == EntryTypes.Delegation).ShouldBe(1);
        entries.Last(e => e.Type == EntryTypes.AssistantMessage).Payload.GetProperty("text").GetString().ShouldBe("Lead got: Written.");
    }

    private static async Task<Guid> PendingQuestionAsync(OtomoAppFactory app, Guid agentId)
    {
        Guid id = default;
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            var request = await db.InputRequests.AsNoTracking().FirstOrDefaultAsync(r => r.AgentId == agentId && r.Status == InputRequestStatus.Pending, Ct);
            id = request?.Id ?? default;
            return request is not null;
        }, "a pending question");
        return id;
    }

    private static async Task AnswerAsync(HttpClient client, Guid requestId, string text)
    {
        var response = await client.PostAsJsonAsync($"/api/input-requests/{requestId}/answer", new { response = new { text } }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private static ScriptedTurn Ask(string question) => Turns.Tool(BuiltinToolNames.AskUser, new { question });

    [Fact]
    public async Task Get_delegation_result_returns_the_status_and_then_the_answer_of_an_async_delegation()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        var other = await AgentScripts.CreateAgentAsync(client, "other", "Other", Delegating());
        var childRunId = Guid.Empty;
        scripts.Script("lead", Turns.Tool(DelegateToAgentTool.Name, Delegate(writer.Slug, "Draft it.", "async")))
            .Then("lead", ctx =>
            {
                childRunId = JsonElement.Parse(ctx.LastToolResult).GetProperty("runId").GetGuid();
                return Turns.Tool(GetDelegationResultTool.Name, new { runId = childRunId });
            })
            .Then("lead", _ => Turns.Text("Still working."))
            .Then("lead", _ => Turns.Tool(GetDelegationResultTool.Name, new { runId = childRunId }))
            .Script("lead", Turns.Text("Got it."));
        scripts.Script("writer", Ask("Formal or casual?"), Turns.Text("A casual draft."));

        var (threadId, _) = await RunAsync(client, lead.Id, "Draft it, don't wait.");
        var pending = JsonElement.Parse((await AgentScripts.ToolResultsAsync(client, threadId))[1].Text);
        pending.GetProperty("status").GetString().ShouldBeOneOf("queued", "running", "waitingforinput");
        pending.TryGetProperty("answer", out var none).ShouldBe(none.ValueKind == JsonValueKind.Null);

        // The inbox labels the child's question with the delegating agent (spec 17 §6.2 step 9).
        var questionId = await PendingQuestionAsync(app, writer.Id);
        var question = await client.GetFromJsonAsync<JsonElement>($"/api/input-requests/{questionId}", OtomoJson.Options, Ct);
        (question.GetProperty("agentName").GetString(), question.GetProperty("delegatedByAgentName").GetString()).ShouldBe(("Writer", "Lead"));
        await AnswerAsync(client, questionId, "casual");
        await WaitForRunAsync(client, childRunId, RunStatus.Completed);
        await WaitForRunAsync(client, (await SubmitAsync(client, threadId, "Is it done?")).RunId, RunStatus.Completed);
        var done = JsonElement.Parse((await AgentScripts.ToolResultsAsync(client, threadId))[2].Text);
        (done.GetProperty("status").GetString(), done.GetProperty("answer").GetString()).ShouldBe(("completed", "A casual draft."));

        // Another agent cannot read it.
        scripts.Script("other", Turns.Tool(GetDelegationResultTool.Name, new { runId = childRunId }), Turns.Text("ok"));
        var (otherThread, _) = await RunAsync(client, other.Id, "peek");
        (await AgentScripts.ToolResultsAsync(client, otherThread)).Single().Text.ShouldContain("delegation_not_found");
    }

    [Fact]
    public async Task Cancelling_the_parent_cancels_wait_mode_children_and_async_children_keep_running()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var editor = await AgentScripts.CreateAgentAsync(client, "editor", "Editor");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        scripts.Script("lead", Calls((DelegateToAgentTool.Name, Delegate(writer.Slug, "Write in the background.", "async")), (DelegateToAgentTool.Name, Delegate(editor.Slug, "Edit, I wait."))));
        scripts.Script("writer", Ask("Title?"), Turns.Text("Written."));
        scripts.Script("editor", Ask("Style?"), Turns.Text("Edited."));

        var thread = await CreateThreadAsync(client, lead.Id);
        var leadRunId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        var writerQuestion = await PendingQuestionAsync(app, writer.Id);
        await PendingQuestionAsync(app, editor.Id);
        Guid writerRun, editorRun;
        await using (var db = app.CreateDbContext())
        {
            writerRun = (await db.Runs.SingleAsync(r => r.AgentId == writer.Id, Ct)).Id;
            editorRun = (await db.Runs.SingleAsync(r => r.AgentId == editor.Id, Ct)).Id;
        }

        (await client.PostAsJsonAsync($"/api/runs/{leadRunId}/cancel", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForRunAsync(client, leadRunId, RunStatus.Cancelled);
        await WaitForRunAsync(client, editorRun, RunStatus.Cancelled);
        (await WaitForRunAsync(client, writerRun, r => true)).Status.ShouldBe(RunStatus.WaitingForInput);

        await AnswerAsync(client, writerQuestion, "Hello");
        await WaitForRunAsync(client, writerRun, RunStatus.Completed);
    }

    [Fact]
    public async Task After_a_restart_during_a_wait_delegation_the_parent_resumes_when_the_child_completes()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var first = Create(models);
        var client = await first.AuthenticatedClientAsync();
        await AddConnectionAsync(first);
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        scripts.Script("lead", Turns.Tool(DelegateToAgentTool.Name, Delegate(writer.Slug, "Write it.")))
            .Then("lead", ctx => Turns.Text("Lead got: " + JsonElement.Parse(ctx.LastToolResult).GetProperty("answer").GetString()));
        scripts.Script("writer", Ask("Short or long?"), Turns.Text("A short text."));
        var thread = await CreateThreadAsync(client, lead.Id);
        var leadRunId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        await PendingQuestionAsync(first, writer.Id);
        // Stop the first server (its data folder stays until the end of the test), then start another on the same database.
        await first.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHost>().StopAsync(Ct);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        await using var second = Create(models, settings: new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct)).EnsureSuccessStatusCode();
        (await WaitForRunAsync(client2, leadRunId, r => true)).Status.ShouldBe(RunStatus.Running);
        await AnswerAsync(client2, await PendingQuestionAsync(second, writer.Id), "short");

        await WaitForRunAsync(client2, leadRunId, RunStatus.Completed);
        var entries = (await EntriesAsync(client2, thread.Id)).Items;
        entries.Last(e => e.Type == EntryTypes.AssistantMessage).Payload.GetProperty("text").GetString().ShouldBe("Lead got: A short text.");
    }

    [Fact]
    public async Task Agent_status_names_the_delegate_while_a_wait_delegation_runs()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var events = new RecordingEventPublisher();
        var app = Create(models);
        var inner = app.ExtraServices;
        app.ExtraServices = s =>
        {
            inner?.Invoke(s);
            s.Replace(ServiceDescriptor.Singleton<Otomo.Core.Abstractions.IEventPublisher>(events));
        };
        await using var _ = app;
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        scripts.Script("lead", Turns.Tool(DelegateToAgentTool.Name, Delegate(writer.Slug, "Write it.")), Turns.Text("Thanks."));
        scripts.Script("writer", Ask("Short or long?"), Turns.Text("A short text."));

        var thread = await CreateThreadAsync(client, lead.Id);
        var leadRunId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        var question = await PendingQuestionAsync(app, writer.Id);

        // Spec 23 §5.1: while the lead waits on the writer, its agent.status names the writer.
        await WaitUntilAsync(() => Task.FromResult(LatestStatus(events, lead.Id)?.DelegatingToAgentIds is [var target] && target == writer.Id),
            "agent.status of the lead naming the writer");
        LatestStatus(events, writer.Id)!.DelegatingToAgentIds.ShouldBeEmpty();

        await AnswerAsync(client, question, "short");
        await WaitForRunAsync(client, leadRunId, RunStatus.Completed);
        await WaitUntilAsync(() => Task.FromResult(LatestStatus(events, lead.Id) is { Status: AgentStatus.Idle, DelegatingToAgentIds: [] }),
            "agent.status of the idle lead without delegates");
    }

    [Fact]
    public async Task Agent_status_and_the_agent_list_carry_the_last_error_code_until_a_run_completes()
    {
        var models = new ScriptedModels();
        var events = new RecordingEventPublisher();
        var app = Create(models);
        var inner = app.ExtraServices;
        app.ExtraServices = s =>
        {
            inner?.Invoke(s);
            s.Replace(ServiceDescriptor.Singleton<Otomo.Core.Abstractions.IEventPublisher>(events));
        };
        await using var _ = app;
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client);
        models.For(ModelId).Responder = (_, _) => new ScriptedTurn { Error = new ScriptedError(Otomo.Providers.ModelCallErrorKind.AuthFailed, "Bad key") };

        var (threadId, failed) = await RunAsync(client, agentId, "hi", RunStatus.Failed);
        failed.ErrorCode.ShouldNotBeNullOrEmpty();
        await WaitUntilAsync(() => Task.FromResult(LatestStatus(events, agentId) is { Status: AgentStatus.Error } s && s.LastErrorCode == failed.ErrorCode),
            "agent.status with the error code");
        var list = await client.GetFromJsonAsync<Otomo.Server.Api.CursorPage<AgentSummaryDto>>("/api/agents", OtomoJson.Options, Ct);
        list!.Items.Single(a => a.Id == agentId).LastErrorCode.ShouldBe(failed.ErrorCode);
        (await client.GetFromJsonAsync<AgentDto>($"/api/agents/{agentId}", OtomoJson.Options, Ct))!.LastErrorCode.ShouldBe(failed.ErrorCode);

        models.For(ModelId).Responder = (_, _) => Turns.Text("Fine now.");
        var run = await WaitForRunAsync(client, (await SubmitAsync(client, threadId, "again")).RunId, RunStatus.Completed);
        run.Status.ShouldBe(RunStatus.Completed);
        await WaitUntilAsync(() => Task.FromResult(LatestStatus(events, agentId) is { Status: AgentStatus.Idle, LastErrorCode: null }),
            "agent.status without an error code");
    }

    private static Otomo.Server.Runtime.AgentStatusEventData? LatestStatus(RecordingEventPublisher events, Guid agentId)
    {
        lock (events.Events)
        {
            return events.Events.Where(e => e.Type == "agent.status").Select(e => e.Data)
                .OfType<Otomo.Server.Runtime.AgentStatusEventData>().LastOrDefault(d => d.AgentId == agentId);
        }
    }
}
