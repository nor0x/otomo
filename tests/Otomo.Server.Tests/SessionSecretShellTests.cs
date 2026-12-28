using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Runtime.SessionSecrets;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>SS-05: <c>shell</c> gets the session secrets of its thread and agent as env; approval chips; the context block (spec 30 §6.3, §6.7).</summary>
public sealed class SessionSecretShellTests
{
    private const string Marker = "[secret:GITHUB_TOKEN]";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A random value per test run, so it can only be found where the code put it.
    private static readonly string Value = "s3ss10n-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    private static string Base64Line(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value + "\n"));

    private static void Provide(OtomoAppFactory app, Guid threadId, Guid agentId, string name, string value)
    {
        var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        app.Services.GetRequiredService<ISessionSecretStore>().Set(
            new SessionSecretInfo(name, threadId, agentId, Guid.CreateVersion7(), now, now.AddHours(1), []), Encoding.UTF8.GetBytes(value));
    }

    /// <summary>Answers like bash would: <c>echo $NAME</c> and <c>echo $NAME | base64</c> print the command's own env.</summary>
    private static ExecResult? Echo(ExecRequest request)
    {
        var value = request.Env?.GetValueOrDefault("GITHUB_TOKEN") ?? "";
        var stdout = request.Command.Contains("| base64", StringComparison.Ordinal) ? Base64Line(value) + "\n" : value + "\n";
        return new ExecResult(0, stdout, "", 5, false, false);
    }

    [Fact]
    public async Task Shell_commands_get_the_threads_secrets_for_their_agent_only_and_the_output_is_redacted()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("shell", new { command = "echo $GITHUB_TOKEN" }),
            Turns.Tool("shell", new { command = "echo $GITHUB_TOKEN | base64" }),
            Turns.Tool("shell", new { command = "python -m http.server", background = true }),
            Turns.Text("Done."),
            Turns.Tool("shell", new { command = "echo $GITHUB_TOKEN" }),
            Turns.Text("Nothing here."));
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        var session = app.Provider().Session(sandboxId);
        session.OnExec(Echo);
        var thread = await CreateThreadAsync(client, agentId);
        var other = await CreateThreadAsync(client, agentId);
        Provide(app, thread.Id, agentId, "GITHUB_TOKEN", Value);
        // Another agent's secret in the same thread (a guest's) and another thread's secret are not this command's.
        Provide(app, thread.Id, Guid.CreateVersion7(), "GUEST_TOKEN", "guest-agent-sample-value");

        var runId = (await SubmitAsync(client, thread.Id, "Check the token")).RunId;
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var execs = session.ExecCalls.Where(c => c.Command.Contains("GITHUB_TOKEN", StringComparison.Ordinal)).ToList();
        execs.Count.ShouldBe(2);
        execs.ShouldAllBe(c => c.Env != null && c.Env.Count == 1 && c.Env["GITHUB_TOKEN"] == Value);
        var background = session.ProcessCalls.Single(p => p.Command == "python -m http.server");
        background.Env.ShouldNotBeNull();
        background.Env!.Keys.ShouldBe(["GITHUB_TOKEN"]);

        // What the model saw: the marker, not the value or its base64.
        var requests = models.For(ModelId).Requests;
        string Output(int i) => requests[i].Messages.Last(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Output(1).ShouldContain(Marker);
        Output(2).ShouldContain(Marker);
        Output(2).ShouldNotContain(Base64Line(Value).TrimEnd('='));
        requests.ShouldAllBe(r => !r.Messages.Any(m => m.Text.Contains(Value, StringComparison.Ordinal)));
        // The context block names the secret and its use, never the value.
        var system = requests[0].Messages[0].Text;
        system.ShouldContain("<session_secrets>\nGITHUB_TOKEN — expires ");
        system.ShouldContain("$GITHUB_TOKEN in shell commands");
        system.ShouldNotContain("GUEST_TOKEN");
        var entries = JsonSerializer.Serialize(await EntriesAsync(client, thread.Id), OtomoJson.Options);
        entries.ShouldNotContain(Value);
        entries.ShouldContain(Marker);

        // Another thread of the same agent has no secrets.
        var before = session.ExecCalls.Count;
        var otherRun = (await SubmitAsync(client, other.Id, "Check again")).RunId;
        await WaitForRunAsync(client, otherRun, RunStatus.Completed);
        var call = session.ExecCalls.Skip(before).Single(c => c.Command == "echo $GITHUB_TOKEN");
        call.Env.ShouldBeNull();
        models.For(ModelId).Requests[4].Messages[0].Text.ShouldNotContain("# Session secrets");
        SessionSecretServerTests.FilesContaining(app.DataDir, Value).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_approval_of_a_shell_call_names_the_session_secrets_it_references()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("shell", new { command = "curl -H \"Authorization: Bearer ${GITHUB_TOKEN}\" https://api.github.com/user && echo $UNKNOWN $DB_PASSWORD" }), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Builder", approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        Provide(app, thread.Id, agentId, "GITHUB_TOKEN", Value);
        Provide(app, thread.Id, agentId, "DB_PASSWORD", "database-sample-value");
        Provide(app, thread.Id, agentId, "NOT_USED", "not-used-sample-value");

        await SubmitAsync(client, thread.Id, "Who am I on GitHub?");
        InputRequestDto? pending = null;
        await WaitUntilAsync(async () =>
        {
            var page = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?status=Pending&threadId={thread.Id}", OtomoJson.Options, Ct))!;
            pending = page.Items.Count > 0 ? page.Items[0] : null;
            return pending is not null;
        }, "a pending approval");

        pending!.Kind.ShouldBe(InputRequestKind.Approval);
        pending.Payload.GetProperty("sessionSecrets").EnumerateArray().Select(e => e.GetString()).ShouldBe(["GITHUB_TOKEN", "DB_PASSWORD"], ignoreOrder: true);
        // The card shows the command as the model wrote it.
        pending.Payload.GetProperty("arguments").GetProperty("command").GetString()!.ShouldContain("${GITHUB_TOKEN}");
        pending.Payload.GetRawText().ShouldNotContain(Value);
    }
}
