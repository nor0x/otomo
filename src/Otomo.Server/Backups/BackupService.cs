using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence;
using Otomo.Server.Endpoints;
using Otomo.Server.Knowledge;

namespace Otomo.Server.Backups;

[JsonConverter(typeof(JsonStringEnumConverter<BackupStatus>))]
public enum BackupStatus { Running, Completed, Failed }

/// <summary>A backup in <c>DataDir/backups</c>; its metadata is a JSON file next to the archive, not a database row.</summary>
public sealed record BackupDto(
    Guid Id, string FileName, BackupStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, long? SizeBytes,
    bool Encrypted, bool IncludesKeys, bool Scheduled, string DatabaseProvider, string? Error);

/// <summary>With a passphrase the archive is encrypted and includes the key ring; without one, secrets in it cannot be read.</summary>
public sealed record BackupRequest([property: StringLength(1024)] string? Passphrase);

public sealed record BackupStarted(Guid BackupId);

/// <summary>
/// Backups (spec 20 §6.4, ST-08). <see cref="StartAsync"/> records the backup and queues it; <see cref="BackupWorker"/>
/// writes the archive in the background, one at a time. Passphrases live only in memory while the backup runs (a
/// scheduled backup's passphrase is a secret), and are never logged.
/// </summary>
public sealed class BackupService(
    OtomoDataPaths paths,
    IOptions<DatabaseOptions> database,
    IOptions<Otomo.Knowledge.KnowledgeOptions> knowledge,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<BackupService> logger)
{
    public const int MinPassphraseLength = 8;
    public const string UpdatedEvent = "backups.updated";

    private readonly Channel<BackupJob> _queue = Channel.CreateUnbounded<BackupJob>(new UnboundedChannelOptions { SingleReader = true });
    private int _running;

    /// <summary>
    /// Metadata files are read and replaced one at a time: Windows refuses to replace a file that is being read, and a
    /// list request at the wrong moment would make a finished backup fail.
    /// </summary>
    private readonly Lock _metadata = new();

    internal ChannelReader<BackupJob> Queue => _queue.Reader;

    internal sealed record BackupJob(Guid Id, string? Passphrase, int Keep);

    public IReadOnlyList<BackupDto> List() =>
        [.. ReadAll().OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id)];

    public BackupDto Get(Guid id) =>
        Read(id) ?? throw OtomoException.NotFound("backup_not_found", "The backup does not exist.");

    /// <summary>Queues a backup; <c>409 backup_in_progress</c> while one runs. <paramref name="keep"/> prunes older scheduled backups.</summary>
    public async Task<BackupDto> StartAsync(string? passphrase, bool scheduled, int keep, CancellationToken ct) =>
        (await StartCoreAsync(passphrase, scheduled, keep, due: null, ct))!;

    /// <summary>Queues the scheduled backup due at <paramref name="due"/>; null when one was already made since then.</summary>
    internal Task<BackupDto?> StartScheduledAsync(string? passphrase, int keep, DateTimeOffset due, CancellationToken ct) =>
        StartCoreAsync(passphrase, scheduled: true, keep, due, ct);

    /// <summary>Whether a scheduled backup was made (or is running) for the occurrence at <paramref name="due"/>.</summary>
    internal bool HasScheduledSince(DateTimeOffset due) => ReadAll().Any(b => b.Scheduled && b.CreatedAt >= due);

    private async Task<BackupDto?> StartCoreAsync(string? passphrase, bool scheduled, int keep, DateTimeOffset? due, CancellationToken ct)
    {
        if (passphrase is not null && passphrase.Length < MinPassphraseLength)
        {
            throw OtomoException.Validation("weak_passphrase", $"The passphrase needs at least {MinPassphraseLength} characters.");
        }
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw OtomoException.Conflict("backup_in_progress", "A backup is already running. Wait until it finishes.");
        }
        try
        {
            // Checked once no other backup can start or run: one that ended since the caller looked counts too.
            if (due is { } since && HasScheduledSince(since))
            {
                Interlocked.Exchange(ref _running, 0);
                return null;
            }
            var id = Guid.CreateVersion7();
            var now = time.GetUtcNow();
            var encrypted = passphrase is not null;
            var backup = new BackupDto(
                id, FreeFileName($"otomo-{now:yyyyMMdd-HHmmss}{(scheduled ? "-scheduled" : "")}", encrypted ? ".tar.gz.enc" : ".tar.gz"), BackupStatus.Running,
                now, null, null, encrypted, encrypted, scheduled, database.Value.Provider.ToString(), null);
            Write(backup);
            await _queue.Writer.WriteAsync(new BackupJob(id, passphrase, keep), ct);
            await PublishAsync(id, ct);
            return backup;
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            throw;
        }
    }

    /// <summary>
    /// The name, numbered (<c>-2</c>, <c>-3</c>, …) when another backup of the same second has it: an archive belongs to one
    /// backup, so ending or deleting a backup never touches another one's archive.
    /// </summary>
    private string FreeFileName(string stem, string extension)
    {
        var taken = ReadAll().Select(b => b.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = stem + extension;
        for (var n = 2; taken.Contains(name) || File.Exists(Path.Combine(paths.Backups, name)); n++)
        {
            name = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{stem}-{n}{extension}");
        }
        return name;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var backup = Get(id);
        if (backup.Status == BackupStatus.Running)
        {
            throw OtomoException.Conflict("backup_running", "The backup is still running.");
        }
        Remove(backup);
        await PublishAsync(id, ct);
    }

    /// <summary>The finished archive's path, for the download.</summary>
    public string ArchivePath(Guid id)
    {
        var backup = Get(id);
        var path = Path.Combine(paths.Backups, backup.FileName);
        if (backup.Status != BackupStatus.Completed || !File.Exists(path))
        {
            throw OtomoException.Conflict("backup_not_ready", "The backup is not finished.");
        }
        return path;
    }

    /// <summary>Backups left <c>Running</c> by a stopped server failed; their partial archives go.</summary>
    internal void MarkInterrupted()
    {
        foreach (var backup in ReadAll().Where(b => b.Status == BackupStatus.Running))
        {
            Remove(backup, keepMetadata: true);
            Write(backup with { Status = BackupStatus.Failed, Error = "The server stopped during the backup." });
        }
    }

    /// <summary>Writes the archive of a queued backup (called by <see cref="BackupWorker"/>).</summary>
    internal async Task RunAsync(BackupJob job, CancellationToken ct)
    {
        var backup = Get(job.Id);
        var archive = Path.Combine(paths.Backups, backup.FileName);
        var work = Path.Combine(paths.Backups, $".work-{job.Id:N}");
        var created = false;
        try
        {
            OtomoDataPaths.CreatePrivate(work);
            var sqlite = database.Value.Provider == DatabaseProvider.Sqlite;
            var graph = KnowledgeHosting.ResolveConnection(knowledge.Value, database.Value, paths);
            var sources = new BackupSources(
                paths.Root,
                sqlite ? new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(OtomoDbOptions.ResolveConnectionString(database.Value, paths)).DataSource : null,
                graph.SqliteFile,
                graph.IndexDirectory,
                paths.Blobs,
                paths.Keys);
            var manifest = new BackupManifest(
                BackupManifest.FormatName, BackupManifest.CurrentVersion, backup.CreatedAt, ServerInfo.Version, backup.DatabaseProvider,
                backup.IncludesKeys, backup.Scheduled);
            await using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write))
            {
                created = true;
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(archive, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                await using var output = job.Passphrase is { } passphrase ? BackupCrypto.Encrypt(file, passphrase, leaveOpen: true) : file;
                await BackupArchive.WriteAsync(output, sources, manifest, work, ct);
            }
            Write(backup with { Status = BackupStatus.Completed, CompletedAt = time.GetUtcNow(), SizeBytes = new FileInfo(archive).Length });
            logger.LogInformation("Backup {BackupId} written ({FileName})", backup.Id, backup.FileName);
            if (backup.Scheduled)
            {
                Prune(job.Keep);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Backup {BackupId} failed", backup.Id);
            if (created && File.Exists(archive))
            {
                File.Delete(archive);
            }
            Write(backup with { Status = BackupStatus.Failed, CompletedAt = time.GetUtcNow(), Error = ex.Message });
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
            Interlocked.Exchange(ref _running, 0);
        }
        await PublishAsync(job.Id, CancellationToken.None);
    }

    /// <summary>Keeps the newest <paramref name="keep"/> completed scheduled backups; manual backups stay until deleted.</summary>
    private void Prune(int keep)
    {
        foreach (var old in ReadAll().Where(b => b.Scheduled && b.Status != BackupStatus.Running)
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id).Skip(Math.Max(1, keep)))
        {
            Remove(old);
            logger.LogInformation("Pruned scheduled backup {BackupId}", old.Id);
        }
    }

    private async Task PublishAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventPublisher>().PublishAsync("workspace", UpdatedEvent, new { id }, ct);
    }

    private string MetadataPath(Guid id) => Path.Combine(paths.Backups, $"{id:N}.json");

    private void Write(BackupDto backup)
    {
        OtomoDataPaths.CreatePrivate(paths.Backups);
        var temp = MetadataPath(backup.Id) + ".tmp";
        lock (_metadata)
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(backup, OtomoJson.Options));
            File.Move(temp, MetadataPath(backup.Id), overwrite: true);
        }
    }

    private BackupDto? Read(Guid id)
    {
        var path = MetadataPath(id);
        return File.Exists(path) ? Parse(path) : null;
    }

    private IEnumerable<BackupDto> ReadAll() =>
        Directory.Exists(paths.Backups)
            ? Directory.EnumerateFiles(paths.Backups, "*.json").Select(Parse).OfType<BackupDto>()
            : [];

    private BackupDto? Parse(string path)
    {
        try
        {
            byte[] json;
            lock (_metadata)
            {
                json = File.ReadAllBytes(path);
            }
            return JsonSerializer.Deserialize<BackupDto>(json, OtomoJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning(ex, "Unreadable backup metadata {Path}", path);
            return null;
        }
    }

    private void Remove(BackupDto backup, bool keepMetadata = false)
    {
        var archive = Path.Combine(paths.Backups, backup.FileName);
        if (File.Exists(archive))
        {
            File.Delete(archive);
        }
        if (!keepMetadata)
        {
            lock (_metadata)
            {
                File.Delete(MetadataPath(backup.Id));
            }
        }
    }
}

