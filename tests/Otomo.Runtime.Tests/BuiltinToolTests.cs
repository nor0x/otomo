using Otomo.Core.Entries;
using Otomo.Durable;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-11: <c>update_plan</c> end to end (the <c>wait</c> tool: <see cref="ToolTaskTests"/>; <c>web_fetch</c>: <see cref="WebFetchToolTests"/>).</summary>
public sealed class BuiltinToolTests
{
    [Fact]
    public async Task Update_plan_replaces_the_plan_doc_emits_thread_updated_and_the_next_call_sees_the_plan()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary,
            Turns.Tools(("update_plan", new { items = new object[] { new { text = "Research", status = "done" }, new { text = "Write", status = "in_progress" } } })),
            Turns.Tools(("update_plan", new { items = new object[] { new { text = "Research", status = "done" }, new { text = "Write", status = "done" }, new { text = "Review", status = "pending" } } })),
            Turns.Text("All planned."));
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "make a plan")).TaskId!.Value;
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);

        var plan = (await f.DocAsync<PlanDoc>(thread, ThreadDocs.Plan))!;
        plan.Items.Select(i => (i.Text, i.Status)).ShouldBe([("Research", PlanItemStatus.Done), ("Write", PlanItemStatus.Done), ("Review", PlanItemStatus.Pending)]);
        plan.UpdatedAt.ShouldBe(f.Clock.GetUtcNow());

        var results = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Select(e => e.Payload<ToolResultPayload>().Content.Single().Text).ToList();
        results.ShouldBe(["Plan updated: 2 items, 1 done.", "Plan updated: 3 items, 2 done."]);

        var requests = f.Models.For(RuntimeFixture.Primary).Requests;
        requests[0].Texts().ShouldNotContain("[Current plan]");
        requests[1].Texts().ShouldContain("[Current plan]\n- [x] Research\n- [~] Write (in progress)");
        requests[2].Texts().ShouldContain("- [ ] Review");

        var updates = (await f.EventsAsync()).Where(e => e.Type == RuntimeEvents.ThreadUpdated && e.Topic == RuntimeTopics.Workspace).ToList();
        updates.Count.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Invalid_plan_status_is_rejected_by_the_schema()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("update_plan", new { items = new object[] { new { text = "x", status = "started" } } })), Turns.Text("ok"));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "plan")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);

        (await f.DocAsync<PlanDoc>(thread, ThreadDocs.Plan)).ShouldBeNull();
        (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>().Content.Single().Text!
            .ShouldStartWith("Error (invalid_arguments):");
    }
}
