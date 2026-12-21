using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Sandbox;

namespace Otomo.Server.CliAccounts;

/// <summary>Which CLI accounts an agent uses and mounts (spec 28 §6.5, §6.11).</summary>
public static class CliAccountMounts
{
    /// <summary>
    /// The account an external CLI agent with <see cref="ExternalCliAuth.Account"/> runs with: its <c>AccountId</c>, else
    /// the CLI's default. Null when the agent does not use an account or none exists.
    /// </summary>
    public static async Task<CliAccount?> ResolveAsync(OtomoDbContext db, ExternalCliConfig? cli, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (cli is not { Auth: ExternalCliAuth.Account })
        {
            return null;
        }
        if (cli.AccountId is { } id)
        {
            return await db.CliAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
        }
        return await db.CliAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Cli == cli.Cli && a.IsDefault, ct);
    }

    /// <summary>
    /// The account volumes of an agent's sandbox: the account its harness uses, then every account offered to all
    /// sandboxes, one per CLI (the agent's own wins). <paramref name="without"/> leaves out an account that is being deleted.
    /// </summary>
    public static async Task<IReadOnlyList<SandboxMount>> ForAgentAsync(OtomoDbContext db, AgentConfig? config, Guid? without, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var chosen = new Dictionary<ExternalCliKind, CliAccount>();
        if (config?.Harness.Kind == HarnessKind.ExternalCli && await ResolveAsync(db, config.Harness.ExternalCli, ct) is { } own
            && own.Cli == config.Harness.ExternalCli!.Cli && own.Id != without)
        {
            chosen[own.Cli] = own;
        }
        var shared = await db.CliAccounts.AsNoTracking().Where(a => a.ShareWithAllSandboxes && a.Id != without)
            .OrderByDescending(a => a.IsDefault).ThenBy(a => a.CreatedAt).ToListAsync(ct);
        foreach (var account in shared)
        {
            chosen.TryAdd(account.Cli, account);
        }
        return [.. chosen.Values.OrderBy(a => a.Cli).Select(Mount)];
    }

    public static SandboxMount Mount(CliAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new SandboxMount(account.VolumeName, CliAccountPaths.Mount(account.Cli), CliAccountPaths.ReadOnlyInAgents(account.Cli));
    }
}
