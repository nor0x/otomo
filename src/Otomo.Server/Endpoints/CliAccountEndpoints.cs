using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.References;
using Otomo.Server.Api;
using Otomo.Server.CliAccounts;
using Otomo.Server.Observability;

namespace Otomo.Server.Endpoints;

/// <summary>
/// A CLI account (spec 28 §5.1). <c>Limits</c> are as of now: a window whose reset passed shows as reset.
/// <c>AgentCount</c> counts agents that name the account and, for the default account, agents that use their CLI's default.
/// Versions (spec 28 §6.12): <c>CliVersion</c> as the CLI prints it; <c>PreviousCliVersion</c> is what a rollback returns
/// to; <c>LatestCliVersion</c> is the npm registry's <c>latest</c> (null until the server could ask);
/// <c>TestedCliVersion</c> is the newest version otomo's adapter was checked against. <c>UpdatePolicy</c>,
/// <c>PinnedCliVersion</c>, <c>LastUpdateCheckAt</c> and <c>LastUpdateError</c> describe automatic updates (§6.13).
/// </summary>
public sealed record CliAccountDto(
    Guid Id,
    string Name,
    ExternalCliKind Cli,
    CliAccountAuth Auth,
    string? ApiKeyHint,
    bool IsDefault,
    bool ShareWithAllSandboxes,
    int WarnAtPercent,
    CliAccountStatus Status,
    string? Plan,
    string? CliVersion,
    string? PreviousCliVersion,
    DateTimeOffset? CliUpdatedAt,
    string? LatestCliVersion,
    bool UpdateAvailable,
    CliCompatibility Compatibility,
    string? TestedCliVersion,
    CliUpdatePolicy UpdatePolicy,
    string? PinnedCliVersion,
    DateTimeOffset? LastUpdateCheckAt,
    string? LastUpdateError,
    DateTimeOffset? SignedInAt,
    DateTimeOffset? CredentialExpiresAt,
    DateTimeOffset? TermsAcknowledgedAt,
    CliLimitSnapshot? Limits,
    DateTimeOffset? LastCheckedAt,
    string? LastCheckError,
    int AgentCount,
    UsagePeriodsDto Usage);

/// <summary>A new account; <c>acknowledgeTerms</c> must be true (the terms notice of spec 08 §8).</summary>
public sealed record CliAccountRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Name,
    ExternalCliKind Cli,
    CliAccountAuth Auth = CliAccountAuth.Subscription,
    [property: StringLength(4000)] string? ApiKey = null,
    bool? AcknowledgeTerms = null);

/// <summary>Changes; null fields keep their value. <c>cli</c> and <c>auth</c>, when given, must match (<c>cli_account_immutable</c>).</summary>
public sealed record CliAccountUpdateRequest(
    [property: StringLength(100, MinimumLength = 1)] string? Name = null,
    bool? IsDefault = null,
    bool? ShareWithAllSandboxes = null,
    [property: Range(0, 100)] int? WarnAtPercent = null,
    [property: StringLength(4000)] string? ApiKey = null,
    ExternalCliKind? Cli = null,
    CliAccountAuth? Auth = null,
    CliUpdatePolicy? UpdatePolicy = null,
    [property: StringLength(50), RegularExpression(@"^[0-9A-Za-z.\-]+$")] string? PinnedCliVersion = null);

public sealed record CliAccountInstallRequest([property: StringLength(50), RegularExpression(@"^[0-9A-Za-z.\-]+$")] string? Version = null);

public sealed record CliAccountCheckRequest(bool Limits = false);

