using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Otomo.Sandboxd;

/// <summary>
/// Starts child processes as the user sandboxd runs as (<c>agent</c> in the image), each in its own session and
/// process group (<c>setsid</c>), so a timeout or signal reaches the whole tree. Resolves paths: absolute, <c>~/…</c>,
/// or relative to the workspace folder (spec 09 §5.2; sandboxd never restricts paths, the container is the boundary).
/// </summary>
public sealed partial class Launcher(SandboxdOptions options)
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

    /// <summary>Largest environment file sandboxd reads (spec 28 §5.2).</summary>
    public const int MaxEnvFileBytes = 16 * 1024;

    /// <summary>
    /// A start info with redirected stdio. <paramref name="argv"/>[0] is the program. <paramref name="envFiles"/> are
    /// variables read from files for this process only (spec 28 §5.2); their values appear nowhere else.
    /// </summary>
    public ProcessStartInfo Create(IReadOnlyList<string> argv, string? cwd, IReadOnlyDictionary<string, string>? env,
        IReadOnlyDictionary<string, string>? envFiles = null)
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
        if (envFiles is not null)
        {
            foreach (var (key, path) in envFiles)
            {
                info.Environment[key] = ReadEnvFile(key, path);
            }
        }
        return info;
    }

    public static string[] Shell(string command) => ["bash", "-lc", command];

    /// <summary>
    /// Checks environment files without reading them (terminals read them in their own shell): valid names, files that
    /// exist and are small enough. Returns the variables with resolved paths.
    /// </summary>
    public IReadOnlyDictionary<string, string> CheckEnvFiles(IEnumerable<KeyValuePair<string, string>> envFiles)
    {
        var checkedFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, path) in envFiles)
        {
            checkedFiles[name] = CheckEnvFile(name, path);
        }
        return checkedFiles;
    }

    private string CheckEnvFile(string name, string path)
    {
        if (!EnvName().IsMatch(name))
        {
            throw SandboxdException.BadRequest("invalid_request", "Environment file variables must be names of letters, digits and underscores.");
        }
        var resolved = ResolvePath(path);
        var file = new FileInfo(resolved);
        if (!file.Exists)
        {
            throw SandboxdException.BadRequest("env_file_missing", $"The environment file '{resolved}' for {name} does not exist.");
        }
        if (file.Length > MaxEnvFileBytes)
        {
            throw SandboxdException.BadRequest("env_file_too_large", $"The environment file '{resolved}' for {name} is larger than {MaxEnvFileBytes} bytes.");
        }
        return resolved;
    }

    private string ReadEnvFile(string name, string path)
    {
        var value = File.ReadAllText(CheckEnvFile(name, path));
        if (value.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return value[..^2];
        }
        return value.EndsWith('\n') ? value[..^1] : value;
    }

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

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex EnvName();
}
