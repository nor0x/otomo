using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Otomo.Sandbox;

/// <summary>
/// sandboxd tokens (spec 09 §4): <c>DataDir/sandboxes/&lt;sandboxId&gt;/token</c>, mode 0600, never in the database or logs.
/// </summary>
public sealed class SandboxTokenStore(IOptions<SandboxOptions> options)
{
    private readonly ConcurrentDictionary<Guid, string> _cache = new();

    private string Directory => string.IsNullOrEmpty(options.Value.DataDirectory)
        ? throw new InvalidOperationException("Otomo:Sandbox:DataDirectory is not set.")
        : options.Value.DataDirectory;

    private string? _instanceId;

    public string PathFor(Guid sandboxId) => Path.Combine(Directory, sandboxId.ToString(), "token");

    /// <summary>
    /// This install's ID (<c>DataDir/sandboxes/instance-id</c>, created once), put on every engine object as
    /// <c>io.otomo.instance</c>. Reconciliation and pruning only touch objects with this install's ID.
    /// </summary>
    public string InstanceId
    {
        get
        {
            if (_instanceId is { } cached)
            {
                return cached;
            }
            var path = Path.Combine(Directory, "instance-id");
            System.IO.Directory.CreateDirectory(Directory);
            if (!File.Exists(path))
            {
                var temp = path + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)) + ".tmp";
                File.WriteAllText(temp, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
                try
                {
                    File.Move(temp, path, overwrite: false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    File.Delete(temp); // another thread won
                }
            }
            return _instanceId = File.ReadAllText(path).Trim();
        }
    }

    /// <summary>The token, created on first use.</summary>
    public async Task<string> GetOrCreateAsync(Guid sandboxId, CancellationToken ct)
    {
        if (Get(sandboxId) is { } existing)
        {
            return existing;
        }
        var path = PathFor(sandboxId);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, token, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(temp, path, overwrite: false);
        return _cache[sandboxId] = token;
    }

    /// <summary>The token, or null when the sandbox has none yet.</summary>
    public string? Get(Guid sandboxId)
    {
        if (_cache.TryGetValue(sandboxId, out var cached))
        {
            return cached;
        }
        var path = PathFor(sandboxId);
        if (!File.Exists(path))
        {
            return null;
        }
        var token = File.ReadAllText(path).Trim();
        return token.Length == 0 ? null : _cache[sandboxId] = token;
    }

    public void Delete(Guid sandboxId)
    {
        _cache.TryRemove(sandboxId, out _);
        var dir = Path.GetDirectoryName(PathFor(sandboxId))!;
        if (System.IO.Directory.Exists(dir))
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }
}
