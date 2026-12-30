using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.References;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Endpoints;
using Otomo.Server.Realtime;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.CliAccounts;

/// <summary>
/// CLI accounts (spec 28): create, update, delete, install, sign-in and sign-out, and the status and limit checks. The
/// account's credential stays in its volume; this service sees only the helper's JSON answers (D4, D80).
/// </summary>
public sealed partial class CliAccountService(
    IServiceScopeFactory scopes,
    CliAccountHelper helper,
    SandboxManager sandboxes,
    TerminalLaunches launches,
    CliReleaseFeed releases,
    CliUpdateScheduler updates,
    IOptions<CliAccountOptions> options,
    TimeProvider time,
    ILogger<CliAccountService> log)
{
    public const string SignInSession = "account-login";
    public const string InstallProcessName = "otomo-cli-account-install";
    public const string UpdatedEvent = "cliAccount.updated";
    public const string DeletedEvent = "cliAccount.deleted";

    /// <summary>How long <c>POST /check</c> waits before answering <c>202</c> (spec 28 §5.1).</summary>
    public static readonly TimeSpan CheckWait = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan HelperTimeout = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastLimitChecks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _checkLocks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _updateLocks = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastEvents = new();
    private readonly ConcurrentDictionary<Guid, byte> _pendingEvents = new();

    // ---- create, update, delete -------------------------------------------------------------------------------------

    public static async Task<CliAccount> FindAsync(OtomoDbContext db, Guid id, bool tracking, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var query = tracking ? db.CliAccounts : db.CliAccounts.AsNoTracking();
        return await query.FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw OtomoException.NotFound("cli_account_not_found", "The CLI account does not exist.");
    }

    public async Task<CliAccount> CreateAsync(OtomoDbContext db, ISecretStore secrets, CliAccountRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(request);
        if (request.AcknowledgeTerms != true)
        {
            throw OtomoException.Validation("terms_required", "Acknowledge the terms notice to add a CLI account.");
        }
        var name = request.Name.Trim();
        await RequireFreeNameAsync(db, name, null, ct);
        if (request.Auth == CliAccountAuth.ApiKey && string.IsNullOrWhiteSpace(request.ApiKey))
        {
            throw OtomoException.Validation("secret_required", "An API-key account needs its API key.");
        }
        var now = time.GetUtcNow();
        var account = new CliAccount
        {
            Name = name,
            Cli = request.Cli,
            Auth = request.Auth,
            IsDefault = !await db.CliAccounts.AnyAsync(a => a.Cli == request.Cli && a.IsDefault, ct),
            TermsAcknowledgedAt = now,
            Status = request.Auth == CliAccountAuth.ApiKey ? CliAccountStatus.SignedIn : CliAccountStatus.NotSignedIn,
            SignedInAt = request.Auth == CliAccountAuth.ApiKey ? now : null,
        };
        account.VolumeName = SandboxNames.AccountVolume(account.Id);
        if (request.Auth == CliAccountAuth.ApiKey)
        {
            account.ApiKeySecretId = (await secrets.CreateAsync(await SecretNameAsync(db, name, ct), request.ApiKey!, SecretKind.ApiKey,
                $"API key of the CLI account {name}", ct)).Id;
        }
        db.CliAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        await CliAccountHelper.EnsureSandboxAsync(db, account, ct);
        await updates.SyncAsync(account.Id, ct);
        await PublishAsync(account.Id, ct);
        RefreshMountsSoon();
        return account;
    }

    public async Task<CliAccount> UpdateAsync(OtomoDbContext db, ISecretStore secrets, Guid id, CliAccountUpdateRequest request, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(request);
        var account = await FindAsync(db, id, tracking: true, ct);
        if (account.ConcurrencyStamp != ifMatch)
        {
            throw new OtomoException("precondition_failed", "The CLI account changed since it was read. Reload and try again.", 412);
        }
        if ((request.Cli is { } cli && cli != account.Cli) || (request.Auth is { } auth && auth != account.Auth))
        {
            throw OtomoException.Conflict("cli_account_immutable", "The CLI and the sign-in kind of an account cannot change. Add a new account instead.");
        }
        if (request.Name is { } name)
        {
            name = name.Trim();
            await RequireFreeNameAsync(db, name, id, ct);
            account.Name = name;
        }
        var policyChanged = ApplyUpdatePolicy(account, request);
        account.ShareWithAllSandboxes = request.ShareWithAllSandboxes ?? account.ShareWithAllSandboxes;
        account.WarnAtPercent = request.WarnAtPercent ?? account.WarnAtPercent;
        if (request.ApiKey is { Length: > 0 } apiKey)
        {
            if (account.Auth != CliAccountAuth.ApiKey || account.ApiKeySecretId is not { } secretId)
            {
                throw OtomoException.Conflict("cli_account_immutable", "Only API-key accounts have an API key.");
            }
            await secrets.UpdateValueAsync(secretId, apiKey, ct);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (request.IsDefault == true && !account.IsDefault)
        {
            // Clear the CLI's other default first: the index allows one default per CLI at any moment.
            await db.CliAccounts.Where(a => a.Cli == account.Cli && a.IsDefault && a.Id != id)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.IsDefault, false).SetProperty(a => a.ConcurrencyStamp, a => a.ConcurrencyStamp + 1), ct);
            account.IsDefault = true;
        }
        else if (request.IsDefault == false)
        {
            account.IsDefault = false;
        }
        db.Entry(account).State = EntityState.Modified;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (policyChanged)
        {
            await updates.SyncAsync(account.Id, ct);
        }
        await PublishAsync(account.Id, ct);
        RefreshMountsSoon();
        return account;
    }

    /// <summary>
    /// The update policy and pin of a <c>PUT</c> (spec 28 §6.13). <c>Pinned</c> needs a SemVer version; another policy clears
    /// the pin. A changed policy or pin forgets the last failed version, so the new target is tried. True when it changed.
    /// </summary>
    private static bool ApplyUpdatePolicy(CliAccount account, CliAccountUpdateRequest request)
    {
        if (request.UpdatePolicy is null && request.PinnedCliVersion is null)
        {
            return false;
        }
        if (account.Auth != CliAccountAuth.Subscription)
        {
            throw OtomoException.Conflict("cli_account_immutable", "An API-key account has no CLI install of its own to update.");
        }
        var policy = request.UpdatePolicy ?? account.UpdatePolicy;
        string? pinned = null;
        if (policy == CliUpdatePolicy.Pinned)
        {
            pinned = Otomo.Server.Updates.SemanticVersion.TryParse(request.PinnedCliVersion ?? account.PinnedCliVersion)?.ToString()
                ?? throw OtomoException.Validation("invalid_pinned_version", "A pinned CLI version needs a version such as 2.1.346.");
        }
        if (policy == account.UpdatePolicy && pinned == account.PinnedCliVersion)
        {
            return false;
        }
        account.UpdatePolicy = policy;
        account.PinnedCliVersion = pinned;
        account.FailedCliVersion = null;
        account.LastUpdateError = null;
        return true;
    }

    /// <summary>Signs out first (unless <paramref name="signOut"/> is false), then removes the account sandbox, its volume and the row.</summary>
    public async Task DeleteAsync(OtomoDbContext db, ISecretStore secrets, ReferenceGuard references, Guid id, bool signOut, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(references);
        var account = await FindAsync(db, id, tracking: true, ct);
        await references.EnsureUnreferencedAsync(ReferencedKind.CliAccount, id, ct);
        if (signOut && account.Auth == CliAccountAuth.Subscription && account.Status != CliAccountStatus.NotSignedIn && account.SandboxId is { } running)
        {
            try
            {
                await helper.RunAsync(running, account.Cli, "logout", null, HelperTimeout, ct);
            }
            catch (OtomoException ex)
            {
                // The volume goes away below; the credential goes with it.
                LogSignOutFailed(ex, id);
            }
        }
        // Agent sandboxes let go of the account's volume first; one in use would keep it (spec 28 §6.3).
        if (await sandboxes.RefreshMountsAsync(without: id, ct) > 0)
        {
            throw OtomoException.Conflict("cli_account_busy", "A sandbox that is in use still mounts this account. Try again when its runs have ended.");
        }
        if (account.SandboxId is { } sandboxId && await db.Sandboxes.AnyAsync(s => s.Id == sandboxId, ct))
        {
            await sandboxes.DeleteDataAsync(sandboxId, ct);
            await db.Sandboxes.Where(s => s.Id == sandboxId).ExecuteDeleteAsync(ct);
        }
        await updates.StopAsync(account.UpdateTaskId, ct);
        var secretId = account.ApiKeySecretId;
        db.CliAccounts.Remove(account);
        await db.SaveChangesAsync(ct);
        if (secretId is { } secret)
        {
            await secrets.DeleteAsync(secret, ct);
        }
        _lastLimitChecks.TryRemove(id, out _);
        await SendAsync(DeletedEvent, id, ct);
    }

    private static async Task RequireFreeNameAsync(OtomoDbContext db, string name, Guid? self, CancellationToken ct)
    {
        if (await db.CliAccounts.AnyAsync(a => a.Name == name && a.Id != self, ct))
        {
            throw OtomoException.Conflict("name_taken", $"There is already a CLI account named {name}.");
        }
    }

    private static async Task<string> SecretNameAsync(OtomoDbContext db, string accountName, CancellationToken ct)
    {
        var slug = new StringBuilder();
        foreach (var c in accountName.ToUpperInvariant())
        {
            slug.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }
        var core = string.Join('_', slug.ToString().Split('_', StringSplitOptions.RemoveEmptyEntries));
        core = core.Length == 0 ? "ACCOUNT" : core[..Math.Min(core.Length, 70)];
        var name = $"CLI_{core}_API_KEY";
        for (var i = 2; await db.Secrets.AnyAsync(s => s.Name == name, ct); i++)
        {
            name = $"CLI_{core}_{i}_API_KEY";
        }
        return name;
    }

    // ---- install, sign-in, sign-out ---------------------------------------------------------------------------------------

    private async Task<(CliAccount Account, Guid SandboxId)> SubscriptionAccountAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        var account = await FindAsync(db, id, tracking: true, ct);
        if (account.Auth != CliAccountAuth.Subscription)
        {
            throw OtomoException.Conflict("cli_account_immutable", "An API-key account has no sign-in.");
        }
        var sandbox = await CliAccountHelper.EnsureSandboxAsync(db, account, ct);
        return (account, sandbox.Id);
    }

    /// <summary>
    /// Starts installing the account's CLI into its volume (or returns the install that runs). Without a version it installs
    /// the newest one the release check knows, so "Update now" installs what the card showed; the helper asks npm when the
    /// check has no answer yet. The helper installs side by side and switches only after the smoke test (spec 28 §6.12).
    /// </summary>
    public async Task<ProcessInfo> InstallAsync(Guid id, string? version, CancellationToken ct)
    {
        var (account, sandboxId) = await SubscriptionAccountAsync(id, ct);
        version ??= releases.Latest(account.Cli)?.Version;
        var session = await helper.SessionAsync(sandboxId, ct);
        var running = (await session.ListProcessesAsync(ct)).FirstOrDefault(p => p.Name == InstallProcessName && p.Status == ProcessStatuses.Running);
        if (running is not null)
        {
            return running;
        }
        var line = $"{CliAccountPaths.Helper} install {CliAccountPaths.Slug(account.Cli)}" + (version is null ? "" : " " + version);
        return await session.StartProcessAsync(new ProcessStartSpec { Command = line + " 2>&1", Shell = true, Name = InstallProcessName }, ct);
    }

    /// <summary>Output of the account's install process from <paramref name="offset"/> (at most 64 KB).</summary>
    public async Task<(ProcessInfo Info, string Text, long NextOffset)> ReadInstallOutputAsync(Guid id, string processId, long offset, CancellationToken ct)
    {
        var (_, sandboxId) = await SubscriptionAccountAsync(id, ct);
        var session = await helper.SessionAsync(sandboxId, ct);
        ProcessInfo info;
        try
        {
            info = await session.GetProcessAsync(processId, ct);
        }
        catch (OtomoException ex) when (ex.StatusCode == 404)
        {
            throw OtomoException.NotFound("process_not_found", "The install process does not exist.");
        }
        if (info.Name != InstallProcessName)
        {
            throw OtomoException.NotFound("process_not_found", "The install process does not exist.");
        }
        const int Max = 64 * 1024;
        var bytes = new List<byte>();
        await foreach (var chunk in session.ReadProcessOutputAsync(processId, ProcessStream.Stdout, Math.Max(0, offset), follow: false, ct))
        {
            bytes.AddRange(chunk.Span[..Math.Min(chunk.Length, Max - bytes.Count)].ToArray());
            if (bytes.Count >= Max)
            {
                break;
            }
        }
        var length = Otomo.ExternalHarness.Utf8.CompleteLength(bytes);
        return (info, Encoding.UTF8.GetString([.. bytes.Take(length)]), Math.Max(0, offset) + length);
    }

    /// <summary>
    /// Registers the helper's <c>login</c> in the account sandbox for a terminal (spec 28 §6.2); it installs the CLI
    /// first when needed, in the same terminal.
    /// </summary>
    public async Task<TerminalLaunch> SignInAsync(Guid id, CancellationToken ct)
    {
        var (account, sandboxId) = await SubscriptionAccountAsync(id, ct);
        await helper.SessionAsync(sandboxId, ct);
        var command = $"{CliAccountPaths.Helper} login {CliAccountPaths.Slug(account.Cli)}";
        return launches.Register(sandboxId, SignInSession, command, TerminalPurpose.SignIn, agentId: null, cliAccountId: id);
    }

    /// <summary>
    /// Switches the account's CLI back to the version that was active before the last update or rollback (spec 28 §6.12).
    /// The helper smoke tests it again and switches <c>cli/current</c> atomically; running CLI processes keep their files.
    /// </summary>
    public async Task RollbackAsync(Guid id, CancellationToken ct)
    {
        var (account, sandboxId) = await SubscriptionAccountAsync(id, ct);
        if (CliVersions.Parse(account.PreviousCliVersion) is not { } previous)
        {
            throw OtomoException.Conflict("cli_account_no_previous_version", "There is no earlier CLI version to roll back to.");
        }
        var session = await helper.SessionAsync(sandboxId, ct);
        if ((await session.ListProcessesAsync(ct)).Any(p => p.Name == InstallProcessName && p.Status == ProcessStatuses.Running))
        {
            throw OtomoException.Conflict("cli_account_installing", "The CLI is being installed. Try again when the install has finished.");
        }
        var answer = await helper.RunAsync(sandboxId, account.Cli, "activate", previous.ToString(), HelperTimeout, ct);
        await UpdateAccountAsync(id, a => ApplyVersions(a, answer, changed: true), ct);
    }

    // ---- automatic updates (spec 28 §6.13) ---------------------------------------------------------------------------------

    /// <summary>
    /// Whether the account is in use: a queued, running or waiting run of an agent whose sandbox mounts it, a terminal or
    /// live view attached to such a sandbox or to the account sandbox, or an install that runs.
    /// </summary>
    public async Task<bool> IsBusyAsync(Guid id, CancellationToken ct)
    {
        CliAccount account;
        List<(Guid AgentId, Guid? SandboxId, Otomo.Core.Agents.AgentConfig? Config, bool Running)> agents;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            account = await FindAsync(db, id, tracking: false, ct);
            var running = (await db.Runs.AsNoTracking()
                .Where(r => r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput)
                .Select(r => r.AgentId).Distinct().ToListAsync(ct)).ToHashSet();
            var sandboxRows = await db.Sandboxes.AsNoTracking().Where(s => s.Purpose == SandboxPurpose.Agent && s.AgentId != null)
                .Select(s => new { s.Id, AgentId = s.AgentId!.Value }).ToListAsync(ct);
            var attached = sandboxRows.Where(s => sandboxes.IsAttached(s.Id)).ToDictionary(s => s.AgentId, s => (Guid?)s.Id);
            var candidates = running.Concat(attached.Keys).Distinct().ToList();
            agents = [];
            foreach (var agentId in candidates)
            {
                var config = await (from agent in db.Agents.AsNoTracking()
                                    where agent.Id == agentId
                                    join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
                                    select version.Config).FirstOrDefaultAsync(ct);
                agents.Add((agentId, attached.GetValueOrDefault(agentId), config, running.Contains(agentId)));
            }
            foreach (var agent in agents)
            {
                var mounts = await CliAccountMounts.ForAgentAsync(db, agent.Config, without: null, ct);
                if (mounts.Any(m => m.VolumeName == account.VolumeName))
                {
                    return true;
                }
            }
        }
        if (account.SandboxId is not { } own)
        {
            return false;
        }
        if (sandboxes.IsAttached(own))
        {
            return true;
        }
        if (!sandboxes.IsLive(own))
        {
            return false;
        }
        var session = await helper.SessionAsync(own, ct);
        return (await session.ListProcessesAsync(ct)).Any(p => p.Name == InstallProcessName && p.Status == ProcessStatuses.Running);
    }

    /// <summary>
    /// The update task's install: the helper's side-by-side install of <paramref name="version"/> with its smoke test
    /// (§6.12), waited for. A helper error is a result, not an exception, so the task can record and report it.
    /// </summary>
    public async Task<CliUpdateResult> AutoInstallAsync(Guid id, string version, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var (account, sandboxId) = await SubscriptionAccountAsync(id, ct);
            var answer = await helper.RunAsync(sandboxId, account.Cli, "install", version, timeout, ct);
            return new CliUpdateResult(true, CliAccountHelper.Bounded(answer, "cliVersion", 50), CliAccountHelper.Bounded(answer, "previousVersion", 50), null, null);
        }
        catch (OtomoException ex) when (ex.StatusCode is >= 400 and < 600 && ex.ErrorCode != "cli_account_not_found")
        {
            return new CliUpdateResult(false, null, null, ex.ErrorCode, Bounded(ex.Message));
        }
    }

    /// <summary>Records an automatic update's result on the account. Idempotent.</summary>
    public async Task RecordAutoUpdateAsync(Guid id, string target, CliUpdateResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        try
        {
            await UpdateAccountAsync(id, a =>
            {
                if (result.Ok)
                {
                    var before = CliVersions.Parse(a.CliVersion);
                    a.CliVersion = result.CliVersion ?? a.CliVersion;
                    a.PreviousCliVersion = Otomo.Server.Updates.SemanticVersion.TryParse(result.PreviousVersion)?.ToString();
                    if (CliVersions.Parse(a.CliVersion) != before)
                    {
                        a.CliUpdatedAt = time.GetUtcNow();
                    }
                    a.LastUpdateError = null;
                    a.FailedCliVersion = null;
                }
                else
                {
                    a.LastUpdateError = Bounded($"Updating to {target} failed: {result.Error}");
                    // A release that fails its smoke test stays broken; an npm or network failure is tried again next window.
                    a.FailedCliVersion = result.ErrorCode == "smoke_test_failed" ? target : a.FailedCliVersion;
                }
            }, ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode == "cli_account_not_found")
        {
            // Deleted while the update ran.
        }
    }

    /// <summary>A notification of <paramref name="kind"/> for every member, leading to the CLI accounts.</summary>
    public async Task NotifyAsync(NotificationKind kind, string title, string body, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var owners = await db.WorkspaceMembers.AsNoTracking().Where(m => m.WorkspaceId == db.CurrentWorkspaceId).Select(m => m.UserId).ToListAsync(ct);
            var created = owners.Select(owner => new Notification
            {
                UserId = owner,
                Kind = kind,
                Title = title.Length > 200 ? title[..200] : title,
                Body = body.Length > 1000 ? body[..1000] : body,
                Route = LimitsRoute,
                CreatedAt = now,
            }).ToList();
            if (created.Count == 0)
            {
                return;
            }
            db.Notifications.AddRange(created);
            await db.SaveChangesAsync(ct);
            var first = created[0];
            await scope.ServiceProvider.GetRequiredService<IEventPublisher>().PublishAsync(Topics.Workspace, Otomo.Runtime.RuntimeEvents.NotificationCreated,
                new Otomo.Runtime.Tasks.NotificationEventData(first.Id, first.Kind, first.Title, first.Body, first.Route, now, null), ct);
        }
        using var wake = scopes.CreateScope();
        wake.ServiceProvider.GetService<Notifications.NotificationDispatcher>()?.Wake();
    }

    public async Task SignOutAsync(Guid id, CancellationToken ct)
    {
        var (account, sandboxId) = await SubscriptionAccountAsync(id, ct);
        await helper.RunAsync(sandboxId, account.Cli, "logout", null, HelperTimeout, ct);
        await UpdateAccountAsync(id, a =>
        {
            a.Status = CliAccountStatus.NotSignedIn;
            a.SignedInAt = null;
            a.CredentialExpiresAt = null;
            a.Plan = null;
            a.LastCheckError = null;
        }, ct);
    }

    // ---- checks -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The status check and, with <paramref name="limits"/>, the limit check (spec 28 §6.7). Answers once both ran, or
    /// with false after <see cref="CheckWait"/> while they go on (the result follows as an event).
    /// </summary>
    public async Task<bool> CheckAsync(Guid id, bool limits, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var account = await FindAsync(db, id, tracking: false, ct);
            limits &= account.Auth == CliAccountAuth.Subscription;
        }
        if (limits)
        {
            var now = time.GetUtcNow();
            var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.CheckMinIntervalSeconds));
            if (_lastLimitChecks.TryGetValue(id, out var last) && now - last < interval)
            {
                var error = new OtomoException("limits_check_too_soon", "Limits were checked a moment ago. Try again shortly.", 429);
                error.Details["retryAfter"] = (int)Math.Ceiling((interval - (now - last)).TotalSeconds);
                throw error;
            }
            _lastLimitChecks[id] = now;
        }
        var work = RunChecksAsync(id, limits);
        var finished = await Task.WhenAny(work, Task.Delay(CheckWait, time, ct));
        if (finished == work)
        {
            await work;
            return true;
        }
        return false;
    }

    /// <summary>Runs after a sign-in terminal closes (spec 28 §6.2 step 5).</summary>
    public Task RecheckAsync(Guid id) => RunChecksAsync(id, limits: false);

    private async Task RunChecksAsync(Guid id, bool limits)
    {
        var gate = _checkLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            CliAccount account;
            Guid sandboxId;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
                account = await FindAsync(db, id, tracking: true, CancellationToken.None);
                if (account.Auth == CliAccountAuth.ApiKey)
                {
                    var checkedAt = time.GetUtcNow();
                    await UpdateAccountAsync(id, x => x.LastCheckedAt = checkedAt, CancellationToken.None);
                    return;
                }
                sandboxId = (await CliAccountHelper.EnsureSandboxAsync(db, account, CancellationToken.None)).Id;
            }
            JsonElement status;
            try
            {
                status = await helper.RunAsync(sandboxId, account.Cli, "status", null, HelperTimeout, CancellationToken.None);
            }
            catch (OtomoException ex)
            {
                await UpdateAccountAsync(id, a => a.LastCheckError = Bounded(ex.Message), CancellationToken.None);
                return;
            }
            await UpdateAccountAsync(id, a => ApplyStatus(a, status), CancellationToken.None);
            if (!limits || !Bool(status, "signedIn"))
            {
                return;
            }
            try
            {
                var answer = await helper.RunAsync(sandboxId, account.Cli, "limits", null, HelperTimeout, CancellationToken.None);
                var observed = time.GetUtcNow();
                var windows = account.Cli == ExternalCliKind.Codex
                    ? answer.TryGetProperty("rateLimits", out var rateLimits) ? CliLimits.FromCodexRateLimits(rateLimits, observed, LimitSource.Check) : []
                    : CliLimits.ParseClaudeUsage(CliAccountHelper.Bounded(answer, "usage", 4000) ?? "", observed).Windows;
                var plan = CliAccountHelper.Bounded(answer, "plan", 100);
                await UpdateAccountAsync(id, a =>
                {
                    a.Limits = CliLimits.Merge(a.Limits, windows, LimitSource.Check);
                    a.Plan = plan ?? a.Plan;
                    a.LastCheckError = windows.Count == 0 ? "The CLI reported no limits." : null;
                }, CancellationToken.None);
                await NotifyLimitsAsync(id, CancellationToken.None);
            }
            catch (OtomoException ex)
            {
                await UpdateAccountAsync(id, a => a.LastCheckError = Bounded(ex.Message), CancellationToken.None);
            }
        }
        catch (OtomoException ex) when (ex.ErrorCode == "cli_account_not_found")
        {
            // Deleted while the check ran.
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The helper's <c>status</c> answer (§5.3); only documented fields, bounded.</summary>
    internal void ApplyStatus(CliAccount account, JsonElement status)
    {
        var now = time.GetUtcNow();
        account.LastCheckedAt = now;
        account.LastCheckError = null;
        ApplyVersions(account, status, changed: false);
        if (!Bool(status, "installed"))
        {
            account.CliVersion = null;
        }
        account.Plan = CliAccountHelper.Bounded(status, "plan", 100) ?? account.Plan;
        if (!Bool(status, "signedIn"))
        {
            account.Status = CliAccountStatus.NotSignedIn;
            account.SignedInAt = null;
            account.CredentialExpiresAt = null;
            return;
        }
        account.SignedInAt = Date(status, "signedInAt") ?? account.SignedInAt ?? now;
        account.CredentialExpiresAt = Date(status, "expiresAt");
        account.Status = Bool(status, "expired") || account.CredentialExpiresAt <= now ? CliAccountStatus.Expired : CliAccountStatus.SignedIn;
    }

    /// <summary>
    /// The version fields of a helper answer (<c>status</c>, <c>install</c>, <c>activate</c>): the active and the previous
    /// version. <paramref name="changed"/> stamps <c>CliUpdatedAt</c>; otherwise it is stamped when the active version differs.
    /// </summary>
    internal void ApplyVersions(CliAccount account, JsonElement answer, bool changed)
    {
        var version = CliAccountHelper.Bounded(answer, "cliVersion", 50);
        if (version is not null && account.CliVersion is not null && CliVersions.Parse(version) != CliVersions.Parse(account.CliVersion))
        {
            changed = true;
        }
        account.CliVersion = version ?? account.CliVersion;
        if (answer.TryGetProperty("previousVersion", out var previous))
        {
            // Only a SemVer string: a folder name of the account volume, untrusted (D16).
            account.PreviousCliVersion = previous.ValueKind == JsonValueKind.String ? Otomo.Server.Updates.SemanticVersion.TryParse(previous.GetString())?.ToString() : null;
        }
        if (changed)
        {
            account.CliUpdatedAt = time.GetUtcNow();
        }
    }

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? Date(JsonElement element, string name) =>
        CliAccountHelper.Bounded(element, name, 40) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToUniversalTime()
            : null;

    private static string Bounded(string text) => text.Length > 500 ? text[..500] : text;

    /// <summary>
    /// Changes an account's observed state (status, sign-in facts, limits, warnings) and publishes the event. A direct
    /// update, one at a time per account: checks and runs must not trip an open edit dialog's ETag, and must not lose
    /// each other's changes.
    /// </summary>
    public async Task UpdateAccountAsync(Guid id, Action<CliAccount> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var gate = _updateLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var a = await FindAsync(db, id, tracking: false, ct);
            change(a);
            await db.CliAccounts.Where(x => x.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.Status, a.Status)
                .SetProperty(x => x.CliVersion, a.CliVersion)
                .SetProperty(x => x.PreviousCliVersion, a.PreviousCliVersion)
                .SetProperty(x => x.CliUpdatedAt, a.CliUpdatedAt)
                .SetProperty(x => x.LastUpdateCheckAt, a.LastUpdateCheckAt)
                .SetProperty(x => x.LastUpdateError, a.LastUpdateError)
                .SetProperty(x => x.FailedCliVersion, a.FailedCliVersion)
                .SetProperty(x => x.Plan, a.Plan)
                .SetProperty(x => x.SignedInAt, a.SignedInAt)
                .SetProperty(x => x.CredentialExpiresAt, a.CredentialExpiresAt)
                .SetProperty(x => x.Limits, a.Limits)
                .SetProperty(x => x.WarnedWindows, a.WarnedWindows)
                .SetProperty(x => x.LastCheckedAt, a.LastCheckedAt)
                .SetProperty(x => x.LastCheckError, a.LastCheckError), ct);
        }
        finally
        {
            gate.Release();
        }
        await PublishAsync(id, ct);
    }

    /// <summary>
    /// Agent sandboxes follow a new, changed or no longer default account in the background (spec 28 §6.5); a sandbox in
    /// use changes at its next start or run.
    /// </summary>
    private void RefreshMountsSoon()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await sandboxes.RefreshMountsAsync(without: null, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRefreshFailed(ex);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// A run's commit changed the account's limits (spec 28 §6.7): publishes <c>cliAccount.updated</c>. Idempotent; the
    /// broadcaster may call it twice for one change.
    /// </summary>
    public async Task LimitsObservedAsync(Guid id, CancellationToken ct)
    {
        await PublishAsync(id, ct);
        await NotifyLimitsAsync(id, ct);
    }

    /// <summary>
    /// <c>cliLimit</c> notifications (spec 28 §6.8): once per window and reset period when its use reaches
    /// <c>WarnAtPercent</c>, and once when it is reached. <c>WarnedWindows</c> holds <c>&lt;key&gt;@&lt;reset&gt;:warn|reached</c>
    /// marks of the current periods only. <c>WarnAtPercent = 0</c> turns them off. Idempotent.
    /// </summary>
    public async Task NotifyLimitsAsync(Guid id, CancellationToken ct)
    {
        var gate = _updateLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        var notes = new List<(string Title, string Body)>();
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var a = await db.CliAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a is null || a.WarnAtPercent <= 0 || CliLimits.Present(a.Limits, time.GetUtcNow()) is not { } snapshot)
            {
                return;
            }
            var marks = new List<string>();
            foreach (var w in snapshot.Windows)
            {
                var period = $"{w.Key}@{w.ResetsAt?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "-"}:";
                marks.AddRange(a.WarnedWindows.Where(m => m.StartsWith(period, StringComparison.Ordinal)));
                var reached = w.State == LimitState.Reached;
                var warn = reached || (w.UsedPercent is { } used && used >= a.WarnAtPercent);
                var resets = w.ResetsAt is { } at ? $"Resets {at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC." : "";
                if (reached && !marks.Contains(period + "reached"))
                {
                    notes.Add(($"{a.Name}: {w.Label} limit reached", resets));
                }
                else if (warn && !reached && !marks.Contains(period + "warn"))
                {
                    notes.Add(($"{a.Name}: {w.Label} limit at {w.UsedPercent?.ToString("0", CultureInfo.InvariantCulture)} %", resets));
                }
                // Reached also counts as warned: a later report below 100 % in the same period stays quiet.
                if (warn && !marks.Contains(period + "warn"))
                {
                    marks.Add(period + "warn");
                }
                if (reached && !marks.Contains(period + "reached"))
                {
                    marks.Add(period + "reached");
                }
            }
            if (marks.SequenceEqual(a.WarnedWindows))
            {
                return;
            }
            var now = time.GetUtcNow();
            await db.CliAccounts.Where(x => x.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.WarnedWindows, marks), ct);
            if (notes.Count == 0)
            {
                return;
            }
            var owners = await db.WorkspaceMembers.AsNoTracking().Where(m => m.WorkspaceId == db.CurrentWorkspaceId).Select(m => m.UserId).ToListAsync(ct);
            var created = new List<Notification>();
            foreach (var (title, body) in notes)
            {
                foreach (var owner in owners)
                {
                    created.Add(new Notification
                    {
                        UserId = owner,
                        Kind = NotificationKind.CliLimit,
                        Title = title.Length > 200 ? title[..200] : title,
                        Body = body,
                        Route = LimitsRoute,
                        CreatedAt = now,
                    });
                }
            }
            db.Notifications.AddRange(created);
            await db.SaveChangesAsync(ct);
            var events = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
            foreach (var n in created.DistinctBy(n => (n.Title, n.Body)))
            {
                await events.PublishAsync(Topics.Workspace, Otomo.Runtime.RuntimeEvents.NotificationCreated,
                    new Otomo.Runtime.Tasks.NotificationEventData(n.Id, n.Kind, n.Title, n.Body, n.Route, now, null), ct);
            }
        }
        finally
        {
            gate.Release();
        }
        if (notes.Count > 0)
        {
            using var wake = scopes.CreateScope();
            wake.ServiceProvider.GetService<Notifications.NotificationDispatcher>()?.Wake();
        }
    }

    /// <summary>Where a limit notification leads: the CLI accounts in Settings → Model providers.</summary>
    public const string LimitsRoute = "/settings/providers";

    // ---- events -----------------------------------------------------------------------------------------------------------

    /// <summary><c>cliAccount.updated</c>, at most once per second per account; a later change inside the second is sent at its end.</summary>
    public async Task PublishAsync(Guid id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_lastEvents.TryGetValue(id, out var last) && now - last < TimeSpan.FromSeconds(1))
        {
            if (_pendingEvents.TryAdd(id, 0))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1) - (now - last), time, CancellationToken.None);
                        _pendingEvents.TryRemove(id, out _);
                        _lastEvents[id] = time.GetUtcNow();
                        await SendAsync(UpdatedEvent, id, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        LogEventFailed(ex, id);
                    }
                }, CancellationToken.None);
            }
            return;
        }
        _lastEvents[id] = now;
        await SendAsync(UpdatedEvent, id, ct);
    }

    /// <summary>The event publisher is scoped; this service is a singleton.</summary>
    private async Task SendAsync(string type, Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventPublisher>().PublishAsync(Topics.Workspace, type, new { id }, ct);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Signing out of CLI account {AccountId} before deleting it failed")]
    private partial void LogSignOutFailed(Exception ex, Guid accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing the update of CLI account {AccountId} failed")]
    private partial void LogEventFailed(Exception ex, Guid accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Updating the CLI account mounts of agent sandboxes failed")]
    private partial void LogRefreshFailed(Exception ex);
}
