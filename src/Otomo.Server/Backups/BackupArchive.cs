using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Otomo.Core;

namespace Otomo.Server.Backups;

/// <summary>The archive's <c>manifest.json</c> (<c>docs/guides/backup-format.md</c>).</summary>
public sealed record BackupManifest(
    string Format, int Version, DateTimeOffset CreatedAt, string ServerVersion, string DatabaseProvider, bool IncludesKeys, bool Scheduled)
{
    public const string FormatName = "otomo-backup";
    public const int CurrentVersion = 1;
    public const string FileName = "manifest.json";
}

/// <summary>What goes into a backup: files and folders of the data folder, by their path in the archive.</summary>
public sealed record BackupSources(
    string DataDir, string? SqliteDatabase, string? KnowledgeDatabase, string? KnowledgeIndexes, string Blobs, string Keys);

/// <summary>
/// Writes and restores the backup archive (spec 20 §6.4): a <c>.tar.gz</c> whose paths mirror the data folder —
/// <c>manifest.json</c>, <c>otomo.db</c> and <c>knowledge.db</c> (SQLite online backup copies, consistent while the
/// server runs), <c>knowledge.hnsw/</c>, <c>blobs/</c> and, only when asked, <c>keys/</c>. PostgreSQL mode has no
/// database files but <c>POSTGRESQL.md</c>, which says to use <c>pg_dump</c>.
/// </summary>
public static class BackupArchive
{
    public const string PostgresNote = "POSTGRESQL.md";

    private static readonly string[] RestoredRoots = ["otomo.db", "knowledge.db", "knowledge.hnsw", "blobs", "keys"];

