using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.ExternalHarness;
using Otomo.Persistence;
using Otomo.Sandbox;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.CliAccounts;

/// <summary>CLI accounts for the external harness's runs (spec 28 §6.11).</summary>
public sealed class CliAccountRuntime(IServiceScopeFactory scopes, SandboxManager sandboxes, CliAccountService accounts, TimeProvider time) : ICliAccountRuntime
{
    public async Task<RunAccount?> ResolveAsync(ExternalCliConfig cli, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cli);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        return await CliAccountMounts.ResolveAsync(db, cli, ct) is { } account ? ToRun(account) : null;
    }

    public async Task<RunAccount?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        try
        {
            return ToRun(await CliAccountService.FindAsync(db, id, tracking: false, ct));
        }
        catch (OtomoException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public Task<ISandboxSession> PrepareSandboxAsync(Guid agentId, Guid runId, CancellationToken ct) => sandboxes.PrepareRunSandboxAsync(agentId, runId, ct);

    public async Task ObserveLimitsAsync(Guid accountId, IReadOnlyList<LimitWindow> windows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (windows.Count == 0)
        {
            return;
        }
        try
        {
            await accounts.UpdateAccountAsync(accountId, a => a.Limits = CliLimits.Merge(a.Limits, windows, LimitSource.Run), ct);
        }
        catch (OtomoException ex) when (ex.StatusCode == 404)
        {
            // Deleted while the run went on.
        }
    }

    public async Task MarkExpiredAsync(Guid accountId, CancellationToken ct)
    {
        try
        {
            await accounts.UpdateAccountAsync(accountId, a =>
            {
                a.Status = CliAccountStatus.Expired;
                a.LastCheckedAt = time.GetUtcNow();
            }, ct);
        }
        catch (OtomoException ex) when (ex.StatusCode == 404)
        {
            // Deleted while the run went on.
        }
    }

    private static RunAccount ToRun(CliAccount a) => new(a.Id, a.Name, a.Cli, a.Auth, a.Status, a.ApiKeySecretId, a.TermsAcknowledgedAt);
}