/// <summary>Writes queued backups one at a time; at startup, marks backups a stopped server left running as failed.</summary>
internal sealed class BackupWorker(BackupService backups) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        backups.MarkInterrupted();
        await foreach (var job in backups.Queue.ReadAllAsync(stoppingToken))
        {
            await backups.RunAsync(job, stoppingToken);
        }
    }
}

/// <summary>
/// Scheduled backups (spec 20 §6.4): once a minute, starts the day's backup when its time (in the workspace's zone) has
/// passed, the schedule existed before that time, and no scheduled backup was made since. A missed time (server off)
/// is caught up once.
/// </summary>
public sealed class BackupScheduler(BackupService backups, IServiceScopeFactory scopes, Persistence.Startup.DatabaseInitializer database, TimeProvider time, ILogger<BackupScheduler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!database.IsReady)
            {
                continue;
            }
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Scheduled backup check failed");
            }
        }
    }

    /// <summary>One check; public so tests can drive it without the timer.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var workspace = await scope.ServiceProvider.GetRequiredService<Workspaces.WorkspaceSettingsService>().GetAsync(ct);
        var schedule = workspace.Settings.Backup;
        if (!schedule.Enabled)
        {
            return;
        }
        var due = DueAt(schedule, Otomo.Runtime.Jobs.CronSchedule.WorkspaceZone(workspace.Settings.TimeZone, time), time.GetUtcNow());
        if (due is null || (schedule.ChangedAt is { } changed && changed > due)
            || backups.HasScheduledSince(due.Value))
        {
            return;
        }
        string? passphrase = null;
        if (schedule.PassphraseSecretId is { } secretId)
        {
            passphrase = await scope.ServiceProvider.GetRequiredService<ISecretStore>().RevealAsync(secretId, "scheduled backup", ct);
        }
        try
        {
            await backups.StartScheduledAsync(passphrase, schedule.Keep, due.Value, ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode == "backup_in_progress")
        {
            // A manual backup is running; the next check starts the scheduled one.
        }
    }

    /// <summary>The latest scheduled time at or before <paramref name="now"/>.</summary>
    public static DateTimeOffset? DueAt(BackupSchedule schedule, TimeZoneInfo zone, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(zone);
        if (!TimeOnly.TryParseExact(schedule.Time, "HH:mm", out var at))
        {
            return null;
        }
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var today = local.Date + at.ToTimeSpan();
        var dueLocal = local.DateTime >= today ? today : today.AddDays(-1);
        while (zone.IsInvalidTime(dueLocal))
        {
            dueLocal = dueLocal.AddMinutes(30); // skipped by a daylight saving change
        }
        return new DateTimeOffset(dueLocal, zone.GetUtcOffset(dueLocal));
    }
}