    public static async Task WriteAsync(Stream output, BackupSources sources, BackupManifest manifest, string workDir, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(manifest);
        await using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
        await using var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);

        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, OtomoJson.Options);
        await WriteBytesAsync(tar, BackupManifest.FileName, manifestBytes, ct);

        if (sources.SqliteDatabase is { } database)
        {
            await WriteSnapshotAsync(tar, database, "otomo.db", workDir, ct);
        }
        else
        {
            await WriteBytesAsync(tar, PostgresNote, System.Text.Encoding.UTF8.GetBytes(PostgresNoteText), ct);
        }
        if (sources.KnowledgeDatabase is { } knowledge && File.Exists(knowledge))
        {
            await WriteSnapshotAsync(tar, knowledge, "knowledge.db", workDir, ct);
        }
        if (sources.KnowledgeIndexes is { } indexes)
        {
            await WriteFolderAsync(tar, indexes, "knowledge.hnsw", ct);
        }
        await WriteFolderAsync(tar, sources.Blobs, "blobs", ct);
        if (manifest.IncludesKeys)
        {
            await WriteFolderAsync(tar, sources.Keys, "keys", ct);
        }
    }

    /// <summary>
    /// A consistent copy of a live SQLite database through the online backup API. The server keeps writing meanwhile, so
    /// both connections wait for locks as the server's own do (busy_timeout, SqlitePragmaInterceptor), and a copy that
    /// still meets a busy or locked database is started again, up to <see cref="SnapshotAttempts"/> times.
    /// </summary>
    public static async Task SnapshotAsync(string sourceFile, string destinationFile, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Snapshot(sourceFile, destinationFile);
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusy or SqliteLocked && attempt < SnapshotAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
        }
    }

    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SnapshotAttempts = 5;

    private static void Snapshot(string sourceFile, string destinationFile)
    {
        var source = new SqliteConnectionStringBuilder { DataSource = sourceFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var destination = new SqliteConnectionStringBuilder { DataSource = destinationFile, Pooling = false };
        using var from = new SqliteConnection(source.ConnectionString);
        using var to = new SqliteConnection(destination.ConnectionString);
        from.Open();
        to.Open();
        foreach (var connection in new[] { from, to })
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }
        from.BackupDatabase(to);
    }

    private static async Task WriteSnapshotAsync(TarWriter tar, string database, string entryName, string workDir, CancellationToken ct)
    {
        var copy = Path.Combine(workDir, entryName);
        await SnapshotAsync(database, copy, ct);
        await tar.WriteEntryAsync(copy, entryName, ct);
        File.Delete(copy);
    }

    private static async Task WriteBytesAsync(TarWriter tar, string name, byte[] bytes, CancellationToken ct)
    {
        using var data = new MemoryStream(bytes);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
        await tar.WriteEntryAsync(entry, ct);
    }

    private static async Task WriteFolderAsync(TarWriter tar, string folder, string prefix, CancellationToken ct)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
            // Shared reads: blobs and index files may be open in the running server.
            await using var data = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, $"{prefix}/{relative}")
            {
                DataStream = data,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                ModificationTime = File.GetLastWriteTimeUtc(file),
            };
            await tar.WriteEntryAsync(entry, ct);
        }
    }

    /// <summary>
    /// Restores an archive into <paramref name="dataDir"/> (spec 20 §6.4; offline only). Refuses a folder that is not empty
    /// unless <paramref name="force"/>; then it replaces the databases and <c>blobs/</c>, and <c>keys/</c> only if the
    /// archive has them. Everything is unpacked into a staging folder first, so a wrong passphrase or a damaged archive
    /// leaves the data folder as it was.
    /// </summary>
    public static async Task<BackupManifest> RestoreAsync(string archive, string? passphrase, string dataDir, bool force, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archive);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        if (!File.Exists(archive))
        {
            throw new BackupFormatException($"{archive} does not exist.");
        }
        var target = Path.GetFullPath(dataDir);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() && !force)
        {
            throw new BackupRestoreRefusedException($"{target} is not empty. Restore into an empty folder, or pass --force to replace its databases, blobs and keys.");
        }
        var encrypted = BackupCrypto.IsEncrypted(archive);
        if (encrypted && string.IsNullOrEmpty(passphrase))
        {
            throw new BackupPassphraseException("This backup is encrypted. Give its passphrase with --passphrase-file.");
        }

        Persistence.OtomoDataPaths.CreatePrivate(target);
        var staging = Path.Combine(target, $".restore-{Guid.CreateVersion7():N}");
        Persistence.OtomoDataPaths.CreatePrivate(staging);
        try
        {
            await using (var file = File.OpenRead(archive))
            await using (var plain = encrypted ? BackupCrypto.Decrypt(file, passphrase!) : file)
            await using (var gzip = new GZipStream(plain, CompressionMode.Decompress))
            {
                await ExtractAsync(gzip, staging, ct);
            }
            var manifest = ReadManifest(staging);
            if (force)
            {
                foreach (var root in RestoredRoots.Where(r => r != "keys" || manifest.IncludesKeys))
                {
                    Remove(Path.Combine(target, root));
                }
                foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                {
                    Remove(Path.Combine(target, "otomo.db" + suffix));
                    Remove(Path.Combine(target, "knowledge.db" + suffix));
                }
            }
            foreach (var root in RestoredRoots)
            {
                var staged = Path.Combine(staging, root);
                if (File.Exists(staged))
                {
                    File.Move(staged, Path.Combine(target, root));
                }
                else if (Directory.Exists(staged))
                {
                    Directory.Move(staged, Path.Combine(target, root));
                }
            }
            return manifest;
        }
        finally
        {
            Remove(staging);
        }
    }

    private static async Task ExtractAsync(Stream archive, string staging, CancellationToken ct)
    {
        await using var tar = new TarReader(archive);
        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            var name = entry.Name.Replace('\\', '/').TrimEnd('/');
            var parts = name.Split('/');
            // Only known roots, relative paths without "..": an archive cannot write outside the data folder.
            if (name.Length == 0 || Path.IsPathRooted(name) || parts.Any(p => p is "" or "." or "..")
                || !(RestoredRoots.Contains(parts[0]) || name is BackupManifest.FileName or PostgresNote))
            {
                throw new BackupFormatException($"The archive has an unexpected entry: {entry.Name}");
            }
            var path = Path.GetFullPath(Path.Combine(staging, name));
            if (!path.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new BackupFormatException($"The archive has an unexpected entry: {entry.Name}");
            }
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Persistence.OtomoDataPaths.CreatePrivate(path);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    Persistence.OtomoDataPaths.CreatePrivate(Path.GetDirectoryName(path)!);
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                    {
                        if (entry.DataStream is { } data)
                        {
                            await data.CopyToAsync(output, ct);
                        }
                    }
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    break;
                default:
                    throw new BackupFormatException($"The archive has an entry of an unsupported type: {entry.Name}");
            }
        }
    }

    private static BackupManifest ReadManifest(string staging)
    {
        var path = Path.Combine(staging, BackupManifest.FileName);
        if (!File.Exists(path))
        {
            throw new BackupFormatException("The archive has no manifest.json; it is not an otomo backup.");
        }
        var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllBytes(path), OtomoJson.Options);
        if (manifest is null || manifest.Format != BackupManifest.FormatName)
        {
            throw new BackupFormatException("The archive is not an otomo backup.");
        }
        if (manifest.Version > BackupManifest.CurrentVersion)
        {
            throw new BackupFormatException($"The backup has format version {manifest.Version}; this server reads up to {BackupManifest.CurrentVersion}.");
        }
        return manifest;
    }

    private static void Remove(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private const string PostgresNoteText = """
        # PostgreSQL database not included

        This otomo server stores its data in PostgreSQL. This backup has the blob store and, if it was created with a
        passphrase, the Data Protection key ring, but not the database. Back the database up with pg_dump, for example:

            pg_dump --format=custom --file=otomo.dump "$OTOMO_DATABASE_URL"
            pg_dump --format=custom --file=otomo_knowledge.dump "$OTOMO_KNOWLEDGE_DATABASE_URL"

        Restore it with pg_restore before starting the server on the restored data folder.
        See docs/guides/backup-format.md.
        """;
}

/// <summary>The data folder is not empty and <c>--force</c> was not given.</summary>
public sealed class BackupRestoreRefusedException(string message) : Exception(message);
