using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Core.Mentions;
using Otomo.Durable;
using Otomo.Runtime;
using Otomo.Runtime.Mentions;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 23 AF-13: the <c>otomo.mention</c> task. Guests answer in their own threads, their answers come back to the host
/// thread as <c>guest.message</c> entries, and a mentioned host runs after all of them.
/// </summary>
public sealed class MentionTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Hooks into the mention task's commits: remembers mention task IDs, crashes one of their phases once, and runs a test
    /// action once before the first commit that matches a condition.
    /// </summary>
    private sealed class MentionHooks : IDurableFaultInjector
    {
        private readonly List<Guid> _tasks = [];
        private int _crashed;
        private int _hooked;

        public string? CrashPhase { get; init; }

        public Func<CommitBatch, bool>? HookWhen { get; init; }

        public Func<Task>? Hook { get; init; }

        public bool Crashed => Volatile.Read(ref _crashed) == 1;

        public IReadOnlyList<Guid> Tasks
        {
            get
            {
                lock (_tasks)
                {
                    return [.. _tasks];
                }
            }
        }

        public async ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct)
        {
            foreach (var op in batch.Ops.OfType<InsertTaskOp>().Where(o => o.Task.Kind == MentionTaskDefinition.Kind))
            {
                lock (_tasks)
                {
                    if (!_tasks.Contains(op.Task.Id))
                    {
                        _tasks.Add(op.Task.Id);
                    }
                }
            }
            if (Hook is not null && HookWhen?.Invoke(batch) == true && Interlocked.Exchange(ref _hooked, 1) == 0)
            {
                await Hook();
            }
        }

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct)
        {
            bool mine;
            lock (_tasks)
            {
                mine = _tasks.Contains(taskId);
            }
            return mine && phase == CrashPhase && Interlocked.Exchange(ref _crashed, 1) == 0
                ? throw new DurableCrashException($"killed in the mention task's {phase} phase")
                : default;
        }
    }

    private sealed record Crew(OtomoAppFactory App, HttpClient Client, AgentScripts Scripts, AgentDto Host, AgentDto Researcher, AgentDto Writer);

    private static LambdaTool Deploy() => new("deploy", (_, _) => ValueTask.FromResult(ToolResult.Text("deployed")), risk: ToolRisk.External);

    /// <summary>Host (<c>host</c>), Researcher and Writer on the scripted model; Researcher asks before <c>deploy</c>.</summary>
    private static async Task<Crew> SetUpAsync(ScriptedModels? models = null, IDurableFaultInjector? faults = null, Dictionary<string, string?>? settings = null)
    {
        models ??= new ScriptedModels();
        var scripts = new AgentScripts(models);
        var app = Create(models, [Deploy()], settings);
        if (faults is not null)
        {
            app.ExtraServices += services => services.AddSingleton(faults);
        }
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var host = await AgentScripts.CreateAgentAsync(client, "host", "Host", approvals: true);
        var researcher = await AgentScripts.CreateAgentAsync(client, "researcher", "Researcher", approvals: true);
        var writer = await AgentScripts.CreateAgentAsync(client, "writer", "Writer");
        return new Crew(app, client, scripts, host, researcher, writer);
    }

    private static async Task<SubmissionDto> MentionAsync(HttpClient client, Guid threadId, string text)
    {
        var response = await client.PostAsJsonAsync($"/api/threads/{threadId}/submissions",
            new { requestId = Guid.NewGuid().ToString("N"), text, parseMentions = true }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SubmissionDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<IReadOnlyList<EntryDto>> EntriesOfAsync(HttpClient client, Guid threadId, string type) =>
        [.. (await EntriesAsync(client, threadId, "?limit=200")).Items.Where(e => e.Type == type)];

    private static async Task<IReadOnlyList<EntryDto>> WaitForGuestMessagesAsync(HttpClient client, Guid threadId, int count)
    {
        IReadOnlyList<EntryDto> messages = [];
        await WaitUntilAsync(async () => (messages = await EntriesOfAsync(client, threadId, EntryTypes.GuestMessage)).Count >= count,
            $"{count} guest messages");
        return messages;
    }

    private static string Status(EntryDto message) => message.Payload.GetProperty("status").GetString()!;

    private static string Text(EntryDto message) => message.Payload.GetProperty("text").GetString()!;

    private static Guid GuestAgent(EntryDto entry) => entry.Payload.GetProperty("guestAgentId").GetGuid();

    private static async Task<Guid> PendingRequestAsync(OtomoAppFactory app, Guid agentId)
    {
        Guid id = default;
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            id = await db.InputRequests.AsNoTracking()
                .Where(r => r.AgentId == agentId && r.Status == InputRequestStatus.Pending).Select(r => r.Id).FirstOrDefaultAsync(Ct);
            return id != default;
        }, "a pending request");
        return id;
    }

    private static async Task<HttpClient> LoginAsync(OtomoAppFactory app)
    {
        var client = app.CreateWebClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
            .EnsureSuccessStatusCode();
        return client;
    }

    [Fact]
    public async Task Two_guests_answer_and_the_mentioned_host_runs_after_both()
    {
        var crew = await SetUpAsync();
        await using var app = crew.App;
        var client = crew.Client;
        crew.Scripts.Script("researcher", Turns.Text("Sources: A and B."));
        crew.Scripts.Script("writer", Turns.Text("Draft ready."));
        crew.Scripts.Script("host", Turns.Text("Thanks, both."));
        var thread = await CreateThreadAsync(client, crew.Host.Id, "Plans");

        var submitted = await MentionAsync(client, thread.Id, $"@{crew.Host.Slug} @{crew.Researcher.Slug} @{crew.Writer.Slug} what do you think?");
        submitted.HostAddressed.ShouldBe(true);
        submitted.GuestTurns!.Select(g => g.AgentId).ShouldBe([crew.Researcher.Id, crew.Writer.Id], ignoreOrder: true);
        var hostRun = await WaitForRunAsync(client, submitted.RunId!.Value, RunStatus.Completed);
        hostRun.Origin.ShouldBe(RunOrigin.User);

        var entries = (await EntriesAsync(client, thread.Id, "?limit=200")).Items;
        var mention = entries.Single(e => e.Type == EntryTypes.UserMessage);
        mention.RunId.ShouldBe(submitted.RunId);
        var turns = entries.Where(e => e.Type == EntryTypes.GuestTurn).ToList();
        var answers = entries.Where(e => e.Type == EntryTypes.GuestMessage).ToList();
        turns.Count.ShouldBe(2);
        answers.Select(a => (GuestAgent(a), Status(a), Text(a))).ShouldBe([
            (crew.Researcher.Id, "Completed", "Sources: A and B."), (crew.Writer.Id, "Completed", "Draft ready."),
        ], ignoreOrder: true);
        answers.ShouldAllBe(a => a.Payload.GetProperty("mentionSeq").GetInt64() == mention.Seq);
        // The host's answer comes after both guests'.
        var hostAnswer = entries.Single(e => e.Type == EntryTypes.AssistantMessage);
        hostAnswer.RunId.ShouldBe(submitted.RunId);
        hostAnswer.Seq.ShouldBeGreaterThan(answers.Max(a => a.Seq));

        await using var db = app.CreateDbContext();
        var guests = await db.ThreadGuests.AsNoTracking().Where(g => g.ThreadId == thread.Id).ToListAsync(Ct);
        guests.Select(g => (g.AgentId, g.TurnCount, g.LastContextSeq)).ShouldBe([
            (crew.Researcher.Id, 1, mention.Seq), (crew.Writer.Id, 1, mention.Seq),
        ], ignoreOrder: true);
        var guestThreads = await db.Threads.AsNoTracking().Where(t => t.ParentThreadId == thread.Id).ToListAsync(Ct);
        guestThreads.Count.ShouldBe(2);
        guestThreads.ShouldAllBe(t => t.Origin == ThreadOrigin.Mention && t.Title == "With Host: Plans");
        guestThreads.Select(t => t.Id).ShouldBe(guests.Select(g => g.GuestThreadId), ignoreOrder: true);
        var guestRuns = await db.Runs.AsNoTracking().Where(r => r.Origin == RunOrigin.Mention).ToListAsync(Ct);
        guestRuns.Count.ShouldBe(2);
        guestRuns.ShouldAllBe(r => r.Status == RunStatus.Completed);

        // The guest thread holds the host's context and the user's message, both in the guest's run.
        var guestEntries = (await EntriesAsync(client, guests[0].GuestThreadId)).Items;
        var context = guestEntries.Single(e => e.Type == EntryTypes.MentionContext);
        context.Payload.GetProperty("hostSlug").GetString().ShouldBe(crew.Host.Slug);
        context.Payload.GetProperty("hostThreadTitle").GetString().ShouldBe("Plans");
        guestEntries.Single(e => e.Type == EntryTypes.UserMessage).Payload.GetProperty("text").GetString()!.ShouldContain("what do you think?");
        context.RunId.ShouldBe(guestEntries.Single(e => e.Type == EntryTypes.UserMessage).RunId);

        // Answers notify as GuestReplied, never as RunCompleted.
        var notifications = await db.Notifications.AsNoTracking().ToListAsync(Ct);
        notifications.Where(n => n.Kind == NotificationKind.GuestReplied).Select(n => n.Title)
            .ShouldBe(["Researcher answered in \"Plans\"", "Writer answered in \"Plans\""], ignoreOrder: true);
        notifications.ShouldNotContain(n => n.Kind == NotificationKind.RunCompleted);
        notifications.Where(n => n.Kind == NotificationKind.GuestReplied).ShouldAllBe(n => n.Route.Contains(thread.Id.ToString()));

        // The thread lists its guests; each guest lists the host thread under Joined, its own thread with the host's agent.
        var detail = (await client.GetFromJsonAsync<ThreadDetailDto>($"/api/threads/{thread.Id}", OtomoJson.Options, Ct))!;
        detail.Guests!.Select(g => (g.AgentId, g.Slug, g.TurnCount)).ShouldBe([(crew.Researcher.Id, crew.Researcher.Slug, 1), (crew.Writer.Id, crew.Writer.Slug, 1)],
            ignoreOrder: true);
        detail.Guests!.ShouldAllBe(g => g.AvatarSeed.Length > 0 && g.LastTurnAt != null);
        detail.ActiveGuestTurns.ShouldBe([]);
        var joined = (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{crew.Researcher.Id}/threads?role=guest", OtomoJson.Options, Ct))!;
        joined.Items.Select(t => (t.Id, t.AgentId)).ShouldBe([(thread.Id, crew.Host.Id)]);
        var own = (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{crew.Researcher.Id}/threads", OtomoJson.Options, Ct))!;
        var guestThread = own.Items.Single();
        (guestThread.Origin, guestThread.ParentThreadId, guestThread.ParentAgentId).ShouldBe((ThreadOrigin.Mention, thread.Id, crew.Host.Id));
        var guestDetail = (await client.GetFromJsonAsync<ThreadDetailDto>($"/api/threads/{guestThread.Id}", OtomoJson.Options, Ct))!;
        guestDetail.Parent.ShouldBe(new ThreadParentDto(thread.Id, "Plans", crew.Host.Id, "Host", crew.Host.Slug, ThreadOrigin.Mention));
        (await client.GetAsync($"/api/agents/{crew.Researcher.Id}/threads?role=both", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_message_for_guests_only_starts_no_host_run_and_gives_each_turn_the_new_part_of_the_conversation()
    {
        var crew = await SetUpAsync();
        await using var app = crew.App;
        var client = crew.Client;
        crew.Scripts.Script("host", Turns.Text("Hi there."));
        crew.Scripts.Script("researcher", Turns.Text("Found it."), Turns.Text("Found more."));
        var thread = await CreateThreadAsync(client, crew.Host.Id, "Research");
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "hello")).RunId, RunStatus.Completed);

        var first = await MentionAsync(client, thread.Id, $"@{crew.Researcher.Slug} look it up");
        first.RunId.ShouldBeNull();
        first.HostAddressed.ShouldBe(false);
        (await WaitForGuestMessagesAsync(client, thread.Id, 1)).Select(Text).ShouldBe(["Found it."]);
        await MentionAsync(client, thread.Id, $"@{crew.Researcher.Slug} and more?");
        (await WaitForGuestMessagesAsync(client, thread.Id, 2)).Select(Text).ShouldBe(["Found it.", "Found more."]);

        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(r => r.ThreadId == thread.Id, Ct)).ShouldBe(1); // only the "hello" run
        var guest = await db.ThreadGuests.AsNoTracking().SingleAsync(g => g.ThreadId == thread.Id, Ct);
        guest.TurnCount.ShouldBe(2);
        var contexts = await EntriesOfAsync(client, guest.GuestThreadId, EntryTypes.MentionContext);
        contexts.Count.ShouldBe(2);
        // First turn: the conversation before the mention; second turn: only what came after the first mention.
        contexts[0].Payload.GetProperty("text").GetString().ShouldBe("[user] hello\n[@host] Hi there.");
        contexts[1].Payload.GetProperty("text").GetString().ShouldBe($"[@{crew.Researcher.Slug}] Found it.");
    }

    [Fact]
    public void Request_ids_are_at_most_64_characters()
    {
        var id = Guid.CreateVersion7();
        MentionTaskDefinition.GuestRequestId(id, MentionAddressing.MaxGuests).Length.ShouldBeLessThanOrEqualTo(64);
        MentionTaskDefinition.HostRequestId(id).Length.ShouldBeLessThanOrEqualTo(64);
        MentionTaskDefinition.GuestThreadDoc(id).Length.ShouldBeLessThanOrEqualTo(64);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("collect")]
    [InlineData("finish")]
    public async Task A_rerun_of_each_phase_creates_nothing_twice_and_a_crash_resumes(string phase)
    {
        var models = new ScriptedModels();
        var faults = new MentionHooks { CrashPhase = phase };
        var crew = await SetUpAsync(models, faults);
        await using var first = crew.App;
        // The crash stops the whole first server: a run in the middle of a model call asks the model again on the second.
        crew.Scripts.Script("researcher", Turns.Text("Sources."), Turns.Text("Sources."));
        crew.Scripts.Script("writer", Turns.Text("Draft."), Turns.Text("Draft."));
        crew.Scripts.Script("host", Turns.Text("Thanks."), Turns.Text("Thanks."));
        var thread = await CreateThreadAsync(crew.Client, crew.Host.Id, "Crash");
        var submitted = await MentionAsync(crew.Client, thread.Id, $"@{crew.Host.Slug} @{crew.Researcher.Slug} @{crew.Writer.Slug} go");
        await WaitUntilAsync(() => Task.FromResult(faults.Crashed), "the simulated crash");

        // Another server on the same database takes the task over once the dead one's lease expired.
        await using var second = Create(models, [Deploy()], new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client = await LoginAsync(second);
        await WaitForRunAsync(client, submitted.RunId!.Value, RunStatus.Completed);
        await WaitUntilAsync(async () =>
        {
            using var scope = second.Services.CreateScope();
            var task = await scope.ServiceProvider.GetRequiredService<IDurableStorage>().GetTaskAsync(faults.Tasks.Single(), Ct);
            return task is { Status: DurableTaskStatus.Completed };
        }, "the mention task to complete");

        var entries = (await EntriesAsync(client, thread.Id, "?limit=200")).Items;
        entries.Count(e => e.Type == EntryTypes.GuestTurn).ShouldBe(2);
        entries.Where(e => e.Type == EntryTypes.GuestMessage).Select(Text).ShouldBe(["Sources.", "Draft."], ignoreOrder: true);
        entries.Count(e => e.Type == EntryTypes.AssistantMessage).ShouldBe(1);
        await using var db = second.CreateDbContext();
        (await db.Threads.CountAsync(t => t.ParentThreadId == thread.Id, Ct)).ShouldBe(2);
        (await db.Runs.CountAsync(r => r.Origin == RunOrigin.Mention, Ct)).ShouldBe(2);
        (await db.Runs.CountAsync(r => r.ThreadId == thread.Id, Ct)).ShouldBe(1);
        (await db.ThreadGuests.Where(g => g.ThreadId == thread.Id).SumAsync(g => g.TurnCount, Ct)).ShouldBe(2);
        (await db.Notifications.CountAsync(n => n.Kind == NotificationKind.GuestReplied, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task A_guest_queued_behind_its_busy_thread_and_then_cancelled_ends_as_cancelled()
    {
        OtomoAppFactory? app = null;
        HttpClient? client = null;
        Guid guestThreadId = default;
        MentionHooks? faults = null;
        faults = new MentionHooks
        {
            // The second mention was routed while its guest was idle; before its task queues the prompt, the user writes in
            // the guest's thread.
            HookWhen = b => b.Guard is { } guard && faults!.Tasks.Count == 2 && guard.TaskId == faults.Tasks[1],
            Hook = async () => await SubmitAsync(client!, guestThreadId, "deploy now"),
        };
        var crew = await SetUpAsync(faults: faults);
        await using var _ = app = crew.App;
        client = crew.Client;
        crew.Scripts.Script("researcher", Turns.Text("First."), Turns.Tool("deploy"), Turns.Text("deployed"));
        var thread = await CreateThreadAsync(client, crew.Host.Id, "Queue");
        await MentionAsync(client, thread.Id, $"@{crew.Researcher.Slug} first");
        await WaitForGuestMessagesAsync(client, thread.Id, 1);
        await using (var db = app.CreateDbContext())
        {
            guestThreadId = (await db.ThreadGuests.AsNoTracking().SingleAsync(g => g.ThreadId == thread.Id, Ct)).GuestThreadId;
        }

        var second = await MentionAsync(client, thread.Id, $"@{crew.Researcher.Slug} second");
        second.GuestTurns!.Count.ShouldBe(1);
        await PendingRequestAsync(app, crew.Researcher.Id);
        // The guest's run waits in the guest thread's queue behind the run that waits for approval.
        var turns = Array.Empty<EntryDto>();
        await WaitUntilAsync(async () => (turns = [.. await EntriesOfAsync(client, thread.Id, EntryTypes.GuestTurn)]).Length == 2, "the second guest turn");
        var queuedRun = turns[1].Payload.GetProperty("guestRunId").GetGuid();
        (await WaitForRunAsync(client, queuedRun, RunStatus.Queued)).ThreadId.ShouldBe(guestThreadId);

        (await client.PostAsync($"/api/runs/{queuedRun}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var messages = await WaitForGuestMessagesAsync(client, thread.Id, 2);
        Status(messages[1]).ShouldBe("Cancelled");
        await WaitForRunAsync(client, queuedRun, RunStatus.Cancelled);
    }

    [Fact]
    public async Task A_guest_disabled_before_start_ends_as_failed()
    {
        OtomoAppFactory? app = null;
        Guid writer = default;
        var faults = new MentionHooks
        {
            // Routed while Writer is enabled; disabled before the mention task starts.
            HookWhen = b => b.Ops.OfType<InsertTaskOp>().Any(o => o.Task.Kind == MentionTaskDefinition.Kind),
            Hook = async () =>
            {
                await using var db = app!.CreateDbContext();
                await db.Agents.IgnoreQueryFilters().Where(a => a.Id == writer).ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false), Ct);
            },
        };
        var crew = await SetUpAsync(faults: faults);
        await using var _ = app = crew.App;
        writer = crew.Writer.Id;
        crew.Scripts.Script("researcher", Turns.Text("Here."));
        var thread = await CreateThreadAsync(crew.Client, crew.Host.Id);

        var submitted = await MentionAsync(crew.Client, thread.Id, $"@{crew.Researcher.Slug} @{crew.Writer.Slug} both of you");
        submitted.GuestTurns!.Count.ShouldBe(2);
        var messages = await WaitForGuestMessagesAsync(crew.Client, thread.Id, 2);
        var failed = messages.Single(m => GuestAgent(m) == writer);
        Status(failed).ShouldBe("Failed");
        failed.Payload.GetProperty("error").GetProperty("code").GetString().ShouldBe("agent_disabled");
        Status(messages.Single(m => GuestAgent(m) == crew.Researcher.Id)).ShouldBe("Completed");
        // No thread was made for the disabled guest, and its failure has no guest.turn.
        (await EntriesOfAsync(crew.Client, thread.Id, EntryTypes.GuestTurn)).Select(GuestAgent).ShouldBe([crew.Researcher.Id]);
        await using var db = app.CreateDbContext();
        (await db.ThreadGuests.CountAsync(g => g.AgentId == writer, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Stop_during_finish_leaves_no_host_run_running()
    {
        OtomoAppFactory? app = null;
        HttpClient? client = null;
        Guid threadId = default;
        Task<HttpResponseMessage>? stop = null;
        var faults = new MentionHooks
        {
            // finish is about to start the host run: the user presses stop.
            HookWhen = b => b.Ops.OfType<InsertSubmissionOp>().Any(o => o.Submission.Type == SubmissionTypes.HostResume),
            Hook = async () =>
            {
                stop = client!.PostAsync($"/api/threads/{threadId}/stop", null, Ct);
                using var scope = app!.Services.CreateScope();
                var storage = scope.ServiceProvider.GetRequiredService<IDurableStorage>();
                await WaitUntilAsync(async () =>
                    (await storage.ListTasksAsync(new TaskQuery(ConversationId: threadId), Ct)).Any(t => t.Kind == MentionTaskDefinition.Kind && t.CancelRequested),
                    "the stop to reach the mention task");
            },
        };
        var crew = await SetUpAsync(faults: faults);
        await using var _ = app = crew.App;
        client = crew.Client;
        // Left running, the host would wait for approval.
        crew.Scripts.Script("host", Turns.Tool("deploy"), Turns.Text("done"));
        crew.Scripts.Script("writer", Turns.Text("Draft."));
        var thread = await CreateThreadAsync(client, crew.Host.Id);
        threadId = thread.Id;

        var submitted = await MentionAsync(client, thread.Id, $"@{crew.Host.Slug} @{crew.Writer.Slug} go");
        await WaitUntilAsync(() => Task.FromResult(stop is not null), "the stop");
        (await stop!).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var hostRun = await WaitForRunAsync(client, submitted.RunId!.Value, r => r.Status is RunStatus.Cancelled or RunStatus.Completed or RunStatus.Failed);
        hostRun.Status.ShouldBe(RunStatus.Cancelled);
        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(r => r.ThreadId == thread.Id && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running
            || r.Status == RunStatus.WaitingForInput), Ct)).ShouldBe(0);
        (await db.InputRequests.CountAsync(r => r.Status == InputRequestStatus.Pending, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Stop_closes_every_guest_turn_and_cancels_the_deferred_host_run()
    {
        var crew = await SetUpAsync();
        await using var app = crew.App;
        var client = crew.Client;
        crew.Scripts.Script("researcher", Turns.Tool("deploy"), Turns.Text("deployed"));
        crew.Scripts.Script("writer", Turns.Text("Draft."));
        var thread = await CreateThreadAsync(client, crew.Host.Id);

        var submitted = await MentionAsync(client, thread.Id, $"@{crew.Host.Slug} @{crew.Researcher.Slug} @{crew.Writer.Slug} go");
        await PendingRequestAsync(app, crew.Researcher.Id);
        await WaitForGuestMessagesAsync(client, thread.Id, 1);
        (await client.PostAsync($"/api/threads/{thread.Id}/stop", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var messages = await WaitForGuestMessagesAsync(client, thread.Id, 2);
        messages.Select(m => (GuestAgent(m), Status(m))).ShouldBe([(crew.Writer.Id, "Completed"), (crew.Researcher.Id, "Cancelled")]);
        (await EntriesOfAsync(client, thread.Id, EntryTypes.GuestTurn)).Select(GuestAgent).ShouldBe([crew.Researcher.Id, crew.Writer.Id], ignoreOrder: true);
        (await WaitForRunAsync(client, submitted.RunId!.Value, RunStatus.Cancelled)).Status.ShouldBe(RunStatus.Cancelled);
        await using var db = app.CreateDbContext();
        var guestRun = await db.Runs.AsNoTracking().SingleAsync(r => r.AgentId == crew.Researcher.Id, Ct);
        await WaitForRunAsync(client, guestRun.Id, RunStatus.Cancelled);
        // Nothing of the thread runs any more, so it can be deleted.
        await WaitUntilAsync(async () => (await client.DeleteAsync($"/api/threads/{thread.Id}", Ct)).StatusCode == HttpStatusCode.NoContent, "the delete");
    }

    [Fact]
    public async Task Two_racing_mentions_of_one_guest_make_one_guest_thread()
    {
        var secondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        var faults = new MentionHooks
        {
            // The first task's guest thread waits until the second task tries to make one too.
            HookWhen = b => b.Ops.OfType<ProjectOp>().Any(o => o.Change is ThreadGuestAdded),
            Hook = () => secondArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct),
        };
        var guard = new GuestThreadArrivals(faults, () =>
        {
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                secondArrived.TrySetResult();
            }
        });
        var crew = await SetUpAsync(faults: guard);
        await using var app = crew.App;
        crew.Scripts.Script("researcher", Turns.Text("One."), Turns.Text("Two."));
        var thread = await CreateThreadAsync(crew.Client, crew.Host.Id);

        (await MentionAsync(crew.Client, thread.Id, $"@{crew.Researcher.Slug} one")).GuestTurns!.Count.ShouldBe(1);
        await WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref arrivals) == 1), "the first guest thread commit");
        (await MentionAsync(crew.Client, thread.Id, $"@{crew.Researcher.Slug} two")).GuestTurns!.Count.ShouldBe(1);

        (await WaitForGuestMessagesAsync(crew.Client, thread.Id, 2)).ShouldAllBe(m => Status(m) == "Completed");
        await using var db = app.CreateDbContext();
        (await db.Threads.CountAsync(t => t.ParentThreadId == thread.Id, Ct)).ShouldBe(1);
        (await db.ThreadGuests.AsNoTracking().SingleAsync(g => g.ThreadId == thread.Id, Ct)).TurnCount.ShouldBe(2);
        (await db.Runs.CountAsync(r => r.Origin == RunOrigin.Mention, Ct)).ShouldBe(2);
    }

    /// <summary>Counts commits that add a guest thread before handing them to <paramref name="inner"/>.</summary>
    private sealed class GuestThreadArrivals(IDurableFaultInjector inner, Action arrived) : IDurableFaultInjector
    {
        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct)
        {
            if (batch.Ops.OfType<ProjectOp>().Any(o => o.Change is ThreadGuestAdded))
            {
                arrived();
            }
            return inner.BeforeCommitAsync(batch, ct);
        }

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => inner.AfterCommitAsync(batch, ct);

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => inner.MidPhaseAsync(taskId, phase, ct);
    }

    [Fact]
    public async Task A_guests_approval_is_in_the_inbox_with_the_host_conversation()
    {
        var crew = await SetUpAsync();
        await using var app = crew.App;
        var client = crew.Client;
        crew.Scripts.Script("researcher", Turns.Tool("deploy"), Turns.Text("Deployed it."));
        var thread = await CreateThreadAsync(client, crew.Host.Id, "Release");

        await MentionAsync(client, thread.Id, $"@{crew.Researcher.Slug} deploy please");
        var requestId = await PendingRequestAsync(app, crew.Researcher.Id);
        var page = await client.GetFromJsonAsync<CursorPage<InputRequestDto>>("/api/input-requests?status=Pending", OtomoJson.Options, Ct);
        var request = page!.Items.Single(r => r.Id == requestId);
        request.AgentName.ShouldBe("Researcher");
        request.HostThread.ShouldBe(new InputRequestHostThreadDto(thread.Id, "Release", "Host"));

        // While the guest waits, the host thread shows its turn as active.
        var waiting = (await client.GetFromJsonAsync<ThreadDetailDto>($"/api/threads/{thread.Id}", OtomoJson.Options, Ct))!;
        var turn = waiting.ActiveGuestTurns!.Single();
        turn.AgentId.ShouldBe(crew.Researcher.Id);
        (await WaitForRunAsync(client, turn.RunId, RunStatus.WaitingForInput)).ThreadId.ShouldBe(turn.GuestThreadId);

        var answer = await client.PostAsJsonAsync($"/api/input-requests/{requestId}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
        var message = (await WaitForGuestMessagesAsync(client, thread.Id, 1)).Single();
        (Status(message), Text(message)).ShouldBe(("Completed", "Deployed it."));

        // A request in an ordinary thread has no host thread.
        crew.Scripts.Script("host", Turns.Tool("deploy"), Turns.Text("ok"));
        var own = await CreateThreadAsync(client, crew.Host.Id);
        await SubmitAsync(client, own.Id, "deploy");
        var hostRequest = await PendingRequestAsync(app, crew.Host.Id);
        (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{hostRequest}", OtomoJson.Options, Ct))!.HostThread.ShouldBeNull();
    }
}
