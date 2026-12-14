using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Browser;
using Otomo.Runtime.Tools.Browser;
using Otomo.Sandbox;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>BR-04: the driver lease (spec 10 §6.1, D17): takeover, hand back, idle release and <c>browser.lease</c> events.</summary>
public sealed class BrowserLeaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class RecordingEvents : IEventPublisher
    {
        public ConcurrentQueue<(string Topic, string Type, object Data)> Events { get; } = new();

        public ValueTask PublishAsync(string topic, string type, object data, CancellationToken ct)
        {
            Events.Enqueue((topic, type, data));
            return ValueTask.CompletedTask;
        }

        public List<BrowserLeaseEventData> Leases => [.. Events.Where(e => e.Type == BrowserLeaseEvents.Changed).Select(e => (BrowserLeaseEventData)e.Data)];
    }

    private static (BrowserLeaseService Leases, RecordingEvents Events, FakeTimeProvider Clock) Create()
    {
        var events = new RecordingEvents();
        var services = new ServiceCollection().AddSingleton<IEventPublisher>(events).BuildServiceProvider();
        var clock = TestClock.Create();
        return (new BrowserLeaseService(clock, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BrowserLeaseService>.Instance), events, clock);
    }

    [Fact]
    public async Task The_agent_holds_the_lease_only_while_its_calls_run()
    {
        var (leases, events, _) = Create();
        var agent = Guid.CreateVersion7();
        leases.Get(agent).ShouldBe(BrowserLease.Free);

        var first = (await leases.TryAcquireForAgentAsync(agent, Ct)).ShouldNotBeNull();
        var second = (await leases.TryAcquireForAgentAsync(agent, Ct)).ShouldNotBeNull();
        leases.Get(agent).Driver.ShouldBe(BrowserDriver.Agent);
        await first.DisposeAsync();
        await first.DisposeAsync();
        leases.Get(agent).Driver.ShouldBe(BrowserDriver.Agent);
        await second.DisposeAsync();
        leases.Get(agent).Driver.ShouldBe(BrowserDriver.None);

        // One event per change of driver, on the agent's topic.
        events.Leases.Select(e => e.Driver).ShouldBe([BrowserDriver.Agent, BrowserDriver.None]);
        events.Events.ShouldAllBe(e => e.Topic == RuntimeTopics.Agent(agent));
    }

    [Fact]
    public async Task While_the_user_drives_agent_calls_get_no_lease_until_control_is_given_back()
    {
        var (leases, events, clock) = Create();
        var agent = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();

        var lease = await leases.TakeOverAsync(agent, user, Ct);
        (lease.Driver, lease.UserId, lease.Since).ShouldBe((BrowserDriver.User, user, clock.GetUtcNow()));
        (await leases.TryAcquireForAgentAsync(agent, Ct)).ShouldBeNull();
        leases.IsHeldBy(agent, user).ShouldBeTrue();
        leases.IsHeldBy(agent, other).ShouldBeFalse();
        leases.IsHeldBy(Guid.CreateVersion7(), user).ShouldBeFalse();

        // Only the holder gives it back.
        (await leases.GiveBackAsync(agent, other, Ct)).ShouldBeFalse();
        (await leases.GiveBackAsync(agent, user, Ct)).ShouldBeTrue();
        leases.Get(agent).ShouldBe(BrowserLease.Free);
        (await leases.GiveBackAsync(agent, user, Ct)).ShouldBeFalse();
        await using (var call = await leases.TryAcquireForAgentAsync(agent, Ct))
        {
            call.ShouldNotBeNull();
        }

        events.Leases.Select(e => (e.Driver, e.UserId)).ShouldBe(
        [
            (BrowserDriver.User, user), (BrowserDriver.None, null), (BrowserDriver.Agent, null), (BrowserDriver.None, null),
        ]);
    }

    [Fact]
    public async Task The_user_wins_over_a_running_agent_call_and_another_user_can_take_over()
    {
        var (leases, _, _) = Create();
        var agent = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var running = (await leases.TryAcquireForAgentAsync(agent, Ct)).ShouldNotBeNull();

        await leases.TakeOverAsync(agent, user, Ct);
        leases.Get(agent).Driver.ShouldBe(BrowserDriver.User);
        // The call that was already running ends without taking the lease back.
        await running.DisposeAsync();
        leases.Get(agent).UserId.ShouldBe(user);

        await leases.TakeOverAsync(agent, other, Ct);
        leases.IsHeldBy(agent, other).ShouldBeTrue();
        leases.IsHeldBy(agent, user).ShouldBeFalse();
    }

    [Fact]
    public async Task Ten_idle_minutes_give_control_back_with_a_notice_and_input_postpones_it()
    {
        var (leases, events, clock) = Create();
        leases.IdleTimeout.ShouldBe(TimeSpan.FromMinutes(10));
        var agent = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        await leases.TakeOverAsync(agent, user, Ct);

        clock.Advance(TimeSpan.FromMinutes(6));
        leases.Touch(agent, user);
        clock.Advance(TimeSpan.FromMinutes(6));
        leases.IsHeldBy(agent, user).ShouldBeTrue("input 6 minutes ago keeps the lease");
        // Input of others does not count.
        leases.Touch(agent, Guid.CreateVersion7());
        clock.Advance(TimeSpan.FromMinutes(4));

        await RuntimeFixture.WaitUntilAsync(() => !leases.IsHeldBy(agent, user), "the idle release");
        leases.Get(agent).ShouldBe(BrowserLease.Free);
        await RuntimeFixture.WaitUntilAsync(() => events.Leases.Count == 2, "the release event");
        var notice = events.Leases[^1];
        (notice.Driver, notice.Reason).ShouldBe((BrowserDriver.None, BrowserLeaseEvents.IdleReason));
        (await leases.TryAcquireForAgentAsync(agent, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Giving_back_stops_the_idle_clock()
    {
        var (leases, events, clock) = Create();
        var agent = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        await leases.TakeOverAsync(agent, user, Ct);
        await leases.GiveBackAsync(agent, user, Ct);
        await leases.TakeOverAsync(agent, user, Ct);
        clock.Advance(TimeSpan.FromMinutes(9));
        await leases.TakeOverAsync(agent, user, Ct); // taking over again counts as activity
        clock.Advance(TimeSpan.FromMinutes(9));
        leases.IsHeldBy(agent, user).ShouldBeTrue();
        events.Leases.ShouldNotContain(e => e.Reason == BrowserLeaseEvents.IdleReason);
    }

    [Fact]
    public async Task Leases_live_in_memory_so_a_new_server_starts_with_none()
    {
        var (first, _, _) = Create();
        var agent = Guid.CreateVersion7();
        await first.TakeOverAsync(agent, Guid.CreateVersion7(), Ct);
        var (restarted, _, _) = Create();
        restarted.Get(agent).ShouldBe(BrowserLease.Free);
    }

    [Fact]
    public async Task Agent_browser_tools_fail_with_browser_taken_over_while_the_user_drives()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(services =>
        {
            services.AddSingleton<IRuntimeEnvironment, SandboxToolTests.SandboxEnvironment>();
            services.AddSingleton<ISandboxManager>(sandboxes);
            services.AddSingleton<IFileService>(new BrowserToolTests.MemoryFiles());
        });
        var agent = f.CreateAgent(new AgentConfig
        {
            Sandbox = new SandboxSettings { Enabled = true },
            Browser = new BrowserSettings { Mode = BrowserMode.Headful },
        });
        var leases = f.Services.GetRequiredService<IBrowserLeaseService>();
        var user = Guid.CreateVersion7();
        await leases.TakeOverAsync(agent.Id, user, Ct);

        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("browser_navigate", new { url = "https://example.com/" }), ("browser_snapshot", new { })), Turns.Text("waiting"));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "go")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);

        var results = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Select(e => e.Payload<ToolResultPayload>()).ToList();
        results.Count.ShouldBe(2);
        results.ShouldAllBe(r => r.Status == ToolResultStatus.Error);
        results.ShouldAllBe(r => r.Content.Single().Text == "Error (browser_taken_over): " + BrowserTool.TakenOverMessage);
        BrowserTool.TakenOverMessage.ShouldBe("The user has taken control of the browser. Use ask_user if you need to wait for them to hand it back.");
        // Nothing reached the browser.
        sandboxes.For(agent.Id).Browser.Calls.ShouldBeEmpty();

        await leases.GiveBackAsync(agent.Id, user, Ct);
        var again = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("browser_snapshot", new { })), Turns.Text("done"));
        (await f.WaitForEndAsync((await f.SubmitAsync(again, "go")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.EntriesAsync(again)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>().Status.ShouldBe(ToolResultStatus.Ok);
    }
}
