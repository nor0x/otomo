using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Persistence;
using Shouldly;

namespace Otomo.Durable.Tests;

/// <summary>
/// Spec 07 §10 property-style test: random interleavings of submissions (with retries), signals and cancellations.
/// Invariants: every submission is processed once, no task is both completed and aborted, entry sequences are gapless.
/// </summary>
public sealed class InterleavingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SignalDefinition<string> Steer = new("steer");

    private sealed class Router(TaskDefinition<Counter> chat) : ISubmissionRouter
    {
        public async ValueTask<RouteDecision> RouteAsync(SubmissionContext ctx, CancellationToken ct)
        {
            ctx.Tx.AppendEntry(ctx.ConversationId, "user", new JsonObject { ["requestId"] = ctx.Submission.RequestId });
            var active = await ctx.Reader.ListTasksAsync(new TaskQuery(NonTerminalOnly: true, ConversationId: ctx.ConversationId), ct);
            if (active.Count > 0)
            {
                ctx.Tx.Signal(active[0].Id, Steer, ctx.Submission.Id.ToString(), ctx.Submission.RequestId);
                return new RouteDecision.Attached(active[0].Id);
            }
            return new RouteDecision.StartTask(ctx.Tx.StartTask(chat, new Counter(), new StartTaskOptions(ConversationId: ctx.ConversationId)));
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public async Task Random_interleavings_keep_the_invariants(bool sqlite, int seed)
    {
        await using var db = sqlite ? await EfStorageDatabase.CreateAsync(DatabaseProvider.Sqlite, TimeProvider.System) : null;
        var aborts = new ConcurrentDictionary<Guid, int>();
        var completions = new ConcurrentDictionary<Guid, int>();
        TestTask<Counter>? chat = null;
        chat = new TestTask<Counter>("chat", "think", new Dictionary<string, PhaseHandler<Counter>>
        {
            ["think"] = async (ctx, ct) =>
            {
                await Task.Delay(Random.Shared.Next(0, 10), ct);
                ctx.Tx.AppendEntry(ctx.ConversationId!.Value, "assistant", new JsonObject { ["task"] = ctx.TaskId.ToString() });
                return PhaseOutcome<Counter>.Next("finish", ctx.State with { N = ctx.State.N + 1 });
            },
            ["finish"] = (ctx, _) =>
            {
                completions.AddOrUpdate(ctx.TaskId, 1, (_, n) => n + 1);
                return Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State));
            },
        }, onAbort: (ctx, _) =>
        {
            aborts.AddOrUpdate(ctx.TaskId, 1, (_, n) => n + 1);
            return default;
        });
        await using var h = new TestHarness(new TaskRegistry().Register(chat), db?.Storage,
            configure: o => o.MaxConcurrency = 4,
            services: s => s.AddSingleton<ISubmissionRouter>(new Router(chat)));
        var conversations = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).ToList();
        foreach (var c in conversations)
        {
            await h.Harness.CreateConversationAsync(c, null, Ct);
        }
        await h.StartAsync();

        var results = new ConcurrentBag<(Guid Conversation, string RequestId, SubmitResult Result)>();
        async Task ClientAsync(int client)
        {
            var random = new Random(seed * 100 + client);
            for (var i = 0; i < 25; i++)
            {
                var conversation = conversations[random.Next(conversations.Count)];
                switch (random.Next(10))
                {
                    case < 6:
                        // Request IDs repeat across clients: retries of the same submission.
                        var requestId = $"r{random.Next(30)}";
                        var result = await h.Harness.SubmitAsync(conversation, new SubmissionRequest(requestId, "message", new JsonObject()), Ct);
                        results.Add((conversation, requestId, result));
                        break;
                    case < 8:
                        var open = await h.Harness.ListTasksAsync(new TaskQuery(NonTerminalOnly: true, ConversationId: conversation), Ct);
                        if (open.Count > 0)
                        {
                            await h.Harness.SignalAsync(open[0].Id, Steer, $"extra-{client}-{i}", "x", Ct);
                        }
                        break;
                    default:
                        var tasks = await h.Harness.ListTasksAsync(new TaskQuery(ConversationId: conversation), Ct);
                        if (tasks.Count > 0)
                        {
                            await h.Harness.CancelTaskAsync(tasks[random.Next(tasks.Count)].Id, "random", Ct);
                        }
                        break;
                }
                await Task.Delay(random.Next(0, 5), Ct);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, 4).Select(c => Task.Run(() => ClientAsync(c), Ct)));

        // Everything settles.
        await TestHarness.WaitUntilAsync(async () =>
            (await h.Harness.ListTasksAsync(new TaskQuery(NonTerminalOnly: true), Ct)).Count == 0, "all tasks to finish");

        // Every submission was stored once; retries saw the same submission.
        foreach (var group in results.GroupBy(r => (r.Conversation, r.RequestId)))
        {
            group.Select(r => r.Result.SubmissionId).Distinct().Count().ShouldBe(1);
            group.Count(r => !r.Result.Duplicate).ShouldBeLessThanOrEqualTo(1);
            var stored = (await h.Storage.GetSubmissionAsync(group.Key.Conversation, group.Key.RequestId, Ct))!;
            stored.Status.ShouldBe(SubmissionStatus.Done);
            var task = (await h.Harness.GetTaskAsync(stored.TaskId!.Value, Ct))!;
            stored.Result!["status"]!.GetValue<string>().ShouldBe(task.Status.ToString());
        }

        foreach (var conversation in conversations)
        {
            // One user entry per submission, and gapless sequence numbers.
            var entries = await h.Harness.ReadEntriesAsync(conversation, 0, 10_000, Ct);
            entries.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, entries.Count).Select(i => (long)i));
            var submitted = results.Where(r => r.Conversation == conversation).Select(r => r.RequestId).Distinct().Order();
            entries.Where(e => e.Type == "user").Select(e => e.Payload["requestId"]!.GetValue<string>()).Order().ShouldBe(submitted);

            // No task both completed and aborted; each ended exactly once.
            foreach (var task in await h.Harness.ListTasksAsync(new TaskQuery(ConversationId: conversation), Ct))
            {
                // OnAbort runs once for a cancelled task and never for a completed one.
                task.Status.ShouldBeOneOf(DurableTaskStatus.Completed, DurableTaskStatus.Cancelled);
                aborts.GetValueOrDefault(task.Id).ShouldBe(task.Status == DurableTaskStatus.Cancelled ? 1 : 0, $"task {task.Id} ({task.Status})");
                (task.Status == DurableTaskStatus.Completed).ShouldBe(completions.ContainsKey(task.Id));
                entries.Count(e => e.Type == "assistant" && e.Payload["task"]!.GetValue<string>() == task.Id.ToString())
                    .ShouldBeLessThanOrEqualTo(1);
            }
        }
    }
}
