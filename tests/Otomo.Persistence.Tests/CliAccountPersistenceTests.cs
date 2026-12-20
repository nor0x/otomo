using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence.References;
using Shouldly;

namespace Otomo.Persistence.Tests;

/// <summary>Spec 28 CA-02: CLI accounts, account sandboxes and account usage on both providers.</summary>
public sealed class CliAccountPersistenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Accounts_limits_and_account_sandboxes_round_trip(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var observed = new DateTimeOffset(2026, 12, 20, 21, 0, 0, TimeSpan.Zero);
        var account = new CliAccount
        {
            Name = "Claude Max",
            Cli = ExternalCliKind.ClaudeCode,
            Auth = CliAccountAuth.Subscription,
            IsDefault = true,
            VolumeName = "otomo-cliacct-x",
            Status = CliAccountStatus.SignedIn,
            Limits = new CliLimitSnapshot
            {
                ObservedAt = observed,
                Source = LimitSource.Run,
                State = LimitState.Warning,
                Windows =
                [
                    new LimitWindow { Key = "five_hour", Label = "5-hour", DurationMinutes = 300, UsedPercent = 91, ResetsAt = observed.AddHours(2), State = LimitState.Warning, ObservedAt = observed },
                ],
            },
            WarnedWindows = ["five_hour@2026-12-20T23:00:00Z"],
        };
        await using (var db = database.CreateContext())
        {
            db.CliAccounts.Add(account);
            // Two account sandboxes: no agent, so the unique agent index does not apply to them.
            db.Sandboxes.Add(new Otomo.Core.Entities.Sandbox { Purpose = SandboxPurpose.CliAccount, CliAccountId = account.Id, VolumeName = account.VolumeName });
            db.Sandboxes.Add(new Otomo.Core.Entities.Sandbox { Purpose = SandboxPurpose.CliAccount, CliAccountId = Guid.CreateVersion7(), VolumeName = "otomo-cliacct-y" });
            db.UsageRecords.Add(new UsageRecord { CliAccountId = account.Id, ModelId = "claude-code:default", ValueMicroUsd = 1200 });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            var loaded = await db.CliAccounts.SingleAsync(Ct);
            loaded.Limits!.Windows.Single().UsedPercent.ShouldBe(91);
            loaded.Limits.Windows.Single().ResetsAt.ShouldBe(observed.AddHours(2));
            loaded.WarnedWindows.ShouldBe(["five_hour@2026-12-20T23:00:00Z"]);
            (await db.Sandboxes.CountAsync(s => s.Purpose == SandboxPurpose.CliAccount && s.AgentId == null, Ct)).ShouldBe(2);
            (await db.UsageRecords.SingleAsync(Ct)).ValueMicroUsd.ShouldBe(1200);
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Each_cli_has_at_most_one_default_account(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        await using (var db = database.CreateContext())
        {
            db.CliAccounts.Add(new CliAccount { Name = "Work", Cli = ExternalCliKind.ClaudeCode, IsDefault = true, VolumeName = "a" });
            db.CliAccounts.Add(new CliAccount { Name = "Home", Cli = ExternalCliKind.ClaudeCode, IsDefault = false, VolumeName = "b" });
            db.CliAccounts.Add(new CliAccount { Name = "Spare", Cli = ExternalCliKind.ClaudeCode, IsDefault = false, VolumeName = "c" });
            db.CliAccounts.Add(new CliAccount { Name = "Codex", Cli = ExternalCliKind.Codex, IsDefault = true, VolumeName = "d" });
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = database.CreateContext())
        {
            db.CliAccounts.Add(new CliAccount { Name = "Second default", Cli = ExternalCliKind.ClaudeCode, IsDefault = true, VolumeName = "e" });
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public void An_agent_references_its_account_only_when_it_names_it()
    {
        var accountId = Guid.CreateVersion7();
        AgentConfig Config(Guid? id) => new()
        {
            Harness = new HarnessConfig
            {
                Kind = HarnessKind.ExternalCli,
                ExternalCli = new ExternalCliConfig { Cli = ExternalCliKind.Codex, Auth = ExternalCliAuth.Account, AccountId = id },
            },
        };
        ReferenceGuard.References(Config(accountId), ReferencedKind.CliAccount, accountId).ShouldBeTrue();
        ReferenceGuard.References(Config(null), ReferencedKind.CliAccount, accountId).ShouldBeFalse();
    }
}
