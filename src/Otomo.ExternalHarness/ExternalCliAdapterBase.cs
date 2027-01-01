using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.ExternalHarness;

/// <summary>What both adapters share: the status check, line parsing and shell quoting.</summary>
public abstract partial class ExternalCliAdapterBase : IExternalCliAdapter
{
    /// <summary>
    /// How long the CLI lets a call of otomo's MCP server run: calls wait for approvals (30 minutes) and for delegations
    /// in mode <c>wait</c>, which take as long as the other agent's run.
    /// </summary>
    public static readonly TimeSpan OtomoToolTimeout = TimeSpan.FromHours(24);

    /// <summary>Where the CLI is installed (on the volume, so it survives rebuilds; spec 08 §5).</summary>
    public const string InstallPrefix = "$HOME/.local";

    /// <summary>The name of the install process, so its output can be read back by name.</summary>
    public const string InstallProcessName = "otomo-cli-install";

    /// <summary>Runs, and the CLI's own files for them, live here.</summary>
    public const string RunRoot = "~/.otomo/cli";

    public abstract ExternalCliKind Kind { get; }

    public abstract CliInstallSpec Install { get; }

    public abstract CliVersionRange TestedVersions { get; }

    public async Task<CliStatus> GetStatusAsync(ISandboxSession sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var result = await sandbox.ExecAsync(new ExecRequest
        {
            Command = $"{AccountPath} p=\"$(command -v {Install.Binary})\" && echo \"{PathLine}$p\" && {Install.Binary} --version",
            TimeoutSeconds = 60,
            MaxOutputBytes = 4096,
        }, ct);
        var installed = result.ExitCode == 0;
        string? binary = null;
        var lines = new List<string>();
        foreach (var line in result.Stdout.ReplaceLineEndings("\n").Split('\n'))
        {
            if (binary is null && line.StartsWith(PathLine, StringComparison.Ordinal))
            {
                binary = line[PathLine.Length..].Trim();
            }
            else
            {
                lines.Add(line);
            }
        }
        var output = string.Join('\n', lines);
        var version = installed ? VersionPattern().Match(output) is { Success: true } m ? m.Value : output.Trim() : null;
        if (version is { Length: > 64 })
        {
            version = version[..64];
        }
        var signedIn = false;
        foreach (var path in Install.CredentialPaths)
        {
            // Existence only: the file is never read, copied or returned (spec 08 §3, §8).
            try
            {
                var stat = await sandbox.StatAsync(path, ct);
                if (stat.Type is FileTypes.File or FileTypes.Symlink)
                {
                    signedIn = true;
                    break;
                }
            }
            catch (OtomoException ex) when (ex.StatusCode == 404 || ex.ErrorCode is "file_not_found" or "not_found")
            {
                // Not there.
            }
        }
        return new CliStatus(installed, string.IsNullOrEmpty(version) ? null : version, signedIn,
            installed && binary is { Length: > 0 and <= 512 } ? binary : null);
    }

    /// <summary>The status check's marker for the line with the binary's path.</summary>
    private const string PathLine = "otomo-cli-path:";

    /// <summary>
    /// Where the agent's own side-by-side versions live (spec 28 §6.14): the CLI account helper's layout
    /// (<c>&lt;slug&gt;/cli/versions/&lt;v&gt;</c>, <c>current</c>, <c>previous</c>) under <see cref="InstallPrefix"/>.
    /// </summary>
    public const string AgentCliRoot = "$HOME/.local/lib/otomo-cli";

    /// <summary>
    /// The install command, pinned to <paramref name="version"/> when given. With the CLI account helper in the image
    /// (spec 28 §5.3) the version is installed next to the current one, smoke tested and switched to in one step, and
    /// <c>~/.local/bin/&lt;binary&gt;</c> points at the active version (spec 28 §6.14); a failed install or smoke test keeps
    /// the version that was there. Without the helper (older images) npm installs into <see cref="InstallPrefix"/>, or
    /// <c>uv tool install</c> puts the binary into <c>~/.local/bin</c> for CLIs installed by uv (spec 33 §6.5).
    /// </summary>
    public string InstallCommand(string? version)
    {
        var spec = string.IsNullOrWhiteSpace(version) ? "latest" : version;
        var slug = CliAccountPaths.Slug(Kind);
        var fallback = Install.Manager switch
        {
            CliInstallManager.Uv => $"UV_TOOL_BIN_DIR=\"{InstallPrefix}/bin\" uv tool install --force --python {UvPython} "
                + Quote(spec == "latest" ? Install.Package : Install.Package + "==" + spec),
            _ => $"npm install -g --no-audit --no-fund --prefix \"{InstallPrefix}\" {Quote(Install.Package + "@" + spec)}",
        };
        return $"if command -v {CliAccountPaths.Helper} >/dev/null 2>&1; then "
            + $"OTOMO_CLI_ACCOUNTS_ROOT=\"{AgentCliRoot}\" {CliAccountPaths.Helper} install {slug} {Quote(spec)} && mkdir -p \"{InstallPrefix}/bin\" "
            + $"&& ln -sfn \"{AgentCliRoot}/{slug}/cli/bin/{Install.Binary}\" \"{InstallPrefix}/bin/{Install.Binary}\"; "
            + $"else {fallback}; fi";
    }

