using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Skills;
using Otomo.Sandbox;
using Otomo.Sandbox.Bridge;
using Otomo.Sandbox.Docker;
using Otomo.Server.Realtime;

namespace Otomo.Server.Sandboxes;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary><c>sandbox.status</c> on the workspace topic (spec 03 §6).</summary>
public sealed record SandboxStatusEvent(Guid SandboxId, Guid? AgentId, SandboxStatus Status, string? Stage, string? ErrorCode);

/// <summary>
/// Spec 09 §6.3 on top of <see cref="ISandboxProvider"/>: one async lock per sandbox, status rows and events, failure
/// codes, first-time setup, startup script and the host bridge. Safe to rerun: every step converges on deterministic
/// names (container, volume, network, image tag) and the intent (<c>Provisioning</c>) is saved before side effects, so a
/// durable tool task that reruns after a crash just ensures again (spec 09 §9.1).
/// </summary>
public sealed partial class SandboxManager(
    ISandboxProvider provider,
    SandboxEngine engine,
    BridgeHub bridge,
    IServiceScopeFactory scopes,
    Microsoft.Extensions.Options.IOptions<SandboxOptions> options,
    TimeProvider time,
    ILogger<SandboxManager> log) : ISandboxManager, IAsyncDisposable
{
    public const string StatusEvent = "sandbox.status";
    public static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Guid, LiveSandbox> _live = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _touched = new();
    private readonly ConcurrentDictionary<Guid, int> _attached = new();

    // Agent → its own sandbox, for sandboxes that went live in this process.
    private readonly ConcurrentDictionary<Guid, Guid> _agentSandboxes = new();

    // Sandboxes whose session secrets folder was emptied in this process (spec 30 §6.4).
    private readonly ConcurrentDictionary<Guid, bool> _secretsCleared = new();

    private sealed record LiveSandbox(ISandboxSession Session, SandboxRuntimeInfo Runtime);

    /// <summary>Raised after a sandbox's status row changed (for tests and the reaper).</summary>
    public event Action<SandboxStatusEvent>? StatusChanged;

    public async Task<ISandboxSession> GetSessionAsync(Guid agentId, CancellationToken ct)
    {
        Guid sandboxId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct)
                ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
            var config = await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
            if (agent.SandboxId is not { } id || config?.Sandbox.Enabled != true)
            {
                throw OtomoException.Conflict("sandbox_disabled", "This agent has no sandbox. Turn it on in the agent's settings.");
            }
            sandboxId = id;
        }
        return await EnsureRunningAsync(sandboxId, recreate: false, ct);
    }

    /// <summary>
    /// The agent's sandbox for an external CLI run (spec 28 §6.5): when the running container's account mounts differ
    /// from the agent's current ones and nothing else uses it (no other run, no attached client), it is recreated first;
    /// otherwise the run gets the container as it is.
    /// </summary>
    public async Task<ISandboxSession> PrepareRunSandboxAsync(Guid agentId, Guid runId, CancellationToken ct)
    {
        var session = await GetSessionAsync(agentId, ct);
        Guid sandboxId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var agent = await db.Agents.AsNoTracking().FirstAsync(a => a.Id == agentId, ct);
            sandboxId = agent.SandboxId!.Value;
            var config = await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
            var desired = SandboxMount.Revision(await Otomo.Server.CliAccounts.CliAccountMounts.ForAgentAsync(db, config, without: null, ct));
            if (!_live.TryGetValue(sandboxId, out var live) || live.Runtime.MountRevision == desired)
            {
                return session;
            }
            if (IsAttached(sandboxId) || await db.Runs.AnyAsync(r => r.AgentId == agentId && r.Id != runId && r.Status == RunStatus.Running, ct))
            {
                LogMountsDeferred(sandboxId);
                return session;
            }
        }
        LogMountsChanged(sandboxId);
        return await EnsureRunningAsync(sandboxId, recreate: true, ct);
    }

    /// <summary>
    /// Brings every agent sandbox's account mounts up to date (spec 28 §6.5): an idle running sandbox is recreated, a
    /// stopped container is removed (the next start creates it). A sandbox in use keeps its mounts; the result counts
    /// those. <paramref name="without"/> leaves out an account that is being deleted: its row still exists, so idle
    /// containers that mount it are removed rather than recreated.
    /// </summary>
    public async Task<int> RefreshMountsAsync(Guid? without, CancellationToken ct)
    {
        var stale = new List<(Guid Id, Guid AgentId, SandboxStatus Status)>();
        HashSet<Guid> busyAgents;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var rows = await db.Sandboxes.AsNoTracking()
                .Where(s => s.Purpose == SandboxPurpose.Agent && s.AgentId != null && s.ProviderRef != null && s.Status != SandboxStatus.Deleting)
                .Join(db.Agents, s => s.AgentId, a => (Guid?)a.Id, (s, a) => new { s.Id, AgentId = a.Id, s.Status, s.MountRevision, a.CurrentVersionId })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                var config = await db.AgentVersions.AsNoTracking().Where(v => v.Id == row.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
                var desired = SandboxMount.Revision(await Otomo.Server.CliAccounts.CliAccountMounts.ForAgentAsync(db, config, without, ct));
                var current = _live.TryGetValue(row.Id, out var live) ? live.Runtime.MountRevision : row.MountRevision;
                if ((string.IsNullOrEmpty(current) ? null : current) != desired)
                {
                    stale.Add((row.Id, row.AgentId, row.Status));
                }
            }
            var agentIds = stale.Select(s => s.AgentId).Distinct().ToArray();
            busyAgents = [.. await db.Runs.Where(r => agentIds.Contains(r.AgentId) && (r.Status == RunStatus.Running || r.Status == RunStatus.Queued))
                .Select(r => r.AgentId).Distinct().ToListAsync(ct)];
        }
        var busy = 0;
        foreach (var (id, agentId, status) in stale)
        {
            if (busyAgents.Contains(agentId) || IsAttached(id))
            {
                LogMountsDeferred(id);
                busy++;
            }
            else if (IsLive(id) && without is null)
            {
                LogMountsChanged(id);
                await EnsureRunningAsync(id, recreate: true, touch: false, ct);
            }
            else
            {
                await StopAsync(id, status is SandboxStatus.Running or SandboxStatus.Provisioning ? SandboxStatus.Stopped : status, removeContainer: true, ct);
            }
        }
        return busy;
    }

    /// <summary>A session for a sandbox that runs now, without starting it; null otherwise.</summary>
    public ISandboxSession? TryGetLiveSession(Guid sandboxId) => _live.TryGetValue(sandboxId, out var live) ? live.Session : null;

    public bool IsLive(Guid sandboxId) => _live.ContainsKey(sandboxId);

    /// <summary>The live session of the agent's own sandbox; null when it isn't running (this never starts it).</summary>
    public ISandboxSession? TryGetLiveSessionOfAgent(Guid agentId) =>
        _agentSandboxes.TryGetValue(agentId, out var sandboxId) ? TryGetLiveSession(sandboxId) : null;

    public async Task<SandboxStatus> GetStatusAsync(Guid sandboxId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        return await db.Sandboxes.Where(s => s.Id == sandboxId).Select(s => (SandboxStatus?)s.Status).FirstOrDefaultAsync(ct)
            ?? throw OtomoException.NotFound("sandbox_not_found", "The sandbox does not exist.");
    }

    public void Touch(Guid sandboxId)
    {
        var now = time.GetUtcNow();
        var last = _touched.GetOrAdd(sandboxId, DateTimeOffset.MinValue);
        if (now - last < TouchInterval || !_touched.TryUpdate(sandboxId, now, last))
        {
            return;
        }
        _ = SaveTouchAsync(sandboxId, now);
    }

    private async Task SaveTouchAsync(Guid sandboxId, DateTimeOffset now)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            await db.Sandboxes.Where(s => s.Id == sandboxId).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastActiveAt, now), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogTouchFailed(ex, sandboxId);
        }
    }

    /// <summary>
    /// Makes the sandbox run (§6.3) and returns a session. <paramref name="recreate"/> replaces the container (rebuild).
    /// Failures set <c>Failed</c> with <c>LastErrorCode</c> and throw 503 <c>sandbox_unavailable</c>.
    /// </summary>
    public Task<ISandboxSession> EnsureRunningAsync(Guid sandboxId, bool recreate, CancellationToken ct) => EnsureRunningAsync(sandboxId, recreate, touch: true, ct);

    /// <summary>Like <see cref="EnsureRunningAsync(Guid, bool, CancellationToken)"/>; reconciliation passes <paramref name="touch"/> false, so its health check is not activity.</summary>
    public async Task<ISandboxSession> EnsureRunningAsync(Guid sandboxId, bool recreate, bool touch, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(sandboxId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!recreate && _live.TryGetValue(sandboxId, out var live) && await IsHealthyAsync(live.Session, ct))
            {
                if (touch)
                {
                    Touch(sandboxId);
                }
                return live.Session;
            }
            return await ProvisionAsync(sandboxId, recreate, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Marks the sandbox as in use by a client that is not a session call (an attached terminal, a live view), so the
    /// reaper does not suspend it. Dispose the lease when the client leaves.
    /// </summary>
    public IDisposable Attach(Guid sandboxId)
    {
        _attached.AddOrUpdate(sandboxId, 1, (_, n) => n + 1);
        Touch(sandboxId);
        return new Lease(this, sandboxId);
    }

    public bool IsAttached(Guid sandboxId) => _attached.TryGetValue(sandboxId, out var n) && n > 0;

    private sealed class Lease(SandboxManager manager, Guid sandboxId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                manager._attached.AddOrUpdate(sandboxId, 0, (_, n) => Math.Max(0, n - 1));
                manager.Touch(sandboxId);
            }
        }
    }

    /// <summary>
    /// Records what reconciliation saw (§6.5) under the sandbox's lock: forgets the live session and sets the status
    /// when it differs. Returns false when the row is gone.
    /// </summary>
    public async Task<bool> ObserveAsync(Guid sandboxId, SandboxStatus status, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(sandboxId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var sandbox = await db.Sandboxes.FirstOrDefaultAsync(s => s.Id == sandboxId, ct);
            if (sandbox is null)
            {
                return false;
            }
            await ForgetAsync(sandboxId);
            if (sandbox.Status != status)
            {
                sandbox.Status = status;
                await SaveStatusAsync(scope, db, sandbox, null, ct);
            }
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Stops the container (user stop → <c>Stopped</c>, idle → <c>Suspended</c>); the volume stays.</summary>
    public Task StopAsync(Guid sandboxId, SandboxStatus target, CancellationToken ct) => StopAsync(sandboxId, target, removeContainer: false, ct);

    /// <summary>
    /// Like <see cref="StopAsync(Guid, SandboxStatus, CancellationToken)"/>; <paramref name="removeContainer"/> also removes
    /// the container, so the next start creates it from the template's current revision (auto rebuild, §6.6).
    /// </summary>

    public async Task StopAsync(Guid sandboxId, SandboxStatus target, bool removeContainer, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(sandboxId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var sandbox = await FindAsync(db, sandboxId, ct);
            await ForgetAsync(sandboxId);
            if (sandbox.Status is SandboxStatus.None)
            {
                return;
            }
            if (removeContainer)
            {
                await provider.RemoveContainerAsync(sandbox, ct);
                sandbox.ProviderRef = null;
                sandbox.HostPort = null;
            }
            else
            {
                await provider.StopAsync(sandbox, ct);
            }
            sandbox.Status = target;
            await SaveStatusAsync(scope, db, sandbox, null, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Deletes container, volume and network; the next use provisions a fresh sandbox (§5.6 <c>DELETE …/data</c>).</summary>
    public async Task DeleteDataAsync(Guid sandboxId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(sandboxId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var sandbox = await FindAsync(db, sandboxId, ct);
            await ForgetAsync(sandboxId);
            sandbox.Status = SandboxStatus.Deleting;
            await SaveStatusAsync(scope, db, sandbox, null, ct);
            await provider.DeleteAsync(sandbox, ct);

            // Like a sandbox that was never provisioned: it follows the agent's current template and resources.
            var config = await db.Agents.Where(a => (Guid?)a.Id == sandbox.AgentId)
                .Join(db.AgentVersions, a => a.CurrentVersionId, v => v.Id, (a, v) => v.Config).FirstOrDefaultAsync(ct);
            if (config is not null)
            {
                sandbox.TemplateId = config.Sandbox.TemplateId ?? WellKnownIds.DefaultSandboxTemplate;
                sandbox.Resources = config.Sandbox.Resources;
            }
            sandbox.Status = SandboxStatus.None;
            sandbox.ProviderRef = null;
            sandbox.ImageTag = null;
            sandbox.HostPort = null;
            sandbox.TemplateRevision = "";
            sandbox.LastErrorCode = null;
            sandbox.LastErrorMessage = null;
            await SaveStatusAsync(scope, db, sandbox, null, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Forgets a sandbox whose container went away behind otomo's back (reconciliation).</summary>
    public Task ForgetAsync(Guid sandboxId)
    {
        _live.TryRemove(sandboxId, out _);
        return bridge.CloseAsync(sandboxId);
    }

    private async Task<ISandboxSession> ProvisionAsync(Guid sandboxId, bool recreate, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        var sandbox = await FindAsync(db, sandboxId, ct);
        using var logScope = log.BeginScope(new Dictionary<string, object> { ["SandboxId"] = sandbox.Id, ["AgentId"] = (object?)sandbox.AgentId ?? "" });
        await engine.RequireAvailableAsync(ct);

        if (sandbox.Purpose == SandboxPurpose.CliAccount)
        {
            return await ProvisionAccountAsync(scope, db, sandbox, recreate, ct);
        }
        var agent = await db.Agents.AsNoTracking().FirstAsync(a => (Guid?)a.Id == sandbox.AgentId, ct);
        var template = await db.SandboxTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == sandbox.TemplateId, ct)
            ?? throw OtomoException.Conflict("template_not_found", "The sandbox's template no longer exists. Pick another template in the agent's settings.");
        var agentConfig = await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
        var mounts = await Otomo.Server.CliAccounts.CliAccountMounts.ForAgentAsync(db, agentConfig, without: null, ct);

        await ForgetAsync(sandboxId);
        sandbox.Status = SandboxStatus.Provisioning;
        sandbox.LastErrorCode = null;
        sandbox.LastErrorMessage = null;
        await SaveStatusAsync(scope, db, sandbox, SandboxStages.Building, ct);

        var progress = new SyncProgress<SandboxProgress>(p =>
        {
            LogProgress(p.Stage, p.Message);
            _ = PublishAsync(new SandboxStatusEvent(sandbox.Id, sandbox.AgentId, SandboxStatus.Provisioning, p.Stage, null));
        });
        // Every secret value revealed for this sandbox; setup output and error messages are redacted against all of them.
        var revealed = new List<string>();
        string Redact(string text)
        {
            foreach (var value in revealed.Where(v => v.Length >= 4).OrderByDescending(v => v.Length))
            {
                text = text.Replace(value, "***", StringComparison.Ordinal);
            }
            return text;
        }
        var setupLog = new SyncProgress<string>(line => LogSetup(Redact(line)));
        try
        {
            var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
            var environment = await EnvironmentAsync(db, secrets, sandbox, template, ct);
            revealed.AddRange(template.SecretEnvVars.Keys.Select(k => environment[k]));
            if (mounts.Count > 0)
            {
                environment["OTOMO_CLI_ACCOUNTS"] = string.Join(',', mounts.Select(m => m.Target));
            }
            var launch = new SandboxLaunch(agent.Slug, environment, recreate) { Mounts = mounts };
            var runtime = await provider.EnsureRunningAsync(sandbox, template, launch, progress, ct);
            var session = provider.OpenSession(sandbox, runtime, () => Touch(sandboxId));

            progress.Report(new SandboxProgress(SandboxStages.Setup));
            var repoSecrets = new Dictionary<Guid, string>();
            foreach (var id in template.Repos.Where(r => r.SecretId is not null).Select(r => r.SecretId!.Value).Distinct())
            {
                repoSecrets[id] = await secrets.RevealAsync(id, $"sandbox {sandbox.Id}: repo clone", ct);
                revealed.Add(repoSecrets[id]);
            }
            // A container built from an older revision keeps it until it is rebuilt (§6.6): the new setup runs then.
            if (runtime.TemplateRevision == template.Revision && await SandboxSetup.EnsureSetupAsync(session, template, repoSecrets, setupLog, ct))
            {
                LogSetupDone(template.Revision);
            }
            await SyncSkillsAsync(scope, db, session, agent.CurrentVersionId, ct);
            if (runtime.Started)
            {
                // Every start (§6.3 step 7); a container that was already running (server restart) keeps its processes.
                await SandboxSetup.RunStartupAsync(session, template, setupLog, ct);
            }

            if (!runtime.Started && _secretsCleared.TryAdd(sandbox.Id, true))
            {
                // A container that was running before this server process: its session secret files belong to a store
                // that is gone (spec 30 §6.4). A freshly started one has an empty tmpfs.
                await ClearSessionSecretsAsync(session, ct);
            }
            _live[sandbox.Id] = new LiveSandbox(session, runtime);
            _agentSandboxes[agent.Id] = sandbox.Id;
            bridge.Open(new BridgeIdentity(sandbox.WorkspaceId, agent.Id, sandbox.Id), c => Task.FromResult(
                TryGetLiveSession(sandboxId) ?? throw new OtomoException("sandbox_unavailable", "The sandbox is not running.", 503)));

            sandbox.Status = SandboxStatus.Running;
            sandbox.ProviderRef = runtime.ContainerId;
            sandbox.HostPort = runtime.HostPort;
            sandbox.ImageTag = runtime.ImageTag;
            sandbox.TemplateRevision = runtime.TemplateRevision;
            sandbox.MountRevision = runtime.MountRevision;
            sandbox.LastActiveAt = time.GetUtcNow();
            _touched[sandbox.Id] = sandbox.LastActiveAt.Value;
            await SaveStatusAsync(scope, db, sandbox, SandboxStages.Ready, ct);
            LogRunning(runtime.ImageTag, runtime.ContainerId);
            return session;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up; the container may be half made. The next ensure (or reconciliation) converges.
            await ForgetAsync(sandboxId);
            sandbox.Status = SandboxStatus.Stopped;
            await SaveStatusAsync(scope, db, sandbox, null, CancellationToken.None);
            throw;
        }
        catch (OtomoException ex)
        {
            await ForgetAsync(sandboxId);
            var code = ex is SandboxProvisioningException ? ex.ErrorCode : ex.ErrorCode is "sandbox_unavailable" ? SandboxProvisioningException.HealthTimeout : ex.ErrorCode;
            sandbox.Status = SandboxStatus.Failed;
            sandbox.LastErrorCode = code;
            var message = Redact(ex.Message);
            sandbox.LastErrorMessage = message.Length > 2000 ? message[..2000] : message;
            await SaveStatusAsync(scope, db, sandbox, null, CancellationToken.None);
            LogFailed(code, sandbox.LastErrorMessage); // the exception's own message may hold secrets
            if (ex.StatusCode is 400 or 409)
            {
                throw; // a problem with the configuration, not the sandbox
            }
            var error = new OtomoException("sandbox_unavailable", $"The sandbox could not start ({code}): {sandbox.LastErrorMessage}", 503);
            error.Details["reason"] = code;
            throw error;
        }
    }

    /// <summary>
    /// Template env vars, the template's secret env vars (decrypted now: v1 limitation, §8) and otomo's own variables.
    /// Secrets that hold a model provider's API key are refused: model keys never go into a sandbox (D5).
    /// </summary>
    private static async Task<Dictionary<string, string>> EnvironmentAsync(OtomoDbContext db, ISecretStore secrets, Sandbox sandbox, SandboxTemplate template,
        CancellationToken ct)
    {
        var env = new Dictionary<string, string>(template.EnvVars, StringComparer.Ordinal);
        if (template.SecretEnvVars.Count > 0)
        {
            var ids = template.SecretEnvVars.Values.ToArray();
            var modelKeys = await db.ProviderConnections.AsNoTracking()
                .Where(c => c.ApiKeySecretId != null && ids.Contains(c.ApiKeySecretId.Value)).Select(c => c.Name).ToListAsync(ct);
            if (modelKeys.Count > 0)
            {
                throw OtomoException.Validation("model_key_in_sandbox",
                    $"The template passes the API key of the model provider connection {modelKeys[0]} into the sandbox. Model keys never go into sandboxes.");
            }
            foreach (var (name, secretId) in template.SecretEnvVars)
            {
                env[name] = await secrets.RevealAsync(secretId, $"sandbox {sandbox.Id}: env {name}", ct);
            }
        }
        env["OTOMO_AGENT_ID"] = sandbox.AgentId?.ToString() ?? "";
        env["OTOMO_SANDBOX_ID"] = sandbox.Id.ToString();
        env["OTOMO_TEMPLATE_REVISION"] = template.Revision;
        return env;
    }

    /// <summary>
    /// The small container of a CLI account (spec 28 §6.6): otomo's base image, the account volume at
    /// <c>/otomo/accounts/&lt;cli&gt;</c>, UTC, no template, no setup, no skills and no host bridge.
    /// </summary>
    private async Task<ISandboxSession> ProvisionAccountAsync(AsyncServiceScope scope, OtomoDbContext db, Sandbox sandbox, bool recreate, CancellationToken ct)
    {
        var account = await db.CliAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == sandbox.CliAccountId, ct)
            ?? throw OtomoException.NotFound("cli_account_not_found", "The CLI account does not exist.");
        var template = AccountTemplate(options.Value.BaseImage);
        await ForgetAsync(sandbox.Id);
        sandbox.Status = SandboxStatus.Provisioning;
        sandbox.LastErrorCode = null;
        sandbox.LastErrorMessage = null;
        await SaveStatusAsync(scope, db, sandbox, SandboxStages.Building, ct);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TZ"] = "UTC",
            ["OTOMO_SANDBOX_ID"] = sandbox.Id.ToString(),
            ["OTOMO_CLI_ACCOUNT"] = Otomo.Core.CliAccounts.CliAccountPaths.Slug(account.Cli),
            ["CODEX_HOME"] = Otomo.Core.CliAccounts.CliAccountPaths.CodexHome,
        };
        try
        {
            var launch = new SandboxLaunch("cli-" + Otomo.Core.CliAccounts.CliAccountPaths.Slug(account.Cli), environment, recreate)
            {
                VolumeTarget = Otomo.Core.CliAccounts.CliAccountPaths.Mount(account.Cli),
            };
            var runtime = await provider.EnsureRunningAsync(sandbox, template, launch, null, ct);
            var session = provider.OpenSession(sandbox, runtime, () => Touch(sandbox.Id));
            _live[sandbox.Id] = new LiveSandbox(session, runtime);
            sandbox.Status = SandboxStatus.Running;
            sandbox.ProviderRef = runtime.ContainerId;
            sandbox.HostPort = runtime.HostPort;
            sandbox.ImageTag = runtime.ImageTag;
            sandbox.TemplateRevision = runtime.TemplateRevision;
            sandbox.LastActiveAt = time.GetUtcNow();
            _touched[sandbox.Id] = sandbox.LastActiveAt.Value;
            await SaveStatusAsync(scope, db, sandbox, SandboxStages.Ready, ct);
            return session;
        }
        catch (OtomoException ex)
        {
            await ForgetAsync(sandbox.Id);
            sandbox.Status = SandboxStatus.Failed;
            sandbox.LastErrorCode = ex.ErrorCode;
            sandbox.LastErrorMessage = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
            await SaveStatusAsync(scope, db, sandbox, null, CancellationToken.None);
            var error = new OtomoException("sandbox_unavailable", $"The CLI account's sandbox could not start ({ex.ErrorCode}): {sandbox.LastErrorMessage}", 503);
            error.Details["reason"] = ex.ErrorCode;
            throw error;
        }
    }

    /// <summary>The template of every account sandbox: the base image as it is (no build), with no scripts.</summary>
    internal static SandboxTemplate AccountTemplate(string baseImage) => new()
    {
        Id = Guid.Empty,
        Name = "cli-account",
        BaseImage = baseImage,
        Revision = "cli-account",
    };

    private static async Task<bool> IsHealthyAsync(ISandboxSession session, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await session.HealthAsync(timeout.Token);
            return true;
        }
        catch (OtomoException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Skills into <c>~/.otomo/skills</c> (spec 12 §6); a failure is logged and retried when a tool next uses the sandbox.</summary>
    private async Task SyncSkillsAsync(AsyncServiceScope scope, OtomoDbContext db, ISandboxSession session, Guid? versionId, CancellationToken ct)
    {
        var config = await db.AgentVersions.AsNoTracking().Where(v => v.Id == versionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
        var output = config?.OutputTypeId is { } outputTypeId ? await db.OutputTypes.AsNoTracking().FirstOrDefaultAsync(o => o.Id == outputTypeId, ct) : null;
        var skillIds = config is null ? [] : Otomo.Runtime.Outputs.EffectiveSkills.IdsOf(config, output);
        try
        {
            var result = await SkillSync.SyncAsync(session, scope.ServiceProvider, skillIds, ct);
            if (result.Uploaded.Count + result.Removed.Count > 0)
            {
                LogSkillsSynced(result.Uploaded.Count, result.Removed.Count);
            }
        }
        catch (OtomoException ex)
        {
            LogSkillSyncFailed(ex.ErrorCode);
        }
        try
        {
            var templates = await Otomo.Runtime.Outputs.TemplateSync.SyncAsync(session, scope.ServiceProvider, config, ct);
            if (templates.Uploaded.Count + templates.Removed.Count > 0)
            {
                LogTemplatesSynced(templates.Uploaded.Count, templates.Removed.Count);
            }
        }
        catch (OtomoException ex)
        {
            LogTemplateSyncFailed(ex.ErrorCode);
        }
    }

    private static async Task<Sandbox> FindAsync(OtomoDbContext db, Guid sandboxId, CancellationToken ct) =>
        await db.Sandboxes.FirstOrDefaultAsync(s => s.Id == sandboxId, ct)
        ?? throw OtomoException.NotFound("sandbox_not_found", "The sandbox does not exist.");

    private async Task SaveStatusAsync(AsyncServiceScope scope, OtomoDbContext db, Sandbox sandbox, string? stage, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var e = new SandboxStatusEvent(sandbox.Id, sandbox.AgentId, sandbox.Status, stage, sandbox.LastErrorCode);
        await PublishAsync(scope.ServiceProvider.GetRequiredService<IEventPublisher>(), e);
        StatusChanged?.Invoke(e);
    }

    private async Task PublishAsync(SandboxStatusEvent e)
    {
        await using var scope = scopes.CreateAsyncScope();
        await PublishAsync(scope.ServiceProvider.GetRequiredService<IEventPublisher>(), e);
    }

    private static async Task PublishAsync(IEventPublisher events, SandboxStatusEvent e)
    {
        try
        {
            await events.PublishAsync(Topics.Workspace, StatusEvent, e, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Events are hints for the UI.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _live.Clear();
        foreach (var gate in _locks.Values)
        {
            gate.Dispose();
        }
        await Task.CompletedTask;
    }

    /// <summary>Reports on the caller's thread, in order.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private async Task ClearSessionSecretsAsync(ISandboxSession session, CancellationToken ct)
    {
        try
        {
            await Otomo.Runtime.SessionSecrets.SessionSecretFiles.ClearAsync(session, ct);
        }
        catch (OtomoException ex)
        {
            LogSecretsClearFailed(ex.ErrorCode);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not empty the session secrets folder of a sandbox: {ErrorCode}")]
    private partial void LogSecretsClearFailed(string errorCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox provisioning: {Stage} {Message}")]
    private partial void LogProgress(string stage, string? message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox setup: {Line}")]
    private partial void LogSetup(string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox setup for revision {Revision} finished")]
    private partial void LogSetupDone(string revision);

    [LoggerMessage(Level = LogLevel.Information, Message = "Synced skills into the sandbox: {Uploaded} uploaded, {Removed} removed")]
    private partial void LogSkillsSynced(int uploaded, int removed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skill sync into the sandbox failed ({ErrorCode}); it is retried when a tool uses the sandbox")]
    private partial void LogSkillSyncFailed(string errorCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Synced output templates into the sandbox: {Uploaded} uploaded, {Removed} removed")]
    private partial void LogTemplatesSynced(int uploaded, int removed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Output template sync into the sandbox failed ({ErrorCode}); it is retried when a tool uses the sandbox")]
    private partial void LogTemplateSyncFailed(string errorCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox running from image {ImageTag} (container {ContainerId})")]
    private partial void LogRunning(string imageTag, string? containerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sandbox failed: {ErrorCode} {ErrorMessage}")]
    private partial void LogFailed(string errorCode, string errorMessage);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Saving LastActiveAt of sandbox {SandboxId} failed")]
    private partial void LogTouchFailed(Exception ex, Guid sandboxId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox {SandboxId} is recreated with its current CLI account mounts")]
    private partial void LogMountsChanged(Guid sandboxId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox {SandboxId} is in use; its CLI account mounts change at its next start")]
    private partial void LogMountsDeferred(Guid sandboxId);
}
