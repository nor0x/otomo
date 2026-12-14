using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Backups;
using Otomo.Server.Workspaces;

namespace Otomo.Server.Endpoints;

/// <summary>The schedule as the Backup page shows it; the passphrase itself is a secret and never returned.</summary>
public sealed record BackupScheduleDto(bool Enabled, string Time, int Keep, bool HasPassphrase, string TimeZone);

/// <summary>A new <c>passphrase</c> replaces the stored one; <c>clearPassphrase</c> removes it (backups then have no keys).</summary>
public sealed record BackupScheduleRequest(
    bool Enabled,
    [property: Required, RegularExpression("^([01][0-9]|2[0-3]):[0-5][0-9]$")] string Time,
    [property: Range(1, 30)] int Keep = 7,
    [property: StringLength(1024)] string? Passphrase = null,
    bool ClearPassphrase = false);

/// <summary>Backups (spec 20 §5, §6.4, ST-08). There is no restore endpoint: restore is offline (<c>otomo-server restore</c>).</summary>
internal static class BackupEndpoints
{
    public const string PassphraseSecretName = "backup/scheduled-passphrase";

    public static void MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var backups = app.MapGroup("/api/backup").WithTags("Backup");
        backups.MapGet("", List).WithName("Backup_List");
        backups.MapPost("", StartAsync).WithValidation().WithName("Backup_Start")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        backups.MapGet("/{id:guid}", Get).WithName("Backup_Get").ProducesProblem(StatusCodes.Status404NotFound);
        backups.MapGet("/{id:guid}/download", Download).WithName("Backup_Download")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        backups.MapDelete("/{id:guid}", DeleteAsync).WithName("Backup_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        backups.MapGet("/schedule", GetScheduleAsync).WithName("Backup_GetSchedule");
        backups.MapPut("/schedule", PutScheduleAsync).WithValidation().WithName("Backup_PutSchedule")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
    }

    private static Ok<IReadOnlyList<BackupDto>> List(BackupService service) => TypedResults.Ok(service.List());

    private static Ok<BackupDto> Get(Guid id, BackupService service) => TypedResults.Ok(service.Get(id));

    /// <summary>Starts a backup in the background: <c>202 { backupId }</c>; poll <c>GET /api/backup/{id}</c> or listen for <c>backups.updated</c>.</summary>
    private static async Task<Accepted<BackupStarted>> StartAsync(BackupRequest request, BackupService service, CancellationToken ct)
    {
        var passphrase = string.IsNullOrEmpty(request.Passphrase) ? null : request.Passphrase;
        var backup = await service.StartAsync(passphrase, scheduled: false, keep: 0, ct);
        return TypedResults.Accepted($"/api/backup/{backup.Id}", new BackupStarted(backup.Id));
    }

    /// <summary>Needs a fresh authentication (D35): <c>403 reauthentication_required</c> otherwise.</summary>
    private static FileStreamHttpResult Download(Guid id, ClaimsPrincipal user, Reauthentication reauthentication, BackupService service)
    {
        reauthentication.Require(user);
        var path = service.ArchivePath(id);
        var backup = service.Get(id);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return TypedResults.File(stream, backup.Encrypted ? "application/octet-stream" : "application/gzip", backup.FileName, enableRangeProcessing: true);
    }

    private static async Task<NoContent> DeleteAsync(Guid id, BackupService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BackupScheduleDto>> GetScheduleAsync(HttpResponse response, WorkspaceSettingsService workspaces, TimeProvider time, CancellationToken ct)
    {
        var workspace = await workspaces.GetAsync(ct);
        ETags.Set(response, workspace.ConcurrencyStamp);
        return TypedResults.Ok(ToDto(workspace.Settings, time));
    }

    /// <summary>Saves the schedule with the workspace's ETag; the passphrase is stored as a secret.</summary>
    private static async Task<Ok<BackupScheduleDto>> PutScheduleAsync(
        BackupScheduleRequest request, HttpRequest http, HttpResponse response, OtomoDbContext db, WorkspaceSettingsService workspaces,
        ISecretStore secrets, TimeProvider time, CancellationToken ct)
    {
        var workspace = await workspaces.GetAsync(ct, tracking: true);
        var stamp = ETags.RequireIfMatch(http, workspace.ConcurrencyStamp);
        db.Entry(workspace).Property(w => w.ConcurrencyStamp).OriginalValue = stamp;
        var current = workspace.Settings.Backup;
        if (!string.IsNullOrEmpty(request.Passphrase) && request.Passphrase.Length < BackupService.MinPassphraseLength)
        {
            throw OtomoException.Validation("weak_passphrase", $"The passphrase needs at least {BackupService.MinPassphraseLength} characters.");
        }

        var secretId = current.PassphraseSecretId;
        Guid? orphan = null;
        if (!string.IsNullOrEmpty(request.Passphrase))
        {
            if (secretId is { } existing && await db.Secrets.AnyAsync(s => s.Id == existing, ct))
            {
                await secrets.UpdateValueAsync(existing, request.Passphrase, ct);
            }
            else
            {
                var name = await db.Secrets.AnyAsync(s => s.Name == PassphraseSecretName, ct) ? $"{PassphraseSecretName}-{Guid.CreateVersion7():N}" : PassphraseSecretName;
                secretId = (await secrets.CreateAsync(name, request.Passphrase, SecretKind.Password, "Passphrase of scheduled backups", ct)).Id;
            }
        }
        else if (request.ClearPassphrase)
        {
            orphan = secretId;
            secretId = null;
        }

        workspace.Settings = workspace.Settings with
        {
            Backup = new BackupSchedule
            {
                Enabled = request.Enabled,
                Time = request.Time,
                Keep = request.Keep,
                PassphraseSecretId = secretId,
                ChangedAt = time.GetUtcNow(),
            },
        };
        db.Entry(workspace).State = EntityState.Modified;
        await db.SaveChangesAsync(ct);
        if (orphan is { } id && await db.Secrets.AnyAsync(s => s.Id == id, ct))
        {
            await secrets.DeleteAsync(id, ct);
        }
        ETags.Set(response, workspace.ConcurrencyStamp);
        return TypedResults.Ok(ToDto(workspace.Settings, time));
    }

    private static BackupScheduleDto ToDto(WorkspaceSettings settings, TimeProvider time) =>
        new(settings.Backup.Enabled, settings.Backup.Time, settings.Backup.Keep, settings.Backup.PassphraseSecretId is not null,
            Otomo.Runtime.Jobs.CronSchedule.WorkspaceZone(settings.TimeZone, time).Id);
}
