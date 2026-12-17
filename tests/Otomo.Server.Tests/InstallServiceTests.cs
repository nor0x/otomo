using System.Diagnostics;
using Otomo.Server.Hosting;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 22 DP-07, D54: <c>otomo-server install-service</c> writes the systemd unit and a root-only environment file with
/// a setup token, refuses what it cannot write safely, and never overwrites the environment file.
/// </summary>
public sealed class InstallServiceTests : IDisposable
{
    private const string Token = "ots_test-token-not-a-secret";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = TestRoot();
    private readonly string _exec;

    public InstallServiceTests()
    {
        var opt = $"{_root}/opt/otomo";
        Directory.CreateDirectory(opt);
        _exec = $"{opt}/otomo-server";
        File.WriteAllText(_exec, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_exec, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// A new test folder as a POSIX path, the only kind the command accepts (D54). On Windows (the dotnet-os CI row) that
    /// is a folder beside the tests on the current drive, written without its drive letter and with forward slashes,
    /// which Windows resolves on the current drive.
    /// </summary>
    private static string TestRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Directory.CreateTempSubdirectory("otomo-install-service-").FullName;
        }
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"otomo-install-service-{Guid.NewGuid():N}")).FullName;
        var drive = Path.GetPathRoot(folder)!;
        if (!string.Equals(drive, Path.GetPathRoot(Environment.CurrentDirectory), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The tests must run from the drive of {folder}.");
        }
        return "/" + Path.GetRelativePath(drive, folder).Replace('\\', '/');
    }

    private string UnitDir => $"{_root}/etc/systemd/system";
    private string EnvFile => $"{_root}/etc/otomo/otomo.env";

    private InstallServiceHost Host(bool linux = true, string? processPath = null, bool groupExists = true) =>
        new(linux, processPath ?? _exec, () => Token, _ => groupExists, File.Exists);

    private async Task<(int Code, string Output, string Error)> RunAsync(InstallServiceHost host, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await InstallServiceCommand.RunAsync(args, host, output, error, Ct);
        return (code, output.ToString(), error.ToString());
    }

    private string[] Paths(params string[] more) => ["--unit-dir", UnitDir, "--env-file", EnvFile, .. more];

    [Fact]
    public async Task Writes_the_hardened_unit_and_an_environment_file_with_a_setup_token()
    {
        var (code, output, error) = await RunAsync(Host(), Paths());

        code.ShouldBe(0, error);
        error.ShouldBeEmpty();
        var unit = await File.ReadAllTextAsync($"{UnitDir}/otomo.service", Ct);
        var lines = unit.Split('\n');
        lines.ShouldContain("User=otomo");
        lines.ShouldContain("Group=otomo");
        lines.ShouldContain("SupplementaryGroups=docker");
        lines.ShouldContain($"ExecStart={_exec} --data-dir /var/lib/otomo --urls http://127.0.0.1:8080");
        lines.ShouldContain($"WorkingDirectory={Path.GetDirectoryName(_exec)}");
        lines.ShouldContain($"EnvironmentFile=-{EnvFile}");
        lines.ShouldContain("StateDirectory=otomo");
        lines.ShouldContain("ReadWritePaths=/var/lib/otomo");
        lines.ShouldContain("TimeoutStopSec=40");
        lines.ShouldContain("After=network-online.target docker.service");
        foreach (var hardening in new[]
        {
            "NoNewPrivileges=yes", "ProtectSystem=strict", "ProtectHome=yes", "PrivateTmp=yes", "PrivateDevices=yes",
            "ProtectKernelTunables=yes", "ProtectKernelModules=yes", "ProtectControlGroups=yes", "RestrictNamespaces=yes",
            "RestrictSUIDSGID=yes", "LockPersonality=yes", "RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK",
            "SystemCallFilter=@system-service", "CapabilityBoundingSet=", "AmbientCapabilities=", "UMask=0027",
        })
        {
            lines.ShouldContain(hardening);
        }
        lines.ShouldNotContain(l => l.StartsWith("MemoryDenyWriteExecute=", StringComparison.Ordinal));
        lines.ShouldContain("WantedBy=multi-user.target");

        var env = await File.ReadAllTextAsync(EnvFile, Ct);
        env.Split('\n').ShouldContain($"OTOMO__AUTH__SETUPTOKEN={Token}");
        output.ShouldNotContain(Token);
        output.ShouldContain("useradd --system --user-group --home-dir /var/lib/otomo");
        output.ShouldContain("systemctl enable --now otomo");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(EnvFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode($"{UnitDir}/otomo.service")
                .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    [Fact]
    public async Task Options_change_the_unit_and_no_docker_leaves_the_group_out()
    {
        var (code, output, _) = await RunAsync(Host(), "--print", "--name", "otomo-test", "--user", "svc", "--no-docker",
            "--data-dir", "/srv/otomo", "--urls", "http://127.0.0.1:9000", "--env-file", EnvFile, "--exec", _exec);

        code.ShouldBe(0);
        var lines = output.Split('\n');
        lines.ShouldContain("User=svc");
        lines.ShouldContain($"ExecStart={_exec} --data-dir /srv/otomo --urls http://127.0.0.1:9000");
        lines.ShouldContain("ReadWritePaths=/srv/otomo");
        lines.ShouldContain("After=network-online.target");
        lines.ShouldNotContain(l => l.StartsWith("SupplementaryGroups=", StringComparison.Ordinal));
        lines.ShouldNotContain(l => l.StartsWith("StateDirectory=", StringComparison.Ordinal)); // not under /var/lib
    }

    [Fact]
    public async Task Print_writes_nothing_and_shows_no_token()
    {
        var (code, output, _) = await RunAsync(Host(), Paths("--print"));

        code.ShouldBe(0);
        output.ShouldStartWith("# otomo server");
        output.ShouldNotContain(Token);
        Directory.Exists(UnitDir).ShouldBeFalse();
        File.Exists(EnvFile).ShouldBeFalse();
    }

    [Fact]
    public async Task An_existing_unit_is_replaced_only_with_force_and_the_environment_file_never()
    {
        (await RunAsync(Host(), Paths())).Code.ShouldBe(0);
        await File.WriteAllTextAsync(EnvFile, "OTOMO__AUTH__SETUPTOKEN=mine\n", Ct);

        var (code, _, error) = await RunAsync(Host(), Paths("--urls", "http://127.0.0.1:8081"));
        code.ShouldBe(1);
        error.ShouldContain("--force");
        (await File.ReadAllTextAsync($"{UnitDir}/otomo.service", Ct)).ShouldContain("--urls http://127.0.0.1:8080");

        var (forced, output, _) = await RunAsync(Host(), Paths("--urls", "http://127.0.0.1:8081", "--force"));
        forced.ShouldBe(0);
        output.ShouldContain("Kept");
        (await File.ReadAllTextAsync($"{UnitDir}/otomo.service", Ct)).ShouldContain("--urls http://127.0.0.1:8081");
        (await File.ReadAllTextAsync(EnvFile, Ct)).ShouldBe("OTOMO__AUTH__SETUPTOKEN=mine\n");
    }

    [Theory]
    [InlineData("--data-dir", "relative/data")]
    [InlineData("--data-dir", "/var/lib/otomo data")]
    [InlineData("--data-dir", "/var/lib/%h")]
    [InlineData("--data-dir", "/var/lib/../etc")]
    [InlineData("--data-dir", "/")]
    [InlineData("--env-file", "otomo.env")]
    [InlineData("--name", "Otomo Server")]
    [InlineData("--user", "root;rm")]
    [InlineData("--docker-group", "docker group")]
    [InlineData("--urls", "ftp://127.0.0.1:21")]
    [InlineData("--urls", "http://127.0.0.1:8080 --mode embedded")]
    [InlineData("--unknown", "x")]
    public async Task Wrong_arguments_exit_with_2(string option, string value)
    {
        var (code, _, error) = await RunAsync(Host(), Paths("--print", option, value));
        code.ShouldBe(2);
        error.ShouldContain("Usage: otomo-server install-service");
    }

    [Fact]
    public async Task It_refuses_other_systems_the_dotnet_host_and_a_missing_executable()
    {
        var (code, _, error) = await RunAsync(Host(linux: false), Paths("--print"));
        code.ShouldBe(1);
        error.ShouldContain("Linux only");

        (code, _, error) = await RunAsync(Host(processPath: "/usr/share/dotnet/dotnet"), Paths("--print"));
        code.ShouldBe(1);
        error.ShouldContain("framework-dependent");

        (code, _, error) = await RunAsync(Host(), Paths("--print", "--exec", "/opt/otomo/missing-otomo-server"));
        code.ShouldBe(1);
        error.ShouldContain("No otomo-server");
    }

    [Fact]
    public async Task It_warns_about_a_public_bind_and_a_missing_docker_group()
    {
        var (code, _, error) = await RunAsync(Host(groupExists: false), Paths("--print", "--urls", "http://0.0.0.0:8080"));
        code.ShouldBe(0);
        error.ShouldContain("listens beyond this machine");
        error.ShouldContain("group docker does not exist");
    }

    [Fact]
    public async Task A_folder_it_cannot_write_fails_with_a_hint()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return; // root writes anywhere
        }
        var locked = $"{_root}/locked";
        Directory.CreateDirectory(locked);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (code, _, error) = await RunAsync(Host(), "--unit-dir", locked, "--env-file", EnvFile);
            code.ShouldBe(1);
            error.ShouldContain("sudo");
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Through the real entry point: <c>otomo-server install-service</c> exits before the server starts.</summary>
    [Fact]
    public async Task The_server_executable_dispatches_install_service()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "otomo-server.dll");
        File.Exists(dll).ShouldBeTrue();

        var (code, output, error) = await RunProcessAsync("dotnet", dll, "install-service", "--print");
        code.ShouldBe(1, output);
        if (!OperatingSystem.IsLinux())
        {
            // D54: Linux only; elsewhere the command refuses before anything else (the Windows and macOS CI rows).
            error.ShouldContain("runs on Linux only");
            return;
        }
        error.ShouldContain("framework-dependent");

        (code, output, error) = await RunProcessAsync("dotnet", dll, "install-service", "--print", "--exec", _exec);
        code.ShouldBe(0, error);
        output.ShouldContain($"ExecStart={_exec} --data-dir /var/lib/otomo");
    }

    /// <summary>systemd's own check of the unit, where systemd-analyze exists (Linux CI, D54).</summary>
    [Fact]
    public async Task Systemd_analyze_verify_accepts_the_unit()
    {
        var analyze = new[] { "/usr/bin/systemd-analyze", "/bin/systemd-analyze" }.FirstOrDefault(File.Exists);
        if (!OperatingSystem.IsLinux() || analyze is null)
        {
            Assert.Skip("systemd-analyze is not installed");
        }
        (await RunAsync(Host(), Paths())).Code.ShouldBe(0);

        var (code, output, error) = await RunProcessAsync(analyze, "verify", $"{UnitDir}/otomo.service");
        // verify reports problems of this unit by its file name; other output is about the host's own units.
        (output + error).ShouldNotContain("otomo.service:");
        code.ShouldBe(0, output + error);
    }

    private static async Task<(int Code, string Output, string Error)> RunProcessAsync(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await output, await error);
    }
}
