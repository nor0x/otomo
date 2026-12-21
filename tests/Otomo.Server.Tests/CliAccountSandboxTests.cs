using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Sandbox;
using Otomo.Sandbox.Fake;
using Otomo.Server.CliAccounts;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 28 CA-04 with the fake provider: the account sandbox and the account helper (fake CLIs).</summary>
public sealed class CliAccountSandboxTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OtomoAppFactory Create()
    {
        var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        app.ExtraServices = services => services.Remove(services.Single(d => d.ImplementationType == typeof(SandboxReaperService)));
        return app;
    }

    internal static async Task<(Guid AccountId, Guid SandboxId)> AddAccountAsync(OtomoAppFactory app, ExternalCliKind cli = ExternalCliKind.ClaudeCode, string name = "Claude Max")
    {
        await using var db = app.CreateDbContext();
        var account = new CliAccount { Name = name, Cli = cli, IsDefault = true };
        account.VolumeName = SandboxNames.AccountVolume(account.Id);
        db.CliAccounts.Add(account);
        await db.SaveChangesAsync(Ct);
        var sandbox = await CliAccountHelper.EnsureSandboxAsync(db, account, Ct);
        return (account.Id, sandbox.Id);
    }

    [Fact]
    public async Task The_helper_installs_signs_in_reads_limits_and_signs_out_in_the_account_sandbox()
    {
        await using var app = Create();
        await app.AuthenticatedClientAsync();
        var (_, sandboxId) = await AddAccountAsync(app);
        var helper = app.Services.GetRequiredService<CliAccountHelper>();
        var timeout = TimeSpan.FromMinutes(1);

        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "status", null, timeout, Ct)).GetProperty("installed").GetBoolean().ShouldBeFalse();
        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "install", null, timeout, Ct)).GetProperty("cliVersion").GetString().ShouldBe("2.1.346 (Claude Code)");
        var error = await Should.ThrowAsync<OtomoException>(() => helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "limits", null, timeout, Ct));
        error.ErrorCode.ShouldBe("not_signed_in");

        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "login", null, timeout, Ct)).GetProperty("signedIn").GetBoolean().ShouldBeTrue();
        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "status", null, timeout, Ct)).GetProperty("signedIn").GetBoolean().ShouldBeTrue();
        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "limits", null, timeout, Ct)).GetProperty("usage").GetString().ShouldBe(FakeCliEmulator.FakeUsage);
        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "logout", null, timeout, Ct)).GetProperty("signedIn").GetBoolean().ShouldBeFalse();
        (await helper.RunAsync(sandboxId, ExternalCliKind.ClaudeCode, "status", null, timeout, Ct)).GetProperty("signedIn").GetBoolean().ShouldBeFalse();

        // The account sandbox: the account volume at the CLI's folder, UTC, no agent.
        var (_, launch) = app.Provider().Launches.Single(l => l.SandboxId == sandboxId);
        launch.VolumeTarget.ShouldBe(CliAccountPaths.Mount(ExternalCliKind.ClaudeCode));
        launch.Environment["TZ"].ShouldBe("UTC");
        launch.Environment.ShouldNotContainKey("OTOMO_AGENT_ID");
        app.Provider().Session(sandboxId).ExecCalls.ShouldAllBe(c => c.Command.StartsWith("otomo-cli-account ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Account_sandboxes_stay_out_of_the_sandbox_list_and_stop_when_idle()
    {
        await using var app = Create();
        var (client, _, agentSandboxId) = await SandboxTestApp.SetUpAsync(app);
        var (_, sandboxId) = await AddAccountAsync(app);
        await app.Services.GetRequiredService<CliAccountHelper>().SessionAsync(sandboxId, Ct);

        var listed = await client.GetFromJsonAsync<List<SandboxDto>>("/api/sandboxes", OtomoJson.Options, Ct);
        listed!.Select(s => s.Id).ShouldBe([agentSandboxId]);
        (await client.GetAsync($"/api/sandboxes/{sandboxId}", Ct)).StatusCode.ShouldBe(System.Net.HttpStatusCode.NotFound);

        // Reconciliation keeps a running account sandbox.
        var reaper = app.Services.GetRequiredService<SandboxReaper>();
        await reaper.ReconcileAsync(Ct);
        app.Provider().RunningSandboxes.ShouldContain(sandboxId);

        app.Clock.Advance(TimeSpan.FromMinutes(4));
        await reaper.SweepAsync(Ct);
        app.Provider().RunningSandboxes.ShouldContain(sandboxId);

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        await reaper.SweepAsync(Ct);
        app.Provider().RunningSandboxes.ShouldNotContain(sandboxId);
        await using var db = app.CreateDbContext();
        (await db.Sandboxes.AsNoTracking().FirstAsync(s => s.Id == sandboxId, Ct)).Status.ShouldBe(SandboxStatus.Suspended);
    }
}