/// <summary>CLI accounts: connect Claude Code and Codex once, use them in agents' sandboxes (spec 28).</summary>
internal static class CliAccountEndpoints
{
    public static void MapCliAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/api/cli-accounts").WithTags("CliAccounts");
        accounts.MapGet("", ListAsync).WithName("CliAccounts_List");
        accounts.MapGet("/{id:guid}", GetAsync).WithName("CliAccounts_Get").ProducesProblem(StatusCodes.Status404NotFound);
        accounts.MapPost("", CreateAsync).WithValidation().WithName("CliAccounts_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        accounts.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("CliAccounts_Update")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status412PreconditionFailed);
        accounts.MapDelete("/{id:guid}", DeleteAsync).WithName("CliAccounts_Delete")
            .WithDescription("Signs out (unless signOut=false), then removes the account's sandbox and volume.")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        accounts.MapPost("/{id:guid}/install", InstallAsync).WithValidation().WithName("CliAccounts_Install")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        accounts.MapGet("/{id:guid}/install/{processId}", InstallOutputAsync).WithName("CliAccounts_InstallOutput")
            .ProducesProblem(StatusCodes.Status404NotFound);
        accounts.MapPost("/{id:guid}/rollback", RollbackAsync).WithName("CliAccounts_Rollback")
            .WithDescription("Switches the account's CLI back to the version that was active before the last update (spec 28 §6.12).")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        accounts.MapPost("/{id:guid}/sign-in", SignInAsync).WithName("CliAccounts_SignIn")
            .WithDescription("Registers the sign-in terminal in the account's sandbox; it installs the CLI first when needed.")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        accounts.MapPost("/{id:guid}/sign-out", SignOutAsync).WithName("CliAccounts_SignOut")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        accounts.MapPost("/{id:guid}/check", CheckAsync).WithValidation().WithName("CliAccounts_Check")
            .WithDescription("Checks the sign-in and, with limits, the plan limits; answers 202 when that takes more than 60 s (an event follows).")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status429TooManyRequests);
    }

    private static async Task<Ok<List<CliAccountDto>>> ListAsync(OtomoDbContext db, TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        var accounts = await db.CliAccounts.AsNoTracking().OrderBy(a => a.Cli).ThenBy(a => a.Name).ToListAsync(ct);
        var configs = await AgentConfigsAsync(db, ct);
        var hints = await HintsAsync(db, accounts, ct);
        var usage = await usageTotals.GetAsync(db, ct);
        return TypedResults.Ok(accounts.Select(a => ToDto(a, configs, hints, usage, releases, time.GetUtcNow())).ToList());
    }

    private static async Task<Ok<CliAccountDto>> GetAsync(Guid id, HttpResponse response, OtomoDbContext db, TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        var account = await CliAccountService.FindAsync(db, id, tracking: false, ct);
        ETags.Set(response, account.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, account, time, usageTotals, releases, ct));
    }

    private static async Task<Created<CliAccountDto>> CreateAsync(
        CliAccountRequest request, HttpResponse response, OtomoDbContext db, ISecretStore secrets, CliAccountService service, TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        var account = await service.CreateAsync(db, secrets, request, ct);
        ETags.Set(response, account.ConcurrencyStamp);
        return TypedResults.Created($"/api/cli-accounts/{account.Id}", await ToDtoAsync(db, account, time, usageTotals, releases, ct));
    }

    private static async Task<Ok<CliAccountDto>> UpdateAsync(
        Guid id, CliAccountUpdateRequest request, HttpRequest http, HttpResponse response, OtomoDbContext db, ISecretStore secrets, CliAccountService service,
        TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        var current = await CliAccountService.FindAsync(db, id, tracking: false, ct);
        ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var account = await service.UpdateAsync(db, secrets, id, request, current.ConcurrencyStamp, ct);
        ETags.Set(response, account.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, account, time, usageTotals, releases, ct));
    }

    private static async Task<NoContent> DeleteAsync(
        Guid id, bool? signOut, OtomoDbContext db, ISecretStore secrets, ReferenceGuard references, CliAccountService service, CancellationToken ct)
    {
        await service.DeleteAsync(db, secrets, references, id, signOut ?? true, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Accepted<CliProcessStartedDto>> InstallAsync(Guid id, CliAccountInstallRequest? request, CliAccountService service, CancellationToken ct)
    {
        var process = await service.InstallAsync(id, request?.Version, ct);
        return TypedResults.Accepted($"/api/cli-accounts/{id}/install/{process.ProcessId}", new CliProcessStartedDto(process.ProcessId));
    }

    private static async Task<Ok<CliProcessOutputDto>> InstallOutputAsync(Guid id, string processId, long? offset, CliAccountService service, CancellationToken ct)
    {
        var (info, text, next) = await service.ReadInstallOutputAsync(id, processId, offset ?? 0, ct);
        return TypedResults.Ok(new CliProcessOutputDto(info.ProcessId, info.Status, info.ExitCode, text, next));
    }

    private static async Task<Ok<CliAccountDto>> RollbackAsync(
        Guid id, CliAccountService service, OtomoDbContext db, TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        await service.RollbackAsync(id, ct);
        return TypedResults.Ok(await ToDtoAsync(db, await CliAccountService.FindAsync(db, id, tracking: false, ct), time, usageTotals, releases, ct));
    }

    private static async Task<Accepted<TerminalLaunchDto>> SignInAsync(Guid id, CliAccountService service, CancellationToken ct)
    {
        var launch = await service.SignInAsync(id, ct);
        return TypedResults.Accepted((string?)null, new TerminalLaunchDto(launch.SandboxId, launch.Session, launch.Command));
    }

    private static async Task<Ok<CliAccountDto>> SignOutAsync(Guid id, CliAccountService service, OtomoDbContext db, TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        await service.SignOutAsync(id, ct);
        return TypedResults.Ok(await ToDtoAsync(db, await CliAccountService.FindAsync(db, id, tracking: false, ct), time, usageTotals, releases, ct));
    }

    private static async Task<Results<Ok<CliAccountDto>, Accepted<CliAccountDto>>> CheckAsync(
        Guid id, CliAccountCheckRequest? request, CliAccountService service, OtomoDbContext db, TimeProvider time, UsageTotalsCache usageTotals, CliReleaseFeed releases, CancellationToken ct)
    {
        var done = await service.CheckAsync(id, request?.Limits ?? false, ct);
        var dto = await ToDtoAsync(db, await CliAccountService.FindAsync(db, id, tracking: false, ct), time, usageTotals, releases, ct);
        return done ? TypedResults.Ok(dto) : TypedResults.Accepted((string?)null, dto);
    }

    // ---- mapping ----------------------------------------------------------------------------------------------------

    internal static async Task<CliAccountDto> ToDtoAsync(OtomoDbContext db, CliAccount account, TimeProvider time, UsageTotalsCache usage, CliReleaseFeed releases,
        CancellationToken ct) =>
        ToDto(account, await AgentConfigsAsync(db, ct), await HintsAsync(db, [account], ct), await usage.GetAsync(db, ct), releases, time.GetUtcNow());

    private static CliAccountDto ToDto(CliAccount a, List<AgentConfig> configs, Dictionary<Guid, string> hints, SourceTotals usage, CliReleaseFeed releases,
        DateTimeOffset now)
    {
        var latest = releases.Latest(a.Cli)?.Version;
        var tested = releases.Tested(a.Cli);
        return new(
            a.Id, a.Name, a.Cli, a.Auth,
            a.ApiKeySecretId is { } secret && hints.TryGetValue(secret, out var hint) && hint.Length > 0 ? hint : null,
            a.IsDefault, a.ShareWithAllSandboxes, a.WarnAtPercent, a.Status, a.Plan, a.CliVersion,
            a.PreviousCliVersion, a.CliUpdatedAt, latest, CliVersions.UpdateAvailable(a.CliVersion, latest),
            tested is null ? CliCompatibility.Unknown : CliVersions.Compatibility(a.CliVersion, tested), tested?.Max,
            a.UpdatePolicy, a.PinnedCliVersion, a.LastUpdateCheckAt, a.LastUpdateError,
            a.SignedInAt, a.CredentialExpiresAt,
            a.TermsAcknowledgedAt, CliLimits.Present(a.Limits, now), a.LastCheckedAt, a.LastCheckError,
            configs.Count(c => UsesAccount(c, a)),
            usage.OfAccount(a.Id));
    }

    /// <summary>Whether an agent's config resolves to the account (its own, or the CLI's default).</summary>
    internal static bool UsesAccount(AgentConfig config, CliAccount account) =>
        config.Harness is { Kind: HarnessKind.ExternalCli, ExternalCli: { Auth: ExternalCliAuth.Account } cli } && cli.Cli == account.Cli
        && (cli.AccountId == account.Id || (cli.AccountId is null && account.IsDefault));

    private static async Task<List<AgentConfig>> AgentConfigsAsync(OtomoDbContext db, CancellationToken ct) =>
        await (from agent in db.Agents.AsNoTracking()
               join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
               select version.Config).ToListAsync(ct);

    private static async Task<Dictionary<Guid, string>> HintsAsync(OtomoDbContext db, IReadOnlyList<CliAccount> accounts, CancellationToken ct)
    {
        var ids = accounts.Select(a => a.ApiKeySecretId).OfType<Guid>().ToArray();
        return ids.Length == 0 ? [] : await db.Secrets.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Hint ?? "", ct);
    }
}
