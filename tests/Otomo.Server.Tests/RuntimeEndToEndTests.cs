using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers.Fake;
using Otomo.Runtime.Tools;
using Otomo.Server.Realtime;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 06 §10: agent → submit → stream → tool call → result → final answer on SQLite, with the server restarted while the
/// final answer streams. The restarted server finishes the run.
/// </summary>
public sealed class RuntimeEndToEndTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_run_survives_a_server_restart_mid_stream()
    {
        var dataDir = Directory.CreateTempSubdirectory("otomo-e2e-").FullName;
        try
        {
            var lookups = 0;
            var tool = new LambdaTool("lookup", (_, _) =>
            {
                Interlocked.Increment(ref lookups);
                return ValueTask.FromResult(ToolResult.Text("The answer is 42."));
            }, risk: ToolRisk.ReadOnly);
            var models = new ScriptedModels();
            models.Script(
                Turns.Tool("lookup", new { question = "life" }),
                new ScriptedTurn { Text = ["The ", "answer ", "is ", "42."], DelayMs = 300 });
            var settings = new Dictionary<string, string?> { ["Otomo:DataDir"] = dataDir };

            Guid threadId, runId;
            var events = new ConcurrentQueue<JsonElement>();
            await using (var first = Create(models, [tool], settings))
            {
                var (client, agentId) = await SetUpAsync(first);
                var (device, token, _) = await first.DeviceClientAsync(setUp: false);
                device.Dispose();
                threadId = (await CreateThreadAsync(client, agentId)).Id;

                await using var hub = RealtimeTests.Connect(first, token);
                hub.On<JsonElement>(EventsHub.ClientMethod, e => events.Enqueue(e));
                await hub.StartAsync(Ct);
                await hub.InvokeAsync<SubscribeResult>("Subscribe", new[] { Topics.Thread(threadId) }, Ct);

                runId = (await SubmitAsync(client, threadId, "What is the answer?")).RunId;
                await WaitUntilAsync(() => Task.FromResult(events.Any(e => Type(e) == "entry.delta" && Text(e) == "The ")), "the first streamed chunk");
                // The server shuts down while the answer is still streaming. (A real host stops the scheduler before it
                // disposes services; WebApplicationFactory may not wait for that, so it is stopped here first.)
                await first.Services.GetRequiredService<DurableHarness>().StopAsync(Ct);
            }

            var seen = events.Select(Type).ToList();
            seen.ShouldContain("entry.appended");
            seen.ShouldContain("toolCall.status");
            seen.ShouldContain("run.status");
            lookups.ShouldBe(1);

            models.Script(Turns.Text("The answer is 42."));
            await using var second = Create(models, [tool], settings);
            second.Clock.Advance(TimeSpan.FromMinutes(2)); // past the stopped server's lease
            using var client2 = second.CreateWebClient();
            (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
                .EnsureSuccessStatusCode();

            var run = await WaitForRunAsync(client2, runId, RunStatus.Completed);
            run.ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Succeeded);
            lookups.ShouldBe(1);

            var entries = (await EntriesAsync(client2, threadId)).Items;
            entries.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, entries.Count).Select(i => (long)i));
            entries.ShouldAllBe(e => e.State == EntryState.Sealed && e.RunId == runId);
            entries.Select(e => e.Type).ShouldBe([
                EntryTypes.UserMessage, EntryTypes.AssistantMessage, EntryTypes.ToolResult, EntryTypes.AssistantMessage, EntryTypes.AssistantMessage]);
            entries[3].Payload.GetProperty("state").GetString().ShouldBe(nameof(AssistantMessageState.Aborted));
            var answer = entries[4].Payload;
            answer.GetProperty("state").GetString().ShouldBe(nameof(AssistantMessageState.Complete));
            answer.GetProperty("text").GetString().ShouldBe("The answer is 42.");
            run.Steps!.Select(s => s.Index).ShouldBe([0, 1, 2]);
            run.Steps![1].FinishReason.ShouldBe("interrupted");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(dataDir, recursive: true);
            }
            catch (IOException)
            {
                // Harmless leftover in the temp folder.
            }
        }
    }

    private static string? Type(JsonElement e) => e.GetProperty("type").GetString();

    private static string? Text(JsonElement e) => e.GetProperty("data").TryGetProperty("text", out var t) ? t.GetString() : null;
}
