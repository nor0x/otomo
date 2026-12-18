using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Server.About;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Observability;

/// <summary>When this server process started; resolved when the app is built, so it is the start of the server.</summary>
public sealed class ServerUptime(TimeProvider time)
{
    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();
}

public sealed record DiagnosticsVersionsDto(
    string ServerVersion, string? Commit, int ApiVersion, string Runtime, string OperatingSystem, string Architecture, string Mode);

/// <summary>The database: provider, and its size where it can be measured without provider-specific SQL (the SQLite file).</summary>
public sealed record DiagnosticsDatabaseDto(string Provider, long? SizeBytes);

/// <summary>Sizes of the folders under the data dir; null when a folder is not used (e.g. no knowledge file on PostgreSQL).</summary>
public sealed record DiagnosticsStorageDto(long BlobsBytes, long? KnowledgeBytes, long LogsBytes, long BackupsBytes);

public sealed record DiagnosticsSandboxEngineDto(string Provider, string Status, string? Version, string? Endpoint, string? Error);

public sealed record DiagnosticsCountDto(string Status, int Count);

public sealed record DiagnosticsSchedulerDto(int RunningPhases, int MaxConcurrency, int Pending, int Running, int Sleeping, int Completed, int Failed, int Cancelled);

public sealed record DiagnosticsLoggingDto(long DroppedEvents, bool OtlpExport, bool CaptureContent);

/// <summary><c>GET /api/diagnostics</c> (spec 18 §5.3).</summary>
public sealed record DiagnosticsDto(
    DateTimeOffset GeneratedAt,
    DateTimeOffset StartedAt,
    long UptimeSeconds,
    DiagnosticsVersionsDto Versions,
    string DataDir,
    DiagnosticsDatabaseDto Database,
    DiagnosticsStorageDto Storage,
    DiagnosticsSandboxEngineDto SandboxEngine,
    IReadOnlyList<DiagnosticsCountDto> Sandboxes,
    DiagnosticsSchedulerDto Scheduler,
    DiagnosticsLoggingDto Logging);

