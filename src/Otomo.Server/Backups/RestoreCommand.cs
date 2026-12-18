namespace Otomo.Server.Backups;

/// <summary>
/// <c>otomo-server restore &lt;archive&gt; [--passphrase-file f] --data-dir &lt;dir&gt; [--force]</c> (spec 20 §6.4): restores a
/// backup while the server is stopped. There is no restore endpoint; replacing the database under a running server is
/// too risky.
/// </summary>
public static class RestoreCommand
{
    public const string Usage = "Usage: otomo-server restore <archive> [--passphrase-file <file>] --data-dir <dir> [--force]";

    /// <summary>0 on success, 1 when the restore failed, 2 for wrong arguments.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        string? archive = null, passphraseFile = null, dataDir = null;
        var force = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--passphrase-file" when i + 1 < args.Count:
                    passphraseFile = args[++i];
                    break;
                case "--data-dir" when i + 1 < args.Count:
                    dataDir = args[++i];
                    break;
                case "--force":
                    force = true;
                    break;
                case "-h" or "--help":
                    await output.WriteLineAsync(Usage.AsMemory(), ct);
                    return 0;
                case var value when !value.StartsWith('-') && archive is null:
                    archive = value;
                    break;
                default:
                    await error.WriteLineAsync(($"Unknown argument: {args[i]}").AsMemory(), ct);
                    await error.WriteLineAsync(Usage.AsMemory(), ct);
                    return 2;
            }
        }
        if (archive is null || dataDir is null)
        {
            await error.WriteLineAsync(Usage.AsMemory(), ct);
            return 2;
        }
        try
        {
            string? passphrase = null;
            if (passphraseFile is not null)
            {
                passphrase = (await File.ReadAllTextAsync(passphraseFile, ct)).TrimEnd('\r', '\n');
            }
            var manifest = await BackupArchive.RestoreAsync(archive, passphrase, dataDir, force, ct);
            await output.WriteLineAsync(($"Restored the backup of {manifest.CreatedAt:u} (otomo {manifest.ServerVersion}, {manifest.DatabaseProvider}) into {Path.GetFullPath(dataDir)}.").AsMemory(), ct);
            if (!manifest.IncludesKeys)
            {
                await output.WriteLineAsync(("The backup has no key ring (it was made without a passphrase): stored secrets cannot be decrypted; enter them again.").AsMemory(), ct);
            }
            if (manifest.DatabaseProvider != "Sqlite")
            {
                await output.WriteLineAsync(("PostgreSQL: restore the database with pg_restore before starting the server (see POSTGRESQL.md in the archive).").AsMemory(), ct);
            }
            return 0;
        }
        catch (Exception ex) when (ex is BackupFormatException or BackupPassphraseException or BackupRestoreRefusedException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await error.WriteLineAsync(($"Restore failed: {ex.Message}").AsMemory(), ct);
            return 1;
        }
    }
}
