using System.Text;
using Otomo.Core;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.Runtime.SessionSecrets;

/// <summary>
/// Session secrets of external CLI agents as files on the sandbox's tmpfs (spec 30 §6.4):
/// <c>/run/otomo/secrets/&lt;threadId&gt;/&lt;NAME&gt;</c>, <c>0600</c>, owned by <c>agent</c>. The tmpfs is not on the
/// volume and is empty again when the container stops. Files are only written when the tmpfs is mounted: a container from
/// before the mount existed would keep them in its writable layer.
/// </summary>
public static class SessionSecretFiles
{
    public const string Root = SandboxdApi.SessionSecretsPath;

    public static string FolderOf(Guid threadId) => $"{Root}/{threadId}";

    public static string PathOf(Guid threadId, string name) => $"{Root}/{threadId}/{name}";

    /// <summary>True when the sandbox has the tmpfs at <see cref="Root"/>.</summary>
    public static async Task<bool> IsMountedAsync(ISandboxSession sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var result = await sandbox.ExecAsync(new ExecRequest { Command = $"grep -qs ' {Root} tmpfs ' /proc/mounts", TimeoutSeconds = 10 }, ct);
        return result.ExitCode == 0;
    }

    /// <summary>
    /// Writes <paramref name="secrets"/> (name → value) for the thread and returns name → path, the CLI's <c>EnvFiles</c>.
    /// Empty when there are none or the tmpfs is missing.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> WriteAsync(
        ISandboxSession sandbox, Guid threadId, IReadOnlyDictionary<string, string> secrets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(secrets);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        if (secrets.Count == 0 || !await IsMountedAsync(sandbox, ct))
        {
            return paths;
        }
        foreach (var (name, value) in secrets)
        {
            var path = PathOf(threadId, name);
            var bytes = Encoding.UTF8.GetBytes(value);
            try
            {
                using var content = new MemoryStream(bytes, writable: false);
                await sandbox.WriteFileAsync(path, content, "0600", ct);
            }
            finally
            {
                Array.Clear(bytes);
            }
            paths[name] = path;
        }
        return paths;
    }

    /// <summary>Deletes a secret's file, or the thread's folder when <paramref name="name"/> is null; missing ones are fine.</summary>
    public static async Task DeleteAsync(ISandboxSession sandbox, Guid threadId, string? name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        try
        {
            await sandbox.DeleteFileAsync(name is null ? FolderOf(threadId) : PathOf(threadId, name), recursive: name is null, ct);
        }
        catch (OtomoException ex) when (ex.StatusCode == 404 || ex.ErrorCode == "file_not_found")
        {
            // Never written, or gone with the container.
        }
    }

    /// <summary>Empties the tmpfs: after a server restart the store is empty, so no file there is current (spec 30 §6.4).</summary>
    public static async Task ClearAsync(ISandboxSession sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        await sandbox.ExecAsync(new ExecRequest { Command = $"[ -d {Root} ] && find {Root} -mindepth 1 -delete; true", TimeoutSeconds = 30 }, ct);
    }
}
