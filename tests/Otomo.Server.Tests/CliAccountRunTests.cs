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

    private static OtomoAppFactory Create()
    {
        var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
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
}
