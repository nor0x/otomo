using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Sandbox;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 28 CA-06: agent sandbox mounts and external runs with a CLI account, with the fake provider and fake CLIs.</summary>
public sealed class CliAccountRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OtomoAppFactory Create(string? transcripts = null)
    {
        var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = transcripts ?? Path.GetTempPath() });
        app.ExtraServices = services => services.Remove(services.Single(d => d.ImplementationType == typeof(SandboxReaperService)));
        return app;
    }

    private static AgentConfig AccountConfig(ExternalCliKind cli, Guid? accountId = null)
    {
        var config = ExternalCliEndpointTests.ExternalConfig(cli);
        return config with { Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { Auth = ExternalCliAuth.Account, AccountId = accountId } } };
    }

    private static async Task<CliAccount> AddAccountAsync(OtomoAppFactory app, ExternalCliKind cli, CliAccountStatus status, bool shared = false)
    {
        await using var db = app.CreateDbContext();
        var account = new CliAccount
        {
            Name = cli + " account",
            Cli = cli,
            IsDefault = true,
            Status = status,
            ShareWithAllSandboxes = shared,
            TermsAcknowledgedAt = app.Clock.GetUtcNow(),
        };
        account.VolumeName = SandboxNames.AccountVolume(account.Id);
        db.CliAccounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account;
    }

    private static async Task<Guid> SandboxIdAsync(OtomoAppFactory app, Guid agentId)
    {
        await using var db = app.CreateDbContext();
        return (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value;
    }

    /// <summary>What the mounted account volume holds in the agent's sandbox: the account's CLI and its credential.</summary>
    private static void Mounted(OtomoAppFactory app, Guid sandboxId, ExternalCliKind cli)
    {
        var session = app.Provider().Session(sandboxId);
        var binary = cli == ExternalCliKind.Codex ? "codex" : "claude";
        session.AddFile($"{CliAccountPaths.CliBin(cli)}/{binary}", "#!/bin/sh\n# fake\n", "0755");
        session.AddFile(cli == ExternalCliKind.Codex ? CliAccountPaths.CodexAuth : CliAccountPaths.ClaudeToken, "fake\n", "0600");
    }

    private static async Task<(string Code, System.Text.Json.JsonElement Payload)> FailedRunAsync(HttpClient client, Guid agentId)
    {
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        var runId = (await RuntimeTestApp.SubmitAsync(client, thread.Id, "hi")).RunId;
        var failed = await RuntimeTestApp.WaitForRunAsync(client, runId, RunStatus.Failed, RunStatus.Completed);
        var error = (await RuntimeTestApp.EntriesAsync(client, thread.Id)).Items.Last(e => e.Type == Core.Entries.EntryTypes.Error);
        return (failed.ErrorCode!, error.Payload);
    }

    [Fact]
    public async Task Run_start_resolves_the_account_and_fails_with_an_action_for_the_ui()
    {
        await using var app = Create();
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, AccountConfig(ExternalCliKind.ClaudeCode), "Claude");

        // No account at all.
        var (code, payload) = await FailedRunAsync(client, agentId);
        code.ShouldBe("external_cli_no_account");
        payload.GetProperty("action").GetString().ShouldBe("chooseAccount");

        // The default account is not signed in: the action opens the account.
        var account = await AddAccountAsync(app, ExternalCliKind.ClaudeCode, CliAccountStatus.NotSignedIn);
        (code, payload) = await FailedRunAsync(client, agentId);
        code.ShouldBe("external_cli_not_signed_in");
        payload.GetProperty("action").GetString().ShouldBe("signInAccount");
        payload.GetProperty("accountId").GetGuid().ShouldBe(account.Id);

        // An account of another CLI (validation keeps it out of configs; a changed row still must not run).
        var named = await RuntimeTestApp.CreateAgentAsync(client, AccountConfig(ExternalCliKind.ClaudeCode, account.Id), "Named");
        await using (var db = app.CreateDbContext())
        {
            await db.CliAccounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Cli, ExternalCliKind.Codex), Ct);
        }
        (code, payload) = await FailedRunAsync(client, named);
        code.ShouldBe("cli_account_mismatch");
        payload.GetProperty("action").GetString().ShouldBe("chooseAccount");
    }

    [Fact]
    public async Task A_claude_code_run_mounts_the_account_and_gets_the_token_through_an_env_file()
    {
        await using var app = Create();
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var account = await AddAccountAsync(app, ExternalCliKind.ClaudeCode, CliAccountStatus.SignedIn);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, AccountConfig(ExternalCliKind.ClaudeCode), "Claude");
        var sandboxId = await SandboxIdAsync(app, agentId);
        Mounted(app, sandboxId, ExternalCliKind.ClaudeCode);

        // The agent has no CLI of its own and no terms of its own: the account's count (spec 28 §6.5, §6.11).
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        var runId = (await RuntimeTestApp.SubmitAsync(client, thread.Id, "hi")).RunId;
        var run = await RuntimeTestApp.WaitForRunAsync(client, runId, RunStatus.Completed, RunStatus.Failed);
        run.Status.ShouldBe(RunStatus.Completed, run.ErrorCode + " " + run.ErrorMessage);

        // The sandbox mounts the account's volume read-only at the CLI's folder.
        var (_, launch) = app.Provider().Launches.Last(l => l.SandboxId == sandboxId);
        var mount = launch.Mounts.ShouldHaveSingleItem();
        mount.ShouldBe(new SandboxMount(account.VolumeName, CliAccountPaths.Mount(ExternalCliKind.ClaudeCode), ReadOnly: true));

        // The CLI process reads the token from the account's file; otomo never holds its value.
        var spec = app.Provider().Session(sandboxId).ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true);
        spec.EnvFiles.ShouldNotBeNull()["CLAUDE_CODE_OAUTH_TOKEN"].ShouldBe(CliAccountPaths.ClaudeToken);
        spec.Env!.Keys.ShouldNotContain("CLAUDE_CODE_OAUTH_TOKEN");
        spec.Env.Keys.ShouldNotContain("ANTHROPIC_API_KEY");
        spec.Command.ShouldContain($"export PATH=\"$PATH:{CliAccountPaths.CliBin(ExternalCliKind.ClaudeCode)}\";");
    }

    [Fact]
    public async Task A_codex_run_links_the_accounts_auth_file_and_keeps_the_agents_own()
    {
        await using var app = Create();
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var account = await AddAccountAsync(app, ExternalCliKind.Codex, CliAccountStatus.SignedIn);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, AccountConfig(ExternalCliKind.Codex, account.Id), "Codex");
        var sandboxId = await SandboxIdAsync(app, agentId);
        Mounted(app, sandboxId, ExternalCliKind.Codex);

        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        var runId = (await RuntimeTestApp.SubmitAsync(client, thread.Id, "hi")).RunId;
        var run = await RuntimeTestApp.WaitForRunAsync(client, runId, RunStatus.Completed, RunStatus.Failed);
        run.Status.ShouldBe(RunStatus.Completed, run.ErrorCode + " " + run.ErrorMessage);

        var (_, launch) = app.Provider().Launches.Last(l => l.SandboxId == sandboxId);
        launch.Mounts.ShouldHaveSingleItem().ReadOnly.ShouldBeFalse(); // Codex writes refreshed tokens (D82)
        var session = app.Provider().Session(sandboxId);
        var link = session.ExecCalls.Single(e => e.Command.Contains("ln -sfn", StringComparison.Ordinal)).Command;
        link.ShouldContain($"ln -sfn '{CliAccountPaths.CodexAuth}' '/home/agent/.codex/auth.json'");
        link.ShouldContain("'/home/agent/.codex/auth.json.otomo-own'");
        session.ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true).EnvFiles.ShouldBeNull();
    }

    [Fact]
    public async Task A_changed_mount_list_recreates_a_running_sandbox_only_when_it_is_idle()
    {
        await using var app = Create();
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Native");
        var sandboxId = await SandboxIdAsync(app, agentId);
        var manager = app.Services.GetRequiredService<SandboxManager>();
        await manager.GetSessionAsync(agentId, Ct);
        app.Provider().Launches.Single(l => l.SandboxId == sandboxId).Launch.Mounts.ShouldBeEmpty();

        // An account offered to all sandboxes: an attached terminal keeps the container as it is.
        var shared = await AddAccountAsync(app, ExternalCliKind.Codex, CliAccountStatus.SignedIn, shared: true);
        using (manager.Attach(sandboxId))
        {
            (await manager.RefreshMountsAsync(without: null, Ct)).ShouldBe(1);
            app.Provider().Launches.Count(l => l.SandboxId == sandboxId).ShouldBe(1);
        }

        // Idle: recreated with the account mounted, once.
        (await manager.RefreshMountsAsync(without: null, Ct)).ShouldBe(0);
        var (_, recreated) = app.Provider().Launches.Last(l => l.SandboxId == sandboxId);
        recreated.Recreate.ShouldBeTrue();
        recreated.Mounts.ShouldHaveSingleItem().VolumeName.ShouldBe(shared.VolumeName);
        (await manager.RefreshMountsAsync(without: null, Ct)).ShouldBe(0);
        app.Provider().Launches.Count(l => l.SandboxId == sandboxId).ShouldBe(2);

        // Deleting the account lets go of its volume first: the container goes, the next start mounts nothing.
        (await client.DeleteAsync($"/api/cli-accounts/{shared.Id}?signOut=false", Ct)).EnsureSuccessStatusCode();
        manager.IsLive(sandboxId).ShouldBeFalse();
        await manager.GetSessionAsync(agentId, Ct);
        app.Provider().Launches.Last(l => l.SandboxId == sandboxId).Launch.Mounts.ShouldBeEmpty();
    }

    /// <summary>A folder with <c>claude.jsonl</c> for the fake CLI: the given lines.</summary>
    private static string Transcripts(params string[] lines)
    {
        var folder = Directory.CreateTempSubdirectory("otomo-cli-transcripts-").FullName;
        File.WriteAllText(Path.Combine(folder, "claude.jsonl"), string.Join('\n', lines) + "\n");
        return folder;
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        for (var i = 0; ; i++)
        {
            var value = await read();
            if (done(value) || i == 100)
            {
                return value;
            }
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task A_reached_limit_fails_the_run_updates_the_snapshot_and_notifies_once_per_period()
    {
        var resets = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        var weekly = DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds();
        var folder = Transcripts(
            """{"type":"system","subtype":"init","session_id":"s-limit","model":"claude-sonnet-4-6"}""",
            """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":""" + resets + ""","rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":1.0,"resetsAt":""" + resets + ""","status":"rejected"},"seven_day":{"utilization":0.42,"resetsAt":""" + weekly + ""","status":"allowed"}}},"session_id":"s-limit"}""",
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"You've hit your limit · resets 11:40pm (UTC)","session_id":"s-limit","total_cost_usd":0,"usage":{"input_tokens":0,"output_tokens":0}}""");
        await using var app = Create(folder);
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var account = await AddAccountAsync(app, ExternalCliKind.ClaudeCode, CliAccountStatus.SignedIn);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, AccountConfig(ExternalCliKind.ClaudeCode), "Claude");
        Mounted(app, await SandboxIdAsync(app, agentId), ExternalCliKind.ClaudeCode);

        // The run fails with the reset time and an action that opens the account's limits.
        var (code, payload) = await FailedRunAsync(client, agentId);
        code.ShouldBe(ExternalHarness.ExternalCliErrors.LimitReached);
        payload.GetProperty("action").GetString().ShouldBe("limits");
        payload.GetProperty("accountId").GetGuid().ShouldBe(account.Id);
        payload.GetProperty("resetsAt").GetDateTimeOffset().ShouldBe(DateTimeOffset.FromUnixTimeSeconds(resets));

        // The snapshot holds the run's windows; the reached window is notified once (the weekly one is below 90 %).
        async Task<List<Notification>> NotesAsync()
        {
            await using var db = app.CreateDbContext();
            return await db.Notifications.Where(n => n.Kind == NotificationKind.CliLimit).ToListAsync(Ct);
        }
        var notes = await EventuallyAsync(NotesAsync, n => n.Count > 0);
        var note = notes.ShouldHaveSingleItem();
        note.Title.ShouldBe("ClaudeCode account: 5-hour limit reached");
        note.Route.ShouldBe("/settings/providers");
        await using (var db = app.CreateDbContext())
        {
            var limits = (await db.CliAccounts.AsNoTracking().SingleAsync(a => a.Id == account.Id, Ct)).Limits.ShouldNotBeNull();
            limits.Windows.Select(w => (w.Key, w.State)).ShouldBe([("five_hour", LimitState.Reached), ("seven_day", LimitState.Ok)]);
        }

        // A second run in the same period reports the same window: no second notification.
        await FailedRunAsync(client, agentId);
        var accounts = app.Services.GetRequiredService<CliAccounts.CliAccountService>();
        await accounts.NotifyLimitsAsync(account.Id, Ct);
        (await NotesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Limit_warnings_come_at_the_threshold_once_and_never_with_a_zero_threshold()
    {
        await using var app = Create();
        using var client = await app.AuthenticatedClientAsync(); // the workspace's member gets the notifications
        var account = await AddAccountAsync(app, ExternalCliKind.Codex, CliAccountStatus.SignedIn);
        var now = app.Clock.GetUtcNow();
        LimitWindow Window(string key, double used, LimitState state) => new()
        {
            Key = key,
            Label = key == "five_hour" ? "5-hour" : "Weekly",
            DurationMinutes = key == "five_hour" ? 300 : 10080,
            UsedPercent = used,
            ResetsAt = now.AddHours(3),
            State = state,
            ObservedAt = now,
            Source = LimitSource.Check,
        };
        async Task SetAsync(int warnAt, params LimitWindow[] windows)
        {
            await using var db = app.CreateDbContext();
            var snapshot = CliLimits.Snapshot(windows, now, LimitSource.Check);
            await db.CliAccounts.Where(a => a.Id == account.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Limits, snapshot).SetProperty(a => a.WarnAtPercent, warnAt), Ct);
        }
        async Task<List<string>> TitlesAsync()
        {
            await using var db = app.CreateDbContext();
            return await db.Notifications.Where(n => n.Kind == NotificationKind.CliLimit).OrderBy(n => n.Id).Select(n => n.Title).ToListAsync(Ct);
        }
        var accounts = app.Services.GetRequiredService<CliAccounts.CliAccountService>();

        // Turned off: nothing, however close the limit.
        await SetAsync(0, Window("five_hour", 99, LimitState.Warning));
        await accounts.NotifyLimitsAsync(account.Id, Ct);
        (await TitlesAsync()).ShouldBeEmpty();

        // At the threshold: one warning; checked again, still one; reached later in the same period: one more.
        await SetAsync(80, Window("five_hour", 85, LimitState.Warning), Window("seven_day", 10, LimitState.Ok));
        await accounts.NotifyLimitsAsync(account.Id, Ct);
        await accounts.NotifyLimitsAsync(account.Id, Ct);
        (await TitlesAsync()).ShouldBe(["Codex account: 5-hour limit at 85 %"]);
        await SetAsync(80, Window("five_hour", 100, LimitState.Reached), Window("seven_day", 10, LimitState.Ok));
        await accounts.NotifyLimitsAsync(account.Id, Ct);
        await accounts.NotifyLimitsAsync(account.Id, Ct);
        (await TitlesAsync()).ShouldBe(["Codex account: 5-hour limit at 85 %", "Codex account: 5-hour limit reached"]);
    }

    [Fact]
    public async Task A_rejected_credential_marks_the_account_expired()
    {
        var folder = Transcripts(
            """{"type":"system","subtype":"init","session_id":"s-auth","model":"claude-sonnet-4-6"}""",
            """{"type":"result","subtype":"success","is_error":true,"result":"Failed to authenticate. API Error: 401 {\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"OAuth token has expired.\"}}","session_id":"s-auth","usage":{"input_tokens":0,"output_tokens":0}}""");
        await using var app = Create(folder);
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var account = await AddAccountAsync(app, ExternalCliKind.ClaudeCode, CliAccountStatus.SignedIn);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, AccountConfig(ExternalCliKind.ClaudeCode), "Claude");
        Mounted(app, await SandboxIdAsync(app, agentId), ExternalCliKind.ClaudeCode);

        var (code, payload) = await FailedRunAsync(client, agentId);
        code.ShouldBe(ExternalHarness.ExternalCliErrors.NotSignedIn);
        payload.GetProperty("action").GetString().ShouldBe("signInAccount");
        await using var db = app.CreateDbContext();
        (await db.CliAccounts.AsNoTracking().SingleAsync(a => a.Id == account.Id, Ct)).Status.ShouldBe(CliAccountStatus.Expired);
    }
}
