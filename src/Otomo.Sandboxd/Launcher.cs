using System.Diagnostics;

namespace Otomo.Sandboxd;

/// <summary>
/// Starts child processes as the user sandboxd runs as (<c>agent</c> in the image), each in its own session and
/// process group (<c>setsid</c>), so a timeout or signal reaches the whole tree. Resolves paths: absolute, <c>~/…</c>,
/// or relative to the workspace folder (spec 09 §5.2; sandboxd never restricts paths, the container is the boundary).
/// </summary>
public sealed class Launcher(SandboxdOptions options)
{
    private static readonly string? SetsidPath = new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists);

    public SandboxdOptions Options => options;

    public string ResolvePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return options.Workspace;
        }
        if (path == "~")
        {
            return options.Home;
        }
        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.GetFullPath(Path.Combine(options.Home, path[2..]));
        }
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(options.Workspace, path));
    }

    /// <summary>A start info with redirected stdio. <paramref name="argv"/>[0] is the program.</summary>
    public ProcessStartInfo Create(IReadOnlyList<string> argv, string? cwd, IReadOnlyDictionary<string, string>? env)
    {
        ArgumentNullException.ThrowIfNull(argv);
        var dir = ResolvePath(cwd);
        if (!Directory.Exists(dir))
        {
            throw SandboxdException.BadRequest("cwd_not_found", $"The working directory '{dir}' does not exist.");
        }
        var info = new ProcessStartInfo
        {
            FileName = SetsidPath ?? argv[0],
            WorkingDirectory = dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in SetsidPath is null ? argv.Skip(1) : argv)
        {
            info.ArgumentList.Add(arg);
        }
        // sandboxd's own settings stay with sandboxd.
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("OTOMO_SANDBOXD_", StringComparison.Ordinal)).ToList())
        {
            info.Environment.Remove(key);
        }
        info.Environment["HOME"] = options.Home;
        if (env is not null)
        {
            foreach (var (key, value) in env)
            {
                info.Environment[key] = value;
            }
        }
        return info;
    }

    public static string[] Shell(string command) => ["bash", "-lc", command];

    /// <summary>Kills the process's group and the process itself.</summary>
    public static void KillTree(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            Native.SignalGroup(process.Id, Native.SIGKILL);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }
}
