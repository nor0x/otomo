using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// BR-03 with spec 07's replay rules: the server dies while a browser tool runs; the server that takes over does not
/// replay an <c>Interrupted</c> action (<c>browser_click</c>) and reruns a <c>Safe</c> one (<c>browser_navigate</c>).
/// </summary>
public sealed class BrowserToolCrashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CrashAfterToolExecution : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) =>
            phase == "execute" && Interlocked.Exchange(ref _fired, 1) == 0 ? throw new DurableCrashException("killed during a browser tool") : default;
    }

    [Theory]
    [InlineData("browser_click", "act", false)]
    [InlineData("browser_navigate", "navigate", true)]
    public async Task A_browser_tool_killed_mid_call_follows_its_replay_rule(string tool, string op, bool rerun)
    {
        var models = new ScriptedModels();
        object args = tool == "browser_click" ? new { @ref = "e3" } : new { url = "https://example.com/" };
        models.Script(Turns.Tool(tool, args), Turns.Text("Recovered."));
        var faults = new CrashAfterToolExecution();

        await using var first = SandboxTestApp.Create(models);
        first.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(faults);
        var client = await first.AuthenticatedClientAsync();
        await AddConnectionAsync(first);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with { Browser = new BrowserSettings { Mode = BrowserMode.Headless } }, "Surfer");
        Guid sandboxId;
        await using (var db = first.CreateDbContext())
        {
            sandboxId = (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value;
        }
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "browse");
        await WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");
        first.Provider().Session(sandboxId).Browser.Calls.Count(c => c.Op == op).ShouldBe(1);

        await using var second = SandboxTestApp.Create(models, new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
            .EnsureSuccessStatusCode();
        var run = await WaitForRunAsync(client2, submitted.RunId, RunStatus.Completed);

        var result = (await EntriesAsync(client2, thread.Id)).Items.Single(e => e.Type == EntryTypes.ToolResult).Payload;
        var replayed = second.Provider().Session(sandboxId).Browser.Calls.Count(c => c.Op == op);
        if (rerun)
        {
            replayed.ShouldBe(1);
            result.GetProperty("status").GetString().ShouldBe(nameof(ToolResultStatus.Ok));
            run.ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Succeeded);
        }
        else
        {
            replayed.ShouldBe(0);
            result.GetProperty("status").GetString().ShouldBe(nameof(ToolResultStatus.Interrupted));
            run.ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Interrupted);
        }
    }
}
