using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;

namespace Otomo.Server.CliAccounts;

/// <summary>Durable state of <c>otomo.cli.update</c>.</summary>
public sealed class CliUpdateState
{
    public Guid AccountId { get; set; }

    /// <summary>The start of the window this task is done with (updated, nothing to do, or failed); it waits for the next one.</summary>
    public DateTimeOffset? DoneWindow { get; set; }

    /// <summary>The window and version of the install in progress.</summary>
    public DateTimeOffset? Window { get; set; }

    public string? Target { get; set; }
}

/// <summary>What one automatic install did (memoized, so a rerun of the phase does not install again).</summary>
public sealed record CliUpdateResult(bool Ok, string? CliVersion, string? PreviousVersion, string? ErrorCode, string? Error);

/// <summary>
/// <c>otomo.cli.update</c> (spec 28 §6.13, D90): one task per CLI account whose policy is not <c>Manual</c>.
/// <c>wait</c> sleeps until the workspace's update window (re-reading account and settings at least hourly, so changed
/// windows and zones apply without a restart); <c>check</c> asks the planner for the policy's target version and waits in
/// steps of <see cref="BusyRetry"/> while a run of the account is active; <c>install</c> runs the helper's side-by-side
/// install with its smoke test (§6.12), memoized per window and version, then records the result and notifies the owner on
/// failure. Each window is used once. The task ends when the account is gone, has no subscription, is <c>Manual</c>, or
/// another task took over (<c>UpdateTaskId</c>).
/// </summary>
public sealed partial class CliUpdateTaskDefinition(ILogger<CliUpdateTaskDefinition> log) : TaskDefinition<CliUpdateState>
{
    public const string Kind = "otomo.cli.update";

    /// <summary>The longest sleep: settings changes reach a sleeping task within this time.</summary>
    public static readonly TimeSpan MaxSleep = TimeSpan.FromHours(1);

    /// <summary>How long the task waits before looking again while the account is busy.</summary>
    public static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(5);

    /// <summary>npm installs can take minutes.</summary>
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(15);

    public override string Name => Kind;

    public override string InitialPhase => "wait";

    public override TimeSpan LeaseDuration => TimeSpan.FromMinutes(2);

    public override IReadOnlyDictionary<string, PhaseHandler<CliUpdateState>> Phases => field ??= new Dictionary<string, PhaseHandler<CliUpdateState>>
    {
        ["wait"] = WaitAsync,
        ["check"] = CheckAsync,
        ["install"] = InstallAsync,
    };

    public static CliUpdateState NewState(Guid accountId) => new() { AccountId = accountId };

    private sealed record Loaded(CliAccount Account, CliUpdateWindowSpan Window);

    private async Task<PhaseOutcome<CliUpdateState>> WaitAsync(TaskContext<CliUpdateState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (await LoadAsync(ctx, ct) is not { } loaded)
        {
            return PhaseOutcome<CliUpdateState>.Complete(s);
        }
        var now = ctx.Time.GetUtcNow();
        var window = loaded.Window;
        if (window.Contains(now) && s.DoneWindow != window.Start)
        {
            return PhaseOutcome<CliUpdateState>.Next("check", s);
        }
        // Done with this window (or before it): sleep until the next start, but look again at least hourly.
        var next = window.Contains(now) ? window.End : window.Start;
        var until = next - now > MaxSleep ? now + MaxSleep : next;
        return PhaseOutcome<CliUpdateState>.Sleep("wait", s, until);
    }

