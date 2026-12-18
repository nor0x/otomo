using System.Text;
using System.Text.RegularExpressions;
using Otomo.Server.Auth;

namespace Otomo.Server.Hosting;

/// <summary>
/// <c>otomo-server install-service</c> (spec 03 §5.1, spec 22 §5.3, D54): writes a systemd unit for this self-contained
/// <c>otomo-server</c> and, when it does not exist yet, a root-only environment file with a new setup token. It creates
/// no user and runs no <c>systemctl</c>; it prints those steps.
/// </summary>
public static partial class InstallServiceCommand
{
    public const string Usage = """
        Usage: otomo-server install-service [options]
        Writes a systemd unit for this otomo-server and, if it does not exist yet, a root-only environment file with a
        new setup token (docs/guides/deploy-bare-metal.md). Creates no user and starts nothing.
          --name <name>           unit name (default otomo: otomo.service)
          --user <user>           the account the server runs as (default otomo)
          --data-dir <dir>        the data folder (default /var/lib/otomo)
          --urls <urls>           where the server listens (default http://127.0.0.1:8080)
          --docker-group <group>  the group of the Docker socket (default docker)
          --no-docker             no Docker group (no sandboxes, or another engine)
          --env-file <file>       the environment file (default /etc/otomo/otomo.env)
          --unit-dir <dir>        where the unit is written (default /etc/systemd/system)
          --exec <path>           the otomo-server executable (default: this one)
          --print                 print the unit to standard output and write nothing
          --force                 replace an existing unit (the environment file is never replaced)
        """;

    public const string DefaultUrls = "http://127.0.0.1:8080";

