using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Tools;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// RT-07: the server dies while a tool runs (after its intent commit, before its result commit) on SQLite; a second server
/// on the same data folder takes over once the lease has expired. An <c>Interrupted</c> tool is not run again and gets an
/// interrupted result; a <c>Safe</c> one runs again.
/// </summary>
public sealed class ToolCrashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Crashes once, after the <c>execute</c> phase of a tool task returned and before its outcome is committed.</summary>
    private sealed class CrashAfterToolExecution : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) =>
            phase == "execute" && Interlocked.Exchange(ref _fired, 1) == 0 ? throw new DurableCrashException("killed during a tool") : default;
    }

    [Theory]
    [InlineData(ToolReplay.Interrupted)]
    [InlineData(ToolReplay.Safe)]
    public async Task A_tool_killed_mid_execution_is_interrupted_or_rerun_by_its_replay_rule(ToolReplay replay)
    {
        var executions = 0;
        var models = new ScriptedModels();
        models.Script(Turns.Tool("deploy", new { target = "prod" }), Turns.Text("Recovered."));
        var tool = new LambdaTool("deploy", (_, _) =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.FromResult(ToolResult.Text("deployed"));
        }, replay: replay);
        var faults = new CrashAfterToolExecution();

        await using var first = Create(models, [tool]);
        first.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(faults);
        var (client, agentId) = await SetUpAsync(first);
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "ship it");
        await WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");
        executions.ShouldBe(1);

        // Another server process on the same database; its clock is past the dead process's lease.
        await using var second = Create(models, [tool], new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
            .EnsureSuccessStatusCode();
        var run = await WaitForRunAsync(client2, submitted.RunId, RunStatus.Completed);

        var entries = (await EntriesAsync(client2, thread.Id)).Items;
        entries.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, entries.Count).Select(i => (long)i));
        var result = entries.Single(e => e.Type == EntryTypes.ToolResult).Payload;
        var call = run.ToolCalls!.Single();
        if (replay == ToolReplay.Interrupted)
        {
            executions.ShouldBe(1);
            result.GetProperty("status").GetString().ShouldBe(nameof(ToolResultStatus.Interrupted));
            call.Status.ShouldBe(ToolCallStatus.Interrupted);
        }
        else
        {
            executions.ShouldBe(2);
            result.GetProperty("status").GetString().ShouldBe(nameof(ToolResultStatus.Ok));
            call.Status.ShouldBe(ToolCallStatus.Succeeded);
        }
        entries[^1].Payload.GetProperty("text").GetString().ShouldBe("Recovered.");
        var seen = models.For(ModelId).Requests[^1].Messages.SelectMany(m => m.Contents)
            .OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!;
        seen.ShouldContain(replay == ToolReplay.Interrupted ? "[interrupted]" : "deployed");
    }
}