    /// <summary>The Python version uv installs a CLI with (spec 33 §6.5); the account helper uses the same.</summary>
    public const string UvPython = "3.12";

    /// <summary>
    /// Gives <c>~/.npm</c> back to the agent user when anything in it belongs to someone else. Older full images left a
    /// root-owned <c>~/.npm</c> that Docker copied into each new volume, and npm then fails with EACCES; the agent user
    /// has passwordless sudo (spec 09 §5.5). Without sudo it does nothing and npm reports the error as before.
    /// </summary>
    public const string RepairNpmCacheCommand =
        "if [ -d \"$HOME/.npm\" ] && [ -n \"$(find \"$HOME/.npm\" ! -user \"$(id -u)\" -print -quit 2>/dev/null)\" ]; then "
        + "echo 'Giving ~/.npm back to the agent user (it held files owned by another user).'; "
        + "sudo -n chown -R \"$(id -u):$(id -g)\" \"$HOME/.npm\" || true; fi";

    public abstract ProcessStartSpec BuildStart(ExternalRunContext ctx);

    public abstract IReadOnlyList<CliFile> BuildFiles(ExternalRunContext ctx);

    public abstract IReadOnlyList<string> ResumeCommand(string? sessionId);

    public abstract CliAccountSpec AccountSpec(CliAccountAuth auth);

    public virtual Task<IReadOnlyList<Otomo.Core.Entities.LimitWindow>?> ReadLimitsAsync(ISandboxSession sandbox, string? sessionId, DateTimeOffset now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Otomo.Core.Entities.LimitWindow>?>(null);

    public async IAsyncEnumerable<CliEvent> ParseAsync(Stream stdout, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var lines = new LineSplitter();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stdout.ReadAsync(buffer, ct)) > 0)
        {
            foreach (var line in lines.Push(buffer.AsSpan(0, read)))
            {
                yield return CliEvent.FromLine(line.Bytes);
            }
        }
        if (lines.Rest().Length > 0)
        {
            yield return CliEvent.FromLine(lines.Rest());
        }
    }

    public abstract void Map(CliEvent evt, ExternalMappingContext map);

    /// <summary>A shell command line: each word single-quoted (spec 09 processes run <c>bash -lc</c>).</summary>
    public static string ShellLine(IEnumerable<string> words) => string.Join(' ', words.Select(Quote));

    public static string Quote(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        return word.Length > 0 && SafeWord().IsMatch(word) ? word : "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>The run's folder as an absolute path in the sandbox.</summary>
    public static string RunDirectory(Guid runId) => $"{SandboxdApi.HomePath}/.otomo/cli/{runId:N}";

    /// <summary>The process environment: the API key under each of the CLI's variables, and nothing else secret.</summary>
    /// <summary>
    /// Puts a mounted account's CLI (<c>/otomo/accounts/&lt;cli&gt;/cli/bin</c>) on <c>PATH</c> after the agent's own bins
    /// (spec 28 §6.5): an agent without its own install uses the account's.
    /// </summary>
    protected string AccountPath => $"export PATH=\"$PATH:{CliAccountPaths.CliBin(Kind)}\";";

    /// <summary>A copy of the account's env files for the process spec; null without any.</summary>
    protected static Dictionary<string, string>? EnvFiles(ExternalRunContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ctx.EnvFiles is { Count: > 0 } files ? new Dictionary<string, string>(files, StringComparer.Ordinal) : null;
    }

    protected Dictionary<string, string> Environment(ExternalRunContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["OTOMO_RUN_ID"] = ctx.RunId.ToString() };
        if (ctx.Config.Auth is ExternalCliAuth.ApiKey or ExternalCliAuth.Account && !string.IsNullOrEmpty(ctx.ApiKey))
        {
            foreach (var name in Install.ApiKeyEnv)
            {
                env[name] = ctx.ApiKey;
            }
        }
        return env;
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+[0-9A-Za-z.+-]*")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_@%+=:,./-]+$")]
    private static partial Regex SafeWord();
}

/// <summary>Splits bytes into complete lines and keeps the incomplete rest; tracks how many bytes the complete lines used.</summary>
public sealed class LineSplitter
{
    private readonly List<byte> _rest = [];

    /// <summary>A complete line (without its newline) and the bytes it took, newline included.</summary>
    public readonly record struct Line(byte[] Bytes, int Length);

    public IEnumerable<Line> Push(ReadOnlySpan<byte> data)
    {
        var lines = new List<Line>();
        var start = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != (byte)'\n')
            {
                continue;
            }
            _rest.AddRange(data[start..i].ToArray());
            lines.Add(new Line([.. _rest], _rest.Count + 1));
            _rest.Clear();
            start = i + 1;
        }
        _rest.AddRange(data[start..].ToArray());
        return lines;
    }

    public byte[] Rest() => _rest.ToArray();

    public static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