    private async Task<PhaseOutcome<CliUpdateState>> CheckAsync(TaskContext<CliUpdateState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (await LoadAsync(ctx, ct) is not { } loaded)
        {
            return PhaseOutcome<CliUpdateState>.Complete(s);
        }
        var now = ctx.Time.GetUtcNow();
        if (!loaded.Window.Contains(now))
        {
            return PhaseOutcome<CliUpdateState>.Next("wait", s);
        }
        var account = loaded.Account;
        var service = ctx.Services.GetRequiredService<CliAccountService>();
        var releases = ctx.Services.GetRequiredService<CliReleaseFeed>();
        if (releases.Latest(account.Cli) is null && account.UpdatePolicy != CliUpdatePolicy.Pinned)
        {
            await releases.CheckAsync(ct);
        }
        var target = CliUpdatePlanner.Target(account.UpdatePolicy, account.PinnedCliVersion, account.CliVersion,
            releases.Latest(account.Cli)?.Version, releases.Tested(account.Cli), account.FailedCliVersion);
        await service.UpdateAccountAsync(account.Id, a => a.LastUpdateCheckAt = now, ct);
        if (target is null)
        {
            s.DoneWindow = loaded.Window.Start;
            return PhaseOutcome<CliUpdateState>.Next("wait", s);
        }
        if (await service.IsBusyAsync(account.Id, ct))
        {
            LogBusy(account.Id, target);
            return PhaseOutcome<CliUpdateState>.Sleep("check", s, now + BusyRetry);
        }
        s.Window = loaded.Window.Start;
        s.Target = target;
        return PhaseOutcome<CliUpdateState>.Next("install", s);
    }

    private async Task<PhaseOutcome<CliUpdateState>> InstallAsync(TaskContext<CliUpdateState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (await LoadAsync(ctx, ct) is not { } loaded || s.Target is not { } target || s.Window is not { } window)
        {
            return PhaseOutcome<CliUpdateState>.Complete(s);
        }
        var service = ctx.Services.GetRequiredService<CliAccountService>();
        var key = $"{window.ToUnixTimeSeconds()}:{target}";
        var result = await ctx.MemoAsync($"install:{key}", c => service.AutoInstallAsync(s.AccountId, target, InstallTimeout, c), ct);
        await service.RecordAutoUpdateAsync(s.AccountId, target, result, ct);
        if (!result.Ok)
        {
            LogFailed(s.AccountId, target, result.ErrorCode ?? "error");
            await ctx.MemoAsync($"notify:{key}", async c =>
            {
                await service.NotifyAsync(NotificationKind.CliUpdate, $"{loaded.Account.Name}: updating the CLI to {target} failed",
                    (result.Error ?? "The update failed.") + " The current version stays active.", c);
                return true;
            }, ct);
        }
        else
        {
            LogUpdated(s.AccountId, target);
        }
        s.DoneWindow = window;
        s.Window = null;
        s.Target = null;
        return PhaseOutcome<CliUpdateState>.Next("wait", s);
    }

    /// <summary>The account and its current or next window while this task is in charge; null when the task should end.</summary>
    private static async Task<Loaded?> LoadAsync(TaskContext<CliUpdateState> ctx, CancellationToken ct)
    {
        var db = ctx.Services.GetRequiredService<OtomoDbContext>();
        var account = await db.CliAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == ctx.State.AccountId, ct);
        if (account is null || account.Auth != CliAccountAuth.Subscription || account.UpdatePolicy == CliUpdatePolicy.Manual
            || account.UpdateTaskId != ctx.TaskId)
        {
            return null;
        }
        var settings = await db.Workspaces.AsNoTracking().Where(w => w.Id == db.CurrentWorkspaceId).Select(w => w.Settings).FirstOrDefaultAsync(ct);
        var zone = CronSchedule.WorkspaceZone(settings?.TimeZone, ctx.Time);
        return new Loaded(account, CliUpdatePlanner.Current(settings?.CliUpdates ?? new CliUpdateWindow(), zone, ctx.Time.GetUtcNow()));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "CLI account {AccountId} is busy; the update to {Version} waits")]
    private partial void LogBusy(Guid accountId, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "CLI account {AccountId} updated its CLI to {Version}")]
    private partial void LogUpdated(Guid accountId, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CLI account {AccountId} could not update its CLI to {Version} ({ErrorCode})")]
    private partial void LogFailed(Guid accountId, string version, string errorCode);
}
