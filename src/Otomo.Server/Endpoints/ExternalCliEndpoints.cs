using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.ExternalHarness;
using Otomo.Persistence;
using Otomo.Core.CliAccounts;
using Otomo.Server.CliAccounts;
using Otomo.Server.Sandboxes;
using Otomo.Server.Updates;

namespace Otomo.Server.Endpoints;

/// <summary>
/// An external agent's CLI (spec 08 §6.1). <c>Checked</c> is false until a check ran (after a restart, or before the first
/// one); the other fields then say nothing. Commands are shown to the user for reference. Versions (spec 28 §6.14):
/// <c>VersionSource</c> says whose CLI runs (the agent's own install or a mounted account's); <c>PinnedVersion</c> is the
/// agent's <c>cliVersion</c> (null for latest), <c>PinInstalled</c> whether the agent's own install has it (true without
/// an exact pin), <c>PinUpdate</c> the newer release to move an exact pin to; <c>LatestVersion</c> (npm, null when
/// unknown), <c>TestedVersion</c> and <c>Compatibility</c> as for CLI accounts (§6.12).
/// </summary>
public sealed record ExternalCliStatusDto(
    ExternalCliKind Cli,
    ExternalCliAuth Auth,
    bool Checked,
    bool Installed,
    string? Version,
    CliVersionSource? VersionSource,
    string? PinnedVersion,
    bool PinInstalled,
    string? PinUpdate,
    string? LatestVersion,
    string TestedVersion,
    CliCompatibility Compatibility,
    bool UpdateAvailable,
    bool SignedIn,
    bool Ready,
    DateTimeOffset? CheckedAt,
    string InstallCommand,
    string LoginCommand,
    DateTimeOffset? TermsAcknowledgedAt);

/// <summary>The install process that was started (or is already running).</summary>
public sealed record CliProcessStartedDto(string ProcessId);

/// <summary>A piece of the install output; read again from <c>NextOffset</c> while <c>Status</c> is <c>running</c>.</summary>
public sealed record CliProcessOutputDto(string ProcessId, string Status, int? ExitCode, string Text, long NextOffset);

/// <summary>A terminal session to open at <c>/ws/sandboxes/{sandboxId}/terminal?session=…</c>; it starts the command the server chose.</summary>
public sealed record TerminalLaunchDto(Guid SandboxId, string Session, string Command);

/// <summary>
/// Status, install, sign-in and the terms acknowledgment of external CLI agents (spec 08 §6.1, §8, EH-02, EH-03, EH-10),
/// and the thread's terminal fallback (§6.6).
/// </summary>
internal static class ExternalCliEndpoints
{
    public const string SignInSession = "cli-login";

    public static void MapExternalCliEndpoints(this IEndpointRouteBuilder app)
    {
        var cli = app.MapGroup("/api/agents/{id:guid}/external-cli").WithTags("Agents");
        cli.MapGet("", GetAsync).WithName("ExternalCli_Get")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        cli.MapPost("/check", CheckAsync).WithName("ExternalCli_Check")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        cli.MapPost("/install", InstallAsync).WithName("ExternalCli_Install")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        cli.MapGet("/install/{processId}", InstallOutputAsync).WithName("ExternalCli_InstallOutput")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        cli.MapPost("/sign-in", SignInAsync).WithName("ExternalCli_SignIn")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        cli.MapPost("/acknowledge-terms", AcknowledgeTermsAsync).WithName("ExternalCli_AcknowledgeTerms")
            .WithDescription("Records that the user acknowledged the terms-of-service notice (spec 08 §8); runs need it once per agent.")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        app.MapPost("/api/threads/{id:guid}/external-terminal", OpenTerminalAsync).WithTags("Threads").WithName("Threads_ExternalTerminal")
            .WithDescription("Opens the thread's vendor session interactively in a sandbox terminal (spec 08 §6.6); work there is not mirrored into the thread.")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Ok<ExternalCliStatusDto>> GetAsync(Guid id, ExternalCliStatusService service, ExternalCliAdapters adapters, CliReleaseFeed releases, OtomoDbContext db, CancellationToken ct)
    {
        var config = await service.ConfigAsync(id, ct);
        return TypedResults.Ok(ToDto(config, service.Last(id), adapters, releases, await TermsAsync(db, id, ct)));
    }

    private static async Task<Ok<ExternalCliStatusDto>> CheckAsync(Guid id, ExternalCliStatusService service, ExternalCliAdapters adapters, CliReleaseFeed releases, OtomoDbContext db, CancellationToken ct)
    {
        var config = await service.ConfigAsync(id, ct);
        var status = await service.CheckAsync(id, ct);
        return TypedResults.Ok(ToDto(config, status, adapters, releases, await TermsAsync(db, id, ct)));
    }

    /// <summary>Once per agent; acknowledging again keeps the first time.</summary>
    private static async Task<Ok<ExternalCliStatusDto>> AcknowledgeTermsAsync(
        Guid id, ExternalCliStatusService service, ExternalCliAdapters adapters, CliReleaseFeed releases, OtomoDbContext db, TimeProvider time, CancellationToken ct)
    {
        var config = await service.ConfigAsync(id, ct);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        if (agent.ExternalCliTermsAcknowledgedAt is null)
        {
            agent.ExternalCliTermsAcknowledgedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        return TypedResults.Ok(ToDto(config, service.Last(id), adapters, releases, agent.ExternalCliTermsAcknowledgedAt));
    }

    /// <summary>
    /// Registers the interactive resume of the thread's vendor session (or a new CLI session when the thread has none) in
    /// the workspace folder, where the CLI keeps its sessions. Refused while a run of the thread is active: two CLIs on
    /// one session would interfere.
    /// </summary>
    private static async Task<Accepted<TerminalLaunchDto>> OpenTerminalAsync(
        Guid id, ExternalCliStatusService service, ExternalCliAdapters adapters, OtomoDbContext db, TerminalLaunches launches, CancellationToken ct)
    {
        var thread = await db.Threads.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw OtomoException.NotFound("thread_not_found", "The thread does not exist.");
        var config = await service.ConfigAsync(thread.AgentId, ct);
        if (await db.Runs.AsNoTracking().AnyAsync(r => r.ThreadId == id
            && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput), ct))
        {
            throw OtomoException.Conflict("run_active", "A run of this thread is active. Open the terminal when it has finished.");
        }
        var sandboxId = await SandboxIdAsync(db, thread.AgentId, ct);
        var adapter = adapters.Get(config.Cli);
        var command = $"cd {Otomo.Sandbox.Contracts.SandboxdApi.WorkspacePath} && {ExternalCliAdapterBase.ShellLine(adapter.ResumeCommand(thread.ExternalSessionId))}";
        var session = ResumeSession(id);
        launches.Register(sandboxId, session, command, TerminalPurpose.Resume, thread.AgentId);
        return TypedResults.Accepted((string?)null, new TerminalLaunchDto(sandboxId, session, command));
    }

    /// <summary>One terminal session per thread.</summary>
    internal static string ResumeSession(Guid threadId) => "cli-" + threadId.ToString("N")[^8..];

    private static async Task<DateTimeOffset?> TermsAsync(OtomoDbContext db, Guid agentId, CancellationToken ct) =>
        await db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.ExternalCliTermsAcknowledgedAt).FirstOrDefaultAsync(ct);