/// <summary>
/// Diagnostics (spec 18 OB-06): versions from <see cref="AboutService"/>, sizes under <see cref="OtomoDataPaths"/>, the
/// <see cref="SandboxEngine"/>'s last status, the durable scheduler's statistics; and the diagnostics bundle.
/// </summary>
public sealed class DiagnosticsService(
    OtomoDbContext db,
    AboutService about,
    OtomoDataPaths paths,
    IOptions<DatabaseOptions> database,
    SandboxEngine engine,
    DurableHarness harness,
    DatabaseLogSink logSink,
    ServerUptime uptime,
    IConfiguration configuration,
    ISecretStore secrets,
    TimeProvider time)
{
    /// <summary>How far back the bundle's logs go.</summary>
    public static readonly TimeSpan BundleLogWindow = TimeSpan.FromHours(24);

    /// <summary>At most this many log events go into a bundle (newest first).</summary>
    public const int BundleLogLimit = 50_000;

    public const string Redacted = "[redacted]";

    public async Task<DiagnosticsDto> GetAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var a = about.Get();
        var provider = database.Value.Provider;
        var stats = await harness.GetSchedulerStatsAsync(ct);
        int Count(DurableTaskStatus s) => stats.TasksByStatus.GetValueOrDefault(s);
        var sandboxes = await db.Sandboxes.AsNoTracking().GroupBy(s => s.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var engineStatus = engine.Current;
        var knowledgeFile = Path.Combine(paths.Root, "knowledge.db");
        return new DiagnosticsDto(
            now,
            uptime.StartedAt,
            (long)Math.Max(0, (now - uptime.StartedAt).TotalSeconds),
            new DiagnosticsVersionsDto(a.ServerVersion, a.Commit, a.ApiVersion, a.Runtime, a.OperatingSystem, a.Architecture, a.Mode),
            paths.Root,
            new DiagnosticsDatabaseDto(provider.ToString(), provider == DatabaseProvider.Sqlite ? SqliteSize(paths.DatabaseFile) : null),
            new DiagnosticsStorageDto(
                FolderSize(paths.Blobs),
                File.Exists(knowledgeFile) ? SqliteSize(knowledgeFile) + FolderSize(Path.Combine(paths.Root, "knowledge.hnsw")) : null,
                FolderSize(paths.Logs),
                FolderSize(paths.Backups)),
            new DiagnosticsSandboxEngineDto(engineStatus.Provider, engineStatus.Status, engineStatus.Version, engineStatus.Endpoint, engineStatus.Error),
            [.. sandboxes.OrderBy(s => s.Key).Select(s => new DiagnosticsCountDto(s.Key.ToString(), s.Count))],
            new DiagnosticsSchedulerDto(stats.RunningPhases, stats.MaxConcurrency, Count(DurableTaskStatus.Pending), Count(DurableTaskStatus.Running),
                Count(DurableTaskStatus.Sleeping), Count(DurableTaskStatus.Completed), Count(DurableTaskStatus.Failed), Count(DurableTaskStatus.Cancelled)),
            new DiagnosticsLoggingDto(logSink.Dropped, OtomoTelemetry.OtlpEndpoint(configuration) is not null,
                configuration.GetValue("Otomo:Telemetry:CaptureContent", false)));
    }

    /// <summary>
    /// The diagnostics bundle: a zip with <c>diagnostics.json</c>, <c>logs.jsonl</c> (the log events of the last 24 hours,
    /// oldest first) and <c>README.txt</c>. Every secret value of the workspace is replaced by <see cref="Redacted"/>
    /// wherever it occurs, and properties named like secrets are dropped again, as a second line behind the log redaction.
    /// </summary>
    public async Task<(string FileName, byte[] Content)> CreateBundleAsync(CancellationToken ct)
    {
        var diagnostics = await GetAsync(ct);
        var since = diagnostics.GeneratedAt - BundleLogWindow;
        var workspaceId = db.CurrentWorkspaceId;
        var events = await db.LogEvents.AsNoTracking()
            .Where(e => (e.WorkspaceId == workspaceId || e.WorkspaceId == null) && e.Timestamp >= since)
            .OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id)
            .Take(BundleLogLimit)
            .ToListAsync(ct);
        var values = await SecretValuesAsync(ct);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await WriteEntryAsync(zip, "diagnostics.json", Scrub(JsonSerializer.Serialize(diagnostics, Indented), values), ct);
            var logs = new StringBuilder();
            foreach (var e in events.OrderBy(e => e.Timestamp).ThenBy(e => e.Id))
            {
                var line = new JsonObject
                {
                    ["timestamp"] = e.Timestamp,
                    ["level"] = e.Level.ToString(),
                    ["category"] = e.Category,
                    ["message"] = e.Message,
                    ["exception"] = e.Exception,
                    ["agentId"] = e.AgentId,
                    ["runId"] = e.RunId,
                    ["sandboxId"] = e.SandboxId,
                    ["traceId"] = e.TraceId,
                    ["properties"] = e.Properties is { } p ? LogRedaction.DropSecretProperties(JsonNode.Parse(p.GetRawText())) : null,
                };
                logs.Append(Scrub(line.ToJsonString(OtomoJson.Options), values)).Append('\n');
            }
            await WriteEntryAsync(zip, "logs.jsonl", logs.ToString(), ct);
            await WriteEntryAsync(zip, "README.txt",
                $"otomo diagnostics bundle, generated {diagnostics.GeneratedAt:O}.\n" +
                $"logs.jsonl: log events of the last {BundleLogWindow.TotalHours:0} hours (at most {BundleLogLimit}), oldest first.\n" +
                "Secret values are replaced by [redacted]; properties named like tokens, secrets, passwords or API keys are left out.\n", ct);
        }
        return ($"otomo-diagnostics-{diagnostics.GeneratedAt:yyyyMMdd-HHmmss}.zip", buffer.ToArray());
    }

    private static readonly JsonSerializerOptions Indented = new(OtomoJson.Options) { WriteIndented = true, NewLine = "\n" };

    /// <summary>The workspace's secret values, longest first (so a value that contains another is replaced whole).</summary>
    private async Task<List<string>> SecretValuesAsync(CancellationToken ct)
    {
        var ids = await db.Secrets.AsNoTracking().Select(s => s.Id).ToListAsync(ct);
        var values = new List<string>(ids.Count);
        foreach (var id in ids)
        {
            try
            {
                var value = await secrets.RevealAsync(id, "diagnostics bundle redaction", ct);
                // Very short values would redact ordinary text; they cannot be told apart from it anyway.
                if (value.Length >= 4)
                {
                    values.Add(value);
                }
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or OtomoException)
            {
                // A secret that cannot be decrypted (lost key ring) cannot appear in plain text either.
            }
        }
        return [.. values.Distinct(StringComparer.Ordinal).OrderByDescending(v => v.Length)];
    }

    /// <summary>Replaces each secret value, also in its JSON-escaped form.</summary>
    internal static string Scrub(string text, IReadOnlyList<string> values)
    {
        foreach (var value in values)
        {
            text = text.Replace(value, Redacted, StringComparison.Ordinal);
            var escaped = JsonEncodedText.Encode(value, OtomoJson.Options.Encoder).ToString();
            if (escaped != value)
            {
                text = text.Replace(escaped, Redacted, StringComparison.Ordinal);
            }
        }
        return text;
    }

    private static async Task WriteEntryAsync(ZipArchive zip, string name, string content, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = await entry.OpenAsync(ct);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(content), ct);
    }

    /// <summary>A SQLite file with its write-ahead log and shared-memory file.</summary>
    private static long SqliteSize(string file) => new[] { file, file + "-wal", file + "-shm" }.Sum(FileSize);

    private static long FileSize(string file)
    {
        try
        {
            return File.Exists(file) ? new FileInfo(file).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static long FolderSize(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            total += FileSize(file);
        }
        return total;
    }
}

/// <summary>The property-name rule of <see cref="RedactingEnricher"/>, for JSON documents already stored.</summary>
public static class LogRedaction
{
    public static JsonNode? DropSecretProperties(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToList())
                {
                    if (RedactingEnricher.IsSensitive(key))
                    {
                        o.Remove(key);
                    }
                    else
                    {
                        DropSecretProperties(value);
                    }
                }
                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    DropSecretProperties(item);
                }
                break;
        }
        return node;
    }
}
