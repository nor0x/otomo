using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.ExternalHarness;
using Otomo.Sandbox;
using Otomo.Sandbox.Tests;
using Otomo.Server.Endpoints;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// EH-04 and EH-08 against the real engine, with <c>tests/fixtures/fake-cli/fake-claude.sh</c> installed as <c>claude</c>:
/// a permission prompt goes from the CLI through the host bridge to an otomo approval and back; a server killed while it
/// streams the CLI's output is replaced by one that continues reading without a second process or duplicate entries.
/// No vendor account or network call is involved.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerServerCollection.Name)]
public sealed class ExternalCliDockerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Session = "docker-session-1";

    private static string Assistant(string id, string content) =>
        $$$"""{"type":"assistant","message":{"id":"{{{id}}}","type":"message","role":"assistant","model":"claude-fake","content":[{{{content}}}],"stop_reason":null,"usage":{"input_tokens":5,"output_tokens":3}},"session_id":"{{{Session}}}"}""";

    private static readonly string Init =
        $$"""{"type":"system","subtype":"init","cwd":"/home/agent/workspace","session_id":"{{Session}}","tools":["Bash"],"model":"claude-fake","permissionMode":"default","apiKeySource":"none"}""";

    private static readonly string Result =
        $$$"""{"type":"result","subtype":"success","is_error":false,"duration_ms":10,"num_turns":2,"result":"Done.","session_id":"{{{Session}}}","total_cost_usd":0.001,"usage":{"input_tokens":10,"output_tokens":6}}""";

    private sealed class CrashInStream : IDurableFaultInjector
    {
        private int _streamCommits;
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct)
        {
            var mapsOutput = batch.Ops.Any(o => o is UpdateTaskOp { Update.Phase: "stream" }) && batch.Ops.Any(o => o is AppendEntryOp or UpdateStreamingEntryOp);
            return mapsOutput && Interlocked.Increment(ref _streamCommits) == 2 && Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new DurableCrashException("killed during stream")
                : default;
        }

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
    }

    private static OtomoAppFactory CreateApp(string image, string network, string? dataDir = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Otomo:Sandbox:Provider"] = "Docker",
            ["Otomo:Sandbox:BaseImage"] = image,
            ["Otomo:Sandbox:SharedNetwork"] = network,
        };
        if (dataDir is not null)
        {
            settings["Otomo:DataDir"] = dataDir;
        }
        return new OtomoAppFactory(settings) { UseSystemClock = true };
    }

    private static async Task<(Guid AgentId, Guid SandboxId, ISandboxSession Session)> SetUpAsync(OtomoAppFactory app, HttpClient client, string transcript)
    {
        await AddConnectionAsync(app);
        var config = ExternalCliEndpointTests.ExternalConfig() is var c
            ? c with { Harness = c.Harness with { ExternalCli = c.Harness.ExternalCli! with { PermissionMode = ExternalPermissionMode.AskOtomo } } }
            : null;
        var agentId = await CreateAgentAsync(client, config, "Claude", approvals: true);
        Guid sandboxId;
        await using (var db = app.CreateDbContext())
        {
            var agent = await db.Agents.FindAsync([agentId], Ct);
            agent!.ExternalCliTermsAcknowledgedAt = DateTimeOffset.UtcNow;
            sandboxId = agent.SandboxId!.Value;
            await db.SaveChangesAsync(Ct);
        }
        var session = await app.Manager().GetSessionAsync(agentId, Ct);
        var script = await File.ReadAllBytesAsync(Path.Combine(RepoPaths.Root, "tests", "fixtures", "fake-cli", "fake-claude.sh"), Ct);
        await session.WriteFileAsync("/home/agent/.local/bin/claude", new MemoryStream(script), "0755", Ct);
        await session.WriteFileAsync("/home/agent/.fake-cli/claude.jsonl", new MemoryStream(Encoding.UTF8.GetBytes(transcript)), null, Ct);
        // What `claude auth login` of the fake writes: a placeholder, not a credential.
        await session.WriteFileAsync("/home/agent/.claude/.credentials.json", new MemoryStream("{\"fake\":true}"u8.ToArray()), "0600", Ct);
        return (agentId, sandboxId, session);
    }

    [Fact(Timeout = 180_000)]
    public async Task A_permission_prompt_of_the_cli_becomes_an_approval_and_the_answer_goes_back()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var image = await DockerTestEngine.RequireBaseImageAsync();
        var network = "otomo-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        await using var app = CreateApp(image, network);
        var client = await app.AuthenticatedClientAsync();
        var transcript = string.Join('\n',
            Init,
            Assistant("m1", """{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"echo hi > note.txt"}}"""),
            "#sleep 0.3",
            """#permission toolu_1 Bash {"command":"echo hi > note.txt"}""",
            $$$"""{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_1","type":"tool_result","content":"","is_error":false}]},"session_id":"{{{Session}}}"}""",
            "#resume",
            Assistant("m2", """{"type":"text","text":"Done."}"""),
            Result);
        var (agentId, sandboxId, _) = await SetUpAsync(app, client, transcript);
        try
        {
            var thread = await CreateThreadAsync(client, agentId);
            var runId = (await SubmitAsync(client, thread.Id, "Write a note")).RunId;
            var approval = await OtomoMcpServerTests.WaitForPendingAsync(app, InputRequestKind.Approval);
            approval.RunId.ShouldBe(runId);
            var payload = approval.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!;
            (payload.ToolName, payload.ApprovalKey).ShouldBe(("cli.Bash", "echo hi > note.txt"));
            approval.ToolCallId.ShouldNotBeNull(); // linked to the CLI's tool call
            (await client.PostAsJsonAsync($"/api/input-requests/{approval.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.OK);

            var run = await WaitForRunAsync(client, runId, RunStatus.Completed, RunStatus.Failed);
            run.Status.ShouldBe(RunStatus.Completed, run.ErrorMessage);
            var entries = (await EntriesAsync(client, thread.Id)).Items;
            entries.Count(e => e.Type == EntryTypes.InputRequest).ShouldBe(1);
            entries.ShouldContain(e => e.Type == EntryTypes.ToolResult);
            entries.Last(e => e.Type == EntryTypes.AssistantMessage).Payload.GetRawText().ShouldContain("Done.");
            run.ToolCalls!.ShouldHaveSingleItem().ToolName.ShouldBe("cli.Bash");
        }
        finally
        {
            await app.Manager().DeleteDataAsync(sandboxId, CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task A_server_killed_while_it_streams_is_replaced_without_a_second_process_or_duplicates()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var image = await DockerTestEngine.RequireBaseImageAsync();
        var network = "otomo-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var faults = new CrashInStream();
        await using var first = CreateApp(image, network);
        first.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(faults);
        var client = await first.AuthenticatedClientAsync();
        var lines = new List<string> { Init };
        for (var i = 1; i <= 6; i++)
        {
            lines.Add(Assistant($"m{i}", $$"""{"type":"text","text":"Part {{i}}."}"""));
            lines.Add("#sleep 0.4");
        }
        lines.Add(Result);
        var (agentId, sandboxId, session) = await SetUpAsync(first, client, string.Join('\n', lines));
        try
        {
            var thread = await CreateThreadAsync(client, agentId);
            var runId = (await SubmitAsync(client, thread.Id, "Count")).RunId;
            await WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");

            // A new server on the same data takes the task over once the lease ran out.
            await using var second = CreateApp(image, network, first.DataDir);
            using var client2 = second.CreateWebClient();
            (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
                .EnsureSuccessStatusCode();
            RunDto? run = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (run is null || run.Status is RunStatus.Queued or RunStatus.Running)
            {
                watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(120), "the new server to finish the run (lease 30 s)");
                await Task.Delay(500, Ct);
                run = await client2.GetFromJsonAsync<RunDto>($"/api/runs/{runId}", OtomoJson.Options, Ct);
            }
            run.Status.ShouldBe(RunStatus.Completed, run.ErrorMessage);

            var processes = await (await second.Manager().GetSessionAsync(agentId, Ct)).ListProcessesAsync(Ct);
            processes.Count(p => p.Name == ExternalProcessNames.Run(runId)).ShouldBe(1);
            var texts = (await EntriesAsync(client2, thread.Id)).Items
                .Where(e => e.Type == EntryTypes.AssistantMessage)
                .Select(e => e.Payload.GetProperty("text").GetString())
                .ToList();
            texts.ShouldBe(["Part 1.", "Part 2.", "Part 3.", "Part 4.", "Part 5.", "Part 6."]);
        }
        finally
        {
            _ = session;
            await first.Manager().DeleteDataAsync(sandboxId, CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }
}
