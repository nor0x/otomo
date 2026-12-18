using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-10: the <c>compact</c> phase and the compaction entry in later contexts.</summary>
public sealed class CompactionTests
{
    private static string Long(string marker) => marker + ": " + string.Join(' ', Enumerable.Repeat("lorem ipsum dolor", 100));

    [Fact]
    public async Task A_long_thread_is_compacted_and_the_next_context_starts_with_the_summary()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent(new AgentConfig
        {
            Model = new ModelSelection { Primary = RuntimeFixture.Primary },
            Context = new ContextSettings { CompactAtPercent = 50, KeepRecentTurns = 1 },
        });
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("answer alpha"), Turns.Text("answer beta"), Turns.Text("answer gamma"));
        await f.StartAsync();
        foreach (var marker in new[] { "alpha", "beta", "gamma" })
        {
            (await f.WaitForEndAsync((await f.SubmitAsync(thread, Long(marker))).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        }
        f.Models.For(RuntimeFixture.Primary).Requests[^1].Texts().ShouldContain("alpha");

        // The same thread on a model with a small window: about 1,300 tokens of history is over half of 2,000.
        f.Models.Infos[RuntimeFixture.Primary.ModelId] = new ModelInfo
        {
            ConnectionId = RuntimeFixture.ConnectionId,
            ModelId = RuntimeFixture.Primary.ModelId,
            SupportsTools = true,
            ContextWindow = 2_000,
        };
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("SUMMARY of alpha, beta and gamma."), Turns.Text("answer delta"));
        var run = (await f.SubmitAsync(thread, "delta: short question")).TaskId!.Value;
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);

        var entries = await f.EntriesAsync(thread);
        var compactionEntry = entries.OfType(EntryTypes.Compaction).Single();
        compactionEntry.RunId.ShouldBe(run);
        var compaction = compactionEntry.Payload<CompactionPayload>();
        compaction.Summary.ShouldBe("SUMMARY of alpha, beta and gamma.");
        var doc = (await f.DocAsync<CompactionDoc>(thread, ThreadDocs.Compaction))!;
        doc.EntryId.ShouldBe(compactionEntry.Id);
        doc.ReplacesThroughSeq.ShouldBe(compaction.ReplacesThroughSeq);
        compaction.ReplacesThroughSeq.ShouldBe(6); // the three earlier turns; the current one is kept

        var requests = f.Models.For(RuntimeFixture.Primary).Requests;
        var summaryRequest = requests[^2];
        summaryRequest.Streaming.ShouldBeFalse();
        summaryRequest.Texts().ShouldContain("alpha");
        summaryRequest.Texts().ShouldNotContain("delta: short question");
        f.Models.Calls.Count(c => c.Context.Purpose == ModelPurpose.Compaction).ShouldBe(1);

        var next = requests[^1];
        next.Messages[1].Text.ShouldBe("[Summary of earlier conversation]\nSUMMARY of alpha, beta and gamma.");
        next.Texts().ShouldNotContain("alpha:");
        next.Texts().ShouldNotContain("gamma:");
        next.Messages[^1].Text.ShouldBe("delta: short question");

        // Later runs keep using the summary instead of the replaced entries.
        f.Models.Infos.Clear();
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("answer epsilon"));
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "epsilon")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        var later = f.Models.For(RuntimeFixture.Primary).Requests[^1];
        later.Messages[1].Text.ShouldStartWith("[Summary of earlier conversation]");
        later.Texts().ShouldNotContain("beta:");
        later.Texts().ShouldContain("answer delta");
        f.Projected<RunFinished>().ShouldAllBe(r => r.Status == RunStatus.Completed);
    }
}
