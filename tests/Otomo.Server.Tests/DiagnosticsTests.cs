using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Durable;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>DH-12: the durable task diagnostics endpoints.</summary>
public sealed class DiagnosticsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public sealed record WaitState(string? Note = null);

    public sealed class WaitingTask : TaskDefinition<WaitState>
    {
        public static readonly SignalDefinition<string> Go = new("go");

        public override string Name => "test.waiting";
        public override string InitialPhase => "wait";
        public override IReadOnlyDictionary<string, PhaseHandler<WaitState>> Phases { get; } = new Dictionary<string, PhaseHandler<WaitState>>
        {
            ["wait"] = (ctx, _) => Task.FromResult(PhaseOutcome<WaitState>.Sleep("done", ctx.State, null, Go.Wait("go"))),
            ["done"] = (ctx, _) => Task.FromResult(PhaseOutcome<WaitState>.Complete(ctx.State)),
        };
    }

    [Fact]
    public async Task Lists_open_tasks_and_cancels_them()
    {
        await using var app = new OtomoAppFactory { ExtraServices = s => s.AddDurableTask<WaitingTask, WaitState>() };
        using var client = await app.AuthenticatedClientAsync();
        var harness = app.Services.GetRequiredService<DurableHarness>();
        var definition = app.Services.GetRequiredService<WaitingTask>();
        var first = await harness.StartTaskAsync(definition, new WaitState(), null, Ct);
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await harness.StartTaskAsync(definition, new WaitState(), null, Ct);
        await TestWait.UntilAsync(async () => (await harness.GetTaskAsync(second, Ct))?.Status == DurableTaskStatus.Sleeping
            && (await harness.GetTaskAsync(first, Ct))?.Status == DurableTaskStatus.Sleeping);

        var page = await client.GetFromJsonAsync<CursorPage<DurableTaskDto>>("/api/diagnostics/tasks?limit=1", Json, Ct);
        page!.Items.Single().Id.ShouldBe(first);
        page.Items[0].Kind.ShouldBe("test.waiting");
        page.Items[0].Status.ShouldBe(DurableTaskStatus.Sleeping);
        page.Items[0].Phase.ShouldBe("done");
        var next = await client.GetFromJsonAsync<CursorPage<DurableTaskDto>>($"/api/diagnostics/tasks?limit=1&cursor={page.NextCursor}", Json, Ct);
        next!.Items.Single().Id.ShouldBe(second);
        next.NextCursor.ShouldBeNull();

        var cancel = await client.PostAsJsonAsync($"/api/diagnostics/tasks/{first}/cancel", new CancelTaskRequest("Stuck."), Ct);
        cancel.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await TestWait.UntilAsync(async () => (await harness.GetTaskAsync(first, Ct))!.Status == DurableTaskStatus.Cancelled);
        (await harness.GetTaskAsync(first, Ct))!.Error!.Message.ShouldBe("Stuck.");

        await (await client.PostAsJsonAsync($"/api/diagnostics/tasks/{first}/cancel", new CancelTaskRequest(null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "task_finished");
        await (await client.PostAsJsonAsync($"/api/diagnostics/tasks/{Guid.CreateVersion7()}/cancel", new CancelTaskRequest(null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "task_not_found");
        (await client.GetFromJsonAsync<CursorPage<DurableTaskDto>>("/api/diagnostics/tasks", Json, Ct))!.Items.Select(t => t.Id).ShouldBe([second]);
    }

    [Fact]
    public async Task Diagnostics_need_authentication()
    {
        await using var app = new OtomoAppFactory();
        using (await app.AuthenticatedClientAsync()) { }
        using var anonymous = app.CreateWebClient();
        (await anonymous.GetAsync("/api/diagnostics/tasks", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}

internal static class TestWait
{
    public static async Task UntilAsync(Func<Task<bool>> condition, int timeoutMs = 10_000)
    {
        var started = Environment.TickCount64;
        while (!await condition())
        {
            if (Environment.TickCount64 - started > timeoutMs)
            {
                throw new TimeoutException("The condition did not become true in time.");
            }
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