    /// <summary>0 on success, 1 when writing failed or was refused, 2 for wrong arguments.</summary>
    public static Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error, CancellationToken ct) =>
        RunAsync(args, InstallServiceHost.Current, output, error, ct);

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> args, InstallServiceHost host, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        string name = "otomo", user = "otomo", dataDir = "/var/lib/otomo", urls = DefaultUrls, dockerGroup = "docker";
        string envFile = "/etc/otomo/otomo.env", unitDir = "/etc/systemd/system";
        string? exec = null;
        bool noDocker = false, print = false, force = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var hasValue = i + 1 < args.Count;
            switch (arg)
            {
                case "-h" or "--help":
                    await output.WriteLineAsync(Usage.AsMemory(), ct);
                    return 0;
                case "--no-docker":
                    noDocker = true;
                    break;
                case "--print":
                    print = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--name" when hasValue: name = args[++i]; break;
                case "--user" when hasValue: user = args[++i]; break;
                case "--data-dir" when hasValue: dataDir = args[++i]; break;
                case "--urls" when hasValue: urls = args[++i]; break;
                case "--docker-group" when hasValue: dockerGroup = args[++i]; break;
                case "--env-file" when hasValue: envFile = args[++i]; break;
                case "--unit-dir" when hasValue: unitDir = args[++i]; break;
                case "--exec" when hasValue: exec = args[++i]; break;
                default:
                    return await FailAsync(error, 2, $"Unknown argument or missing value: {arg}", usage: true, ct);
            }
        }

        if (!host.IsLinux)
        {
            return await FailAsync(error, 1, "install-service writes a systemd unit and runs on Linux only.", usage: false, ct);
        }
        exec ??= host.ProcessPath;
        if (exec is null)
        {
            return await FailAsync(error, 2, "The path of this executable is unknown; pass --exec <path>.", usage: true, ct);
        }
        var problem = Validate(name, user, dataDir, urls, noDocker ? null : dockerGroup, envFile, unitDir, exec);
        if (problem is not null)
        {
            return await FailAsync(error, 2, problem, usage: true, ct);
        }
        if (Path.GetFileNameWithoutExtension(exec) == "dotnet")
        {
            return await FailAsync(error, 1,
                "This otomo-server runs on the dotnet host (a framework-dependent build). Use the otomo-server of a server " +
                "archive (otomo-server-<version>-<rid>.tar.gz), or pass --exec <path>.", usage: false, ct);
        }
        if (!host.FileExists(exec))
        {
            return await FailAsync(error, 1, $"No otomo-server at {exec}.", usage: false, ct);
        }

        var unit = new ServiceUnit(name, user, dataDir, urls, noDocker ? null : dockerGroup, envFile, exec);
        if (unit.Urls.Split(';').Any(u => !StartupService.IsLoopback(u)))
        {
            await error.WriteLineAsync(($"Warning: {urls} listens beyond this machine. Prefer loopback behind a reverse proxy with HTTPS or tailscale serve (docs/security.md).").AsMemory(), ct);
        }
        if (unit.DockerGroup is { } group && !host.GroupExists(group))
        {
            await error.WriteLineAsync(($"Warning: the group {group} does not exist. The service does not start until it does (install Docker first), or pass --no-docker.").AsMemory(), ct);
        }
        if (print)
        {
            await output.WriteAsync(unit.Render().AsMemory(), ct);
            return 0;
        }

        var unitFile = Path.Combine(unitDir, name + ".service");
        try
        {
            if (File.Exists(unitFile) && !force)
            {
                return await FailAsync(error, 1, $"{unitFile} exists; --force replaces it.", usage: false, ct);
            }
            Directory.CreateDirectory(unitDir);
            await WriteFileAsync(unitFile, unit.Render(), FileMode.Create,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, ct);
            await output.WriteLineAsync(($"Wrote {unitFile}.").AsMemory(), ct);

            if (File.Exists(envFile))
            {
                await output.WriteLineAsync(($"Kept {envFile} as it is.").AsMemory(), ct);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(envFile)!);
                await WriteFileAsync(envFile, ServiceUnit.EnvironmentFile(name, host.NewSetupToken()), FileMode.CreateNew,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite, ct);
                await output.WriteLineAsync(($"Wrote {envFile} (readable by root only) with a new setup token. Read it with: sudo grep SETUPTOKEN {envFile}").AsMemory(), ct);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return await FailAsync(error, 1, $"Could not write the service files: {ex.Message} Run it with sudo, or use --print.", usage: false, ct);
        }

        var next = new StringBuilder()
            .AppendLine("Next, as root:")
            .AppendLine(CultureInvariant($"  getent passwd {user} >/dev/null || useradd --system --user-group --home-dir {dataDir} --no-create-home --shell /usr/sbin/nologin {user}"))
            .AppendLine("  systemctl daemon-reload")
            .AppendLine(CultureInvariant($"  systemctl enable --now {name}"))
            .AppendLine(CultureInvariant($"  journalctl -u {name} -f"));
        await output.WriteAsync(next.ToString().AsMemory(), ct);
        return 0;
    }

    private static string CultureInvariant(FormattableString value) => FormattableString.Invariant(value);

    private static async Task<int> FailAsync(TextWriter error, int code, string message, bool usage, CancellationToken ct)
    {
        await error.WriteLineAsync(message.AsMemory(), ct);
        if (usage)
        {
            await error.WriteLineAsync(Usage.AsMemory(), ct);
        }
        return code;
    }

    private static async Task WriteFileAsync(string path, string content, FileMode mode, UnixFileMode unixMode, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = unixMode;
        }
        await using (var stream = new FileStream(path, options))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            await writer.WriteAsync(content.AsMemory(), ct);
        }
        if (!OperatingSystem.IsWindows())
        {
            // An existing file keeps its old mode on open; set it explicitly.
            File.SetUnixFileMode(path, unixMode);
        }
    }

    /// <summary>Names and paths go into the unit unquoted, so only plain characters are allowed (no spaces, %, $ or \).</summary>
    internal static string? Validate(
        string name, string user, string dataDir, string urls, string? dockerGroup, string envFile, string unitDir, string exec)
    {
        if (!UnitName().IsMatch(name))
        {
            return $"Not a plain unit name: {name}";
        }
        if (!AccountName().IsMatch(user))
        {
            return $"Not a plain user name: {user}";
        }
        if (dockerGroup is not null && !AccountName().IsMatch(dockerGroup))
        {
            return $"Not a plain group name: {dockerGroup}";
        }
        foreach (var (option, path) in new[] { ("--data-dir", dataDir), ("--env-file", envFile), ("--unit-dir", unitDir), ("--exec", exec) })
        {
            if (!PlainPath().IsMatch(path) || path.Split('/').Any(segment => segment is "." or ".."))
            {
                return $"{option} must be an absolute path of plain characters: {path}";
            }
        }
        if (dataDir.TrimEnd('/').Length == 0)
        {
            return "--data-dir must not be /";
        }
        var parts = urls.Split(';');
        if (parts.Length == 0 || parts.Any(u => !UrlText().IsMatch(u)
            || !Uri.TryCreate(u.Replace("*", "0.0.0.0", StringComparison.Ordinal).Replace("+", "0.0.0.0", StringComparison.Ordinal), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")))
        {
            return $"--urls must be http or https URLs separated by ';': {urls}";
        }
        return null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex UnitName();

    [GeneratedRegex("^[a-z_][a-z0-9_-]{0,31}$")]
    private static partial Regex AccountName();

    [GeneratedRegex("^/[A-Za-z0-9._/@+-]*$")]
    private static partial Regex PlainPath();

    [GeneratedRegex(@"^https?://[A-Za-z0-9.:\[\]*+_-]+(/[A-Za-z0-9._/-]*)?$")]
    private static partial Regex UrlText();
}

/// <summary>What <see cref="InstallServiceCommand"/> needs from the machine; tests pass their own.</summary>
internal sealed record InstallServiceHost(bool IsLinux, string? ProcessPath, Func<string> NewSetupToken, Func<string, bool> GroupExists, Func<string, bool> FileExists)
{
    public static InstallServiceHost Current { get; } = new(
        OperatingSystem.IsLinux(), Environment.ProcessPath, () => AuthTokens.Generate("ots_"), SystemGroupExists, File.Exists);

    /// <summary>Whether <c>/etc/group</c> names the group (systemd refuses to start a unit whose group is unknown).</summary>
    private static bool SystemGroupExists(string group)
    {
        try
        {
            return File.ReadLines("/etc/group").Any(line => line.StartsWith(group + ":", StringComparison.Ordinal));
        }
        catch (IOException)
        {
            return true; // unknown: do not warn
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}

/// <summary>The systemd unit of a bare-metal install (D54).</summary>
internal sealed record ServiceUnit(string Name, string User, string DataDir, string Urls, string? DockerGroup, string EnvFile, string Exec)
{
    public string Render()
    {
        var dataDir = DataDir.TrimEnd('/');
        var workingDirectory = Path.GetDirectoryName(Exec) is { Length: > 0 } folder ? folder : "/";
        var after = DockerGroup is null ? "network-online.target" : "network-online.target docker.service";
        var b = new StringBuilder();
        void Line(string text) => b.Append(text).Append('\n');

        Line("# otomo server, bare metal (docs/guides/deploy-bare-metal.md). Written by otomo-server install-service (D54);");
        Line("# regenerate it with install-service --force rather than editing it. Settings and the setup token: " + EnvFile);
        Line("[Unit]");
        Line("Description=otomo server");
        Line("Documentation=https://github.com/nor0x/otomo/blob/main/docs/guides/deploy-bare-metal.md");
        Line("Wants=network-online.target");
        Line("After=" + after);
        Line("");
        Line("[Service]");
        Line("Type=exec");
        Line("User=" + User);
        Line("Group=" + User);
        if (DockerGroup is not null)
        {
            Line("# The Docker socket's group, for sandboxes. Root-equivalent on this host (docs/security.md, T4).");
            Line("SupplementaryGroups=" + DockerGroup);
        }
        Line("WorkingDirectory=" + workingDirectory);
        Line($"ExecStart={Exec} --data-dir {dataDir} --urls {Urls}");
        Line("EnvironmentFile=-" + EnvFile);
        Line("Environment=ASPNETCORE_ENVIRONMENT=Production DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true");
        if (dataDir.StartsWith("/var/lib/", StringComparison.Ordinal))
        {
            Line("StateDirectory=" + dataDir["/var/lib/".Length..]);
            Line("StateDirectoryMode=0750");
        }
        Line("ReadWritePaths=" + dataDir);
        Line("UMask=0027");
        Line("Restart=on-failure");
        Line("RestartSec=5");
        Line("# The server drains running work for up to 30 s on SIGTERM (spec 03 §6).");
        Line("TimeoutStopSec=40");
        Line("NoNewPrivileges=yes");
        Line("ProtectSystem=strict");
        Line("ProtectHome=yes");
        Line("PrivateTmp=yes");
        Line("PrivateDevices=yes");
        Line("ProtectKernelTunables=yes");
        Line("ProtectKernelModules=yes");
        Line("ProtectKernelLogs=yes");
        Line("ProtectControlGroups=yes");
        Line("ProtectClock=yes");
        Line("ProtectHostname=yes");
        Line("RestrictNamespaces=yes");
        Line("RestrictRealtime=yes");
        Line("RestrictSUIDSGID=yes");
        Line("LockPersonality=yes");
        Line("RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK");
        Line("SystemCallArchitectures=native");
        Line("SystemCallFilter=@system-service");
        Line("SystemCallErrorNumber=EPERM");
        Line("CapabilityBoundingSet=");
        Line("AmbientCapabilities=");
        Line("# Not MemoryDenyWriteExecute: the .NET JIT writes code at run time.");
        Line("");
        Line("[Install]");
        Line("WantedBy=multi-user.target");
        return b.ToString();
    }

    public static string EnvironmentFile(string unitName, string setupToken) => $"""
        # Settings of {unitName}.service (otomo server, docs/guides/deploy-bare-metal.md). systemd reads this file as root
        # before the service starts: keep it readable by root only (0600). Any Otomo:* setting can go here as
        # OTOMO__<SECTION>__<KEY>=value. After a change: systemctl restart {unitName}

        # Protects the first-run setup page, which asks for it. Generated by otomo-server install-service.
        OTOMO__AUTH__SETUPTOKEN={setupToken}

        # The URL people and phones use: https://<machine>.<tailnet>.ts.net with tailscale serve, or your Caddy domain.
        #OTOMO__PUBLICBASEURL=https://otomo.example.com

        # true only behind a reverse proxy on this machine that sets X-Forwarded-* (Caddy). Keep false with tailscale serve.
        #OTOMO__PROXY__TRUSTED=true

        # PostgreSQL instead of SQLite (docs/guides/deploy-postgres.md).
        #OTOMO__DATABASE__PROVIDER=Postgres
        #OTOMO__DATABASE__CONNECTIONSTRING=Host=localhost;Database=otomo;Username=otomo;Password=<password>

        """.ReplaceLineEndings("\n");
}
