using System.Collections.Concurrent;
using System.Text;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.ExternalHarness;

/// <summary>The adapters by CLI.</summary>
public sealed class ExternalCliAdapters(IEnumerable<IExternalCliAdapter> adapters)
{
    private readonly Dictionary<ExternalCliKind, IExternalCliAdapter> _byKind = adapters.ToDictionary(a => a.Kind);

    public IExternalCliAdapter Get(ExternalCliKind kind) =>
        _byKind.TryGetValue(kind, out var adapter) ? adapter : throw new OtomoException("external_cli_unsupported", $"There is no adapter for {kind}.", 400);
}

/// <summary>
/// An external agent's CLI status (spec 08 §6.1). <see cref="Ready"/>: installed, and signed in or using an API key.
/// <see cref="Path"/>: the binary that runs (the agent's own install or a mounted account's, spec 28 §6.14).
/// </summary>
public sealed record ExternalCliStatus(
    ExternalCliKind Cli,
    ExternalCliAuth Auth,
    bool Installed,
    string? Version,
    bool SignedIn,
    DateTimeOffset CheckedAt,
    string? Path = null)
{
    public bool Ready => Installed && (SignedIn || Auth is ExternalCliAuth.ApiKey or ExternalCliAuth.Account);
}

/// <summary>The last status checked per agent (in memory; a restart checks again).</summary>
public sealed class ExternalCliStatusCache
{
    private readonly ConcurrentDictionary<Guid, ExternalCliStatus> _last = new();

    public ExternalCliStatus? Get(Guid agentId) => _last.TryGetValue(agentId, out var status) ? status : null;

    public void Set(Guid agentId, ExternalCliStatus status) => _last[agentId] = status;

    public void Forget(Guid agentId) => _last.TryRemove(agentId, out _);
}

/// <summary>A piece of the install process's output.</summary>
public sealed record CliProcessOutput(string ProcessId, string Status, int? ExitCode, string Text, long NextOffset);

/// <summary>
/// Status checks and the install action for external CLI agents (spec 08 §6.1, EH-02). The last result per agent is kept
/// in memory; a check needs the sandbox and starts it. Credentials are only checked for existence.
/// </summary>
public sealed class ExternalCliStatusService(
    ISandboxManager sandboxes, IRuntimeStore store, ExternalCliAdapters adapters, ExternalCliStatusCache cache, TimeProvider time)
{
    /// <summary>The last status checked for the agent, if any.</summary>
    public ExternalCliStatus? Last(Guid agentId) => cache.Get(agentId);

    /// <summary>Checks the agent's CLI in its sandbox (which starts if needed) and remembers the result.</summary>
    public async Task<ExternalCliStatus> CheckAsync(Guid agentId, CancellationToken ct)
    {
        var cli = await ConfigAsync(agentId, ct);
        var session = await sandboxes.GetSessionAsync(agentId, ct);
        return await CheckAsync(agentId, cli, session, ct);
    }

    /// <summary>Checks with a session the caller already has (the run's <c>start</c> phase).</summary>
    public async Task<ExternalCliStatus> CheckAsync(Guid agentId, ExternalCliConfig cli, ISandboxSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cli);
        var found = await adapters.Get(cli.Cli).GetStatusAsync(session, ct);
        var status = new ExternalCliStatus(cli.Cli, cli.Auth, found.Installed, found.Version, found.SignedIn, time.GetUtcNow(), found.Path);
        cache.Set(agentId, status);
        return status;
    }

    /// <summary>Starts the install command as a sandbox process; its output is read with <see cref="ReadInstallOutputAsync"/>.</summary>
    public async Task<ProcessInfo> InstallAsync(Guid agentId, CancellationToken ct)
    {
        var cli = await ConfigAsync(agentId, ct);
        var session = await sandboxes.GetSessionAsync(agentId, ct);
        var adapter = (ExternalCliAdapterBase)adapters.Get(cli.Cli);
        var running = (await session.ListProcessesAsync(ct)).FirstOrDefault(p => p.Name == ExternalCliAdapterBase.InstallProcessName && p.Status == ProcessStatuses.Running);
        if (running is not null)
        {
            return running;
        }
        cache.Forget(agentId);
        return await session.StartProcessAsync(new ProcessStartSpec
        {
            Command = "{ " + ExternalCliAdapterBase.RepairNpmCacheCommand + "; " + adapter.InstallCommand(cli.CliVersion) + "; } 2>&1",
            Shell = true,
            Name = ExternalCliAdapterBase.InstallProcessName,
        }, ct);
    }

    /// <summary>Output of an install process from <paramref name="offset"/> (at most 64 KB); only install processes can be read here.</summary>
    public async Task<CliProcessOutput> ReadInstallOutputAsync(Guid agentId, string processId, long offset, CancellationToken ct)
    {
        await ConfigAsync(agentId, ct);
        var session = await sandboxes.GetSessionAsync(agentId, ct);
        ProcessInfo info;
        try
        {
            info = await session.GetProcessAsync(processId, ct);
        }
        catch (OtomoException ex) when (ex.StatusCode == 404)
        {
            throw OtomoException.NotFound("process_not_found", "The install process does not exist.");
        }
        if (info.Name != ExternalCliAdapterBase.InstallProcessName)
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
        // Never split a UTF-8 character: an incomplete one at the end is read next time.
        var length = Utf8.CompleteLength(bytes);
        var text = Encoding.UTF8.GetString([.. bytes.Take(length)]);
        return new CliProcessOutput(info.ProcessId, info.Status, info.ExitCode, text, Math.Max(0, offset) + length);
    }

    /// <summary>The agent's external CLI settings; <c>409 external_cli_not_configured</c> for native agents.</summary>
    public async Task<ExternalCliConfig> ConfigAsync(Guid agentId, CancellationToken ct)
    {
        var agent = await store.GetAgentAsync(agentId, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var version = await store.GetAgentVersionAsync(agent.CurrentVersionId, ct);
        if (agent.HarnessKind != HarnessKind.ExternalCli || version?.Config.Harness.ExternalCli is not { } cli)
        {
            throw OtomoException.Conflict(ExternalCliErrors.NotExternal, "This agent does not run an external CLI.");
        }
        return cli;
    }
}

/// <summary>UTF-8 helpers for reading output in pieces.</summary>
public static class Utf8
{
    /// <summary>How many leading bytes form complete characters (an incomplete sequence at the end is left out).</summary>
    public static int CompleteLength(IReadOnlyList<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        for (var back = 1; back <= Math.Min(4, bytes.Count); back++)
        {
            var b = bytes[bytes.Count - back];
            if ((b & 0xC0) == 0x80)
            {
                continue; // a continuation byte: look further back for the lead byte
            }
            var needed = (b & 0x80) == 0 ? 1 : (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 1;
            return needed > back ? bytes.Count - back : bytes.Count;
        }
        return bytes.Count;
    }
}