    private static async Task<Accepted<CliProcessStartedDto>> InstallAsync(Guid id, ExternalCliStatusService service, CancellationToken ct)
    {
        var process = await service.InstallAsync(id, ct);
        return TypedResults.Accepted($"/api/agents/{id}/external-cli/install/{process.ProcessId}", new CliProcessStartedDto(process.ProcessId));
    }

    private static async Task<Ok<CliProcessOutputDto>> InstallOutputAsync(Guid id, string processId, long? offset, ExternalCliStatusService service, CancellationToken ct)
    {
        var output = await service.ReadInstallOutputAsync(id, processId, offset ?? 0, ct);
        return TypedResults.Ok(new CliProcessOutputDto(output.ProcessId, output.Status, output.ExitCode, output.Text, output.NextOffset));
    }

    /// <summary>Registers the CLI's login command for the sign-in terminal session (spec 08 §6.1 step 3); the client opens it.</summary>
    private static async Task<Accepted<TerminalLaunchDto>> SignInAsync(
        Guid id, ExternalCliStatusService service, ExternalCliAdapters adapters, OtomoDbContext db, TerminalLaunches launches, CancellationToken ct)
    {
        var config = await service.ConfigAsync(id, ct);
        var sandboxId = await SandboxIdAsync(db, id, ct);
        var command = ExternalCliAdapterBase.ShellLine(adapters.Get(config.Cli).Install.LoginCommand);
        launches.Register(sandboxId, SignInSession, command, TerminalPurpose.SignIn, id);
        return TypedResults.Accepted((string?)null, new TerminalLaunchDto(sandboxId, SignInSession, command));
    }

    internal static async Task<Guid> SandboxIdAsync(OtomoDbContext db, Guid agentId, CancellationToken ct) =>
        await db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.SandboxId).FirstOrDefaultAsync(ct)
        ?? throw OtomoException.Conflict("sandbox_disabled", "This agent has no sandbox. Turn it on in the agent's settings.");

    private static ExternalCliStatusDto ToDto(
        ExternalCliConfig config, ExternalCliStatus? status, ExternalCliAdapters adapters, CliReleaseFeed releases, DateTimeOffset? terms)
    {
        var adapter = (ExternalCliAdapterBase)adapters.Get(config.Cli);
        var install = adapter.InstallCommand(config.CliVersion);
        var login = ExternalCliAdapterBase.ShellLine(adapter.Install.LoginCommand);
        var latest = releases.Latest(config.Cli)?.Version;
        var tested = adapter.TestedVersions;
        var pin = string.IsNullOrWhiteSpace(config.CliVersion) || config.CliVersion == "latest" ? null : config.CliVersion;
        var exactPin = pin is null ? null : SemanticVersion.TryParse(pin);
        var pinUpdate = exactPin is not null && SemanticVersion.TryParse(latest) is { } newest && newest > exactPin ? latest : null;
        // A check of another CLI (the agent changed CLI since) says nothing about this one.
        if (status is null || status.Cli != config.Cli)
        {
            return new ExternalCliStatusDto(config.Cli, config.Auth, false, false, null, null, pin, exactPin is null, pinUpdate, latest, tested.Max,
                CliCompatibility.Unknown, false, false, false, null, install, login, terms);
        }
        var current = status with { Auth = config.Auth };
        CliVersionSource? source = !current.Installed || current.Path is null ? null
            : current.Path.StartsWith(CliAccountPaths.Root + "/", StringComparison.Ordinal) ? CliVersionSource.Account : CliVersionSource.Agent;
        var pinInstalled = exactPin is null
            || (current.Installed && source != CliVersionSource.Account && CliVersions.Parse(current.Version) is { } found && found == exactPin);
        return new ExternalCliStatusDto(config.Cli, config.Auth, true, current.Installed, current.Version, source, pin, pinInstalled, pinUpdate, latest,
            tested.Max, current.Installed ? CliVersions.Compatibility(current.Version, tested) : CliCompatibility.Unknown,
            current.Installed && CliVersions.UpdateAvailable(current.Version, latest), current.SignedIn, current.Ready, current.CheckedAt, install, login, terms);
    }
}
