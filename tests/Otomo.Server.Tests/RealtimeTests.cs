using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Server.Realtime;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-08: hub connection, topic authorization, ephemeral publishing.</summary>
public sealed class RealtimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Client_receives_events_for_its_topics_only()
    {
        await using var app = new OtomoAppFactory();
        var (http, token, _) = await app.DeviceClientAsync();
        http.Dispose();

        var ownThread = await AddThreadAsync(app, Otomo.Core.WellKnownIds.DefaultWorkspace);
        var foreignWorkspace = await AddWorkspaceAsync(app);
        var foreignThread = await AddThreadAsync(app, foreignWorkspace);

        await using var hub = Connect(app, token);
        var received = Channel.CreateUnbounded<JsonElement>();
        hub.On<JsonElement>(EventsHub.ClientMethod, e => received.Writer.TryWrite(e));
        await hub.StartAsync(Ct);

        var result = await hub.InvokeAsync<SubscribeResult>("Subscribe",
            new[] { Topics.Thread(ownThread), Topics.Thread(foreignThread), "bogus:topic" }, Ct);
        result.Accepted.ShouldBe([Topics.Thread(ownThread)]);
        result.Rejected.ShouldBe([Topics.Thread(foreignThread), "bogus:topic"], ignoreOrder: true);

        await PublishAsync(app, Topics.Thread(foreignThread), "thread.updated", new { n = 1 });
        await PublishAsync(app, Topics.Thread(ownThread), "thread.updated", new { n = 2 });
        await PublishAsync(app, Topics.Workspace, "agent.status", new { n = 3 });

        var first = await ReadAsync(received);
        first.GetProperty("topic").GetString().ShouldBe(Topics.Thread(ownThread));
        first.GetProperty("type").GetString().ShouldBe("thread.updated");
        first.GetProperty("data").GetProperty("n").GetInt32().ShouldBe(2);
        first.GetProperty("id").GetGuid().ShouldNotBe(Guid.Empty);

        var second = await ReadAsync(received);
        second.GetProperty("topic").GetString().ShouldBe(Topics.Workspace);
        received.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Durable_outbox_events_and_streaming_deltas_reach_subscribers()
    {
        await using var app = new OtomoAppFactory();
        var (http, token, _) = await app.DeviceClientAsync();
        http.Dispose();
        var thread = await AddThreadAsync(app, Otomo.Core.WellKnownIds.DefaultWorkspace);
        await using var hub = Connect(app, token);
        var received = Channel.CreateUnbounded<JsonElement>();
        hub.On<JsonElement>(EventsHub.ClientMethod, e => received.Writer.TryWrite(e));
        await hub.StartAsync(Ct);
        await hub.InvokeAsync<SubscribeResult>("Subscribe", new[] { Topics.Thread(thread) }, Ct);

        var harness = app.Services.GetRequiredService<DurableHarness>();
        await harness.CommitAsync(tx =>
        {
            tx.Emit(Topics.Thread(thread), "entry.appended", new { threadId = thread, seq = 1 });
            tx.Emit(Topics.Workspace, "thread.updated", new { threadId = thread });
        }, Ct);

        var first = await ReadAsync(received);
        (first.GetProperty("type").GetString(), first.GetProperty("data").GetProperty("seq").GetInt32()).ShouldBe(("entry.appended", 1));
        (await ReadAsync(received)).GetProperty("type").GetString().ShouldBe("thread.updated");
        await TestWait.UntilAsync(async () => (await app.Services.GetRequiredService<IDurableStorage>().ReadOutboxAsync(0, 10, Ct)).Count == 0);

        await app.Services.GetRequiredService<IEphemeralSink>().PublishDeltaAsync(thread, 7, new { text = "Hel" }, Ct);
        var delta = await ReadAsync(received);
        delta.GetProperty("type").GetString().ShouldBe("entry.delta");
        var data = delta.GetProperty("data");
        (data.GetProperty("threadId").GetGuid(), data.GetProperty("seq").GetInt64(), data.GetProperty("text").GetString()).ShouldBe((thread, 7L, "Hel"));
    }

    [Fact]
    public async Task Unauthenticated_connection_is_refused()
    {
        await using var app = new OtomoAppFactory();
        using (await app.AuthenticatedClientAsync()) { }
        await using var hub = Connect(app, "otd_not-a-real-token");
        await Should.ThrowAsync<Exception>(() => hub.StartAsync(Ct));
    }

    internal static HubConnection Connect(OtomoAppFactory app, string token) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, EventsHub.Path), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) =>
                {
                    var uri = new UriBuilder(context.Uri) { Scheme = "ws", Query = "access_token=" + Uri.EscapeDataString(token) }.Uri;
                    return await app.Server.CreateWebSocketClient().ConnectAsync(uri, ct);
                };
            })
            .Build();

    private static async Task<JsonElement> ReadAsync(Channel<JsonElement> channel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return await channel.Reader.ReadAsync(timeout.Token);
    }

    private static async Task PublishAsync(OtomoAppFactory app, string topic, string type, object data)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventPublisher>().PublishAsync(topic, type, data, Ct);
    }

    private static async Task<Guid> AddWorkspaceAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        var workspace = new Workspace { Slug = Guid.NewGuid().ToString("N")[..12] };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(Ct);
        return workspace.Id;
    }

    private static async Task<Guid> AddThreadAsync(OtomoAppFactory app, Guid workspaceId)
    {
        await using var db = app.CreateDbContext(new FixedWorkspaceContext(workspaceId));
        var agent = new Agent { Name = "Researcher", Slug = "researcher-" + Guid.NewGuid().ToString("N")[..6] };
        var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = new AgentConfig() };
        agent.CurrentVersionId = version.Id;
        db.Agents.Add(agent);
        await db.SaveChangesAsync(Ct);
        db.AgentVersions.Add(version);
        var thread = new AgentThread { AgentId = agent.Id, Title = "Hello" };
        db.Threads.Add(thread);
        await db.SaveChangesAsync(Ct);
        return thread.Id;
    }
}
