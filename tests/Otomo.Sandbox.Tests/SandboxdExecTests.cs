using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Otomo.Sandbox.Contracts;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-01: token auth, <c>/v1/health</c>, <c>/v1/exec</c> against a real sandboxd process.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxdExecTests : IAsyncLifetime
{
    private SandboxdProcess _sbd = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _sbd = await SandboxdProcess.StartAsync(["shell", "office-gen"], ct: Ct);

    public async ValueTask DisposeAsync() => await _sbd.DisposeAsync();

    [Fact]
    public async Task Requests_without_the_token_are_rejected()
    {
        using var anonymous = new HttpClient { BaseAddress = _sbd.BaseUri };
        (await anonymous.GetAsync("v1/health", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrong = await anonymous.PostAsJsonAsync("v1/exec", new ExecRequest { Command = "touch pwned" }, SandboxdJsonContext.Default.ExecRequest, Ct);
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        File.Exists(Path.Combine(_sbd.Workspace, "pwned")).ShouldBeFalse();
        _sbd.Log.ShouldNotContain(_sbd.Token);
    }

    [Fact]
    public async Task Health_reports_version_and_capabilities()
    {
        var health = await _sbd.Client.GetFromJsonAsync("v1/health", SandboxdJsonContext.Default.HealthInfo, Ct);
        health!.Capabilities.ShouldBe(["shell", "office-gen"]);
        health.Version.ShouldNotBeNullOrEmpty();
        health.UptimeSeconds.ShouldBeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Exec_runs_a_login_shell_as_the_daemon_user_in_the_workspace()
    {
        var result = await _sbd.ExecAsync("whoami; pwd; echo \"home=$HOME\"; echo oops >&2; exit 3", ct: Ct);
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe(Environment.UserName);
        lines[1].ShouldBe(_sbd.Workspace);
        lines[2].ShouldBe("home=" + _sbd.Home);
        result.Stderr.ShouldBe("oops\n");
        result.ExitCode.ShouldBe(3);
        result.TimedOut.ShouldBeFalse();
        result.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task Exec_passes_cwd_env_and_stdin()
    {
        Directory.CreateDirectory(Path.Combine(_sbd.Workspace, "sub"));
        var response = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest
        {
            Command = "pwd; echo \"$GREETING\"; cat",
            Cwd = "sub",
            Env = new() { ["GREETING"] = "hello" },
            Stdin = "from stdin",
        }, SandboxdJsonContext.Default.ExecRequest, Ct);
        var result = (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.ExecResult, Ct))!;
        result.Stdout.ShouldBe($"{_sbd.Workspace}/sub\nhello\nfrom stdin");

        var missing = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest { Command = "true", Cwd = "/does/not/exist" }, SandboxdJsonContext.Default.ExecRequest, Ct);
        missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await missing.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.SandboxdError, Ct))!.ErrorCode.ShouldBe("cwd_not_found");
    }

    [Fact]
    public async Task Env_files_set_variables_for_one_command_without_leaking_them()
    {
        // Spec 28 §5.2 (CA-03): the value comes from a file in the sandbox, loses one trailing newline and stays out of logs.
        const string Secret = "sk-ant-oat01-env-file-value-for-the-test";
        var tokenFile = Path.Combine(_sbd.Home, "token");
        File.WriteAllText(tokenFile, Secret + "\n");
        var response = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest
        {
            Command = "printf '%s|' \"$TOKEN\"; printf '%s' \"${TOKEN2:-unset}\"",
            EnvFiles = new() { ["TOKEN"] = tokenFile },
        }, SandboxdJsonContext.Default.ExecRequest, Ct);
        (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.ExecResult, Ct))!.Stdout.ShouldBe(Secret + "|unset");
        _sbd.Log.ShouldNotContain(Secret);

        var started = await _sbd.Client.PostAsJsonAsync("v1/processes", new ProcessStartSpec
        {
            Command = "printf '%s' \"$TOKEN\" > from-process",
            Shell = true,
            EnvFiles = new() { ["TOKEN"] = tokenFile },
        }, SandboxdJsonContext.Default.ProcessStartSpec, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await started.Content.ReadAsStringAsync(Ct)).ShouldNotContain(Secret);
        var written = Path.Combine(_sbd.Workspace, "from-process");
        for (var i = 0; i < 100 && !(File.Exists(written) && File.ReadAllText(written).Length > 0); i++)
        {
            await Task.Delay(50, Ct);
        }
        File.ReadAllText(written).ShouldBe(Secret);

        var missing = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest { Command = "true", EnvFiles = new() { ["TOKEN"] = "/does/not/exist" } },
            SandboxdJsonContext.Default.ExecRequest, Ct);
        missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await missing.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.SandboxdError, Ct))!.ErrorCode.ShouldBe("env_file_missing");

        File.WriteAllText(tokenFile, new string('x', 16 * 1024 + 1));
        var large = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest { Command = "true", EnvFiles = new() { ["TOKEN"] = tokenFile } },
            SandboxdJsonContext.Default.ExecRequest, Ct);
        large.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await large.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.SandboxdError, Ct))!.ErrorCode.ShouldBe("env_file_too_large");
    }

    [Fact]
    public async Task Exec_timeout_kills_the_whole_process_group()
    {
        var marker = Path.Combine(_sbd.Workspace, "late");
        var watch = Stopwatch.StartNew();
        var result = await _sbd.ExecAsync($"(sleep 3; touch {marker}) & sleep 30", timeoutSeconds: 1, ct: Ct);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        result.TimedOut.ShouldBeTrue();
        result.ExitCode.ShouldNotBe(0);

        // The background child was in the same group and died with it.
        await Task.Delay(TimeSpan.FromSeconds(3.5), Ct);
        File.Exists(marker).ShouldBeFalse();
    }

    [Fact]
    public async Task Exec_caps_each_stream_at_max_output_bytes()
    {
        var response = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest
        {
            Command = "head -c 100000 /dev/zero | tr '\\0' a; head -c 10 /dev/zero | tr '\\0' b >&2",
            MaxOutputBytes = 1000,
        }, SandboxdJsonContext.Default.ExecRequest, Ct);
        var result = (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.ExecResult, Ct))!;
        result.Stdout.Length.ShouldBe(1000);
        result.Stdout.ShouldBe(new string('a', 1000));
        result.Stderr.ShouldBe("bbbbbbbbbb");
        result.Truncated.ShouldBeTrue();
        result.ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task Exec_rejects_out_of_range_timeouts()
    {
        var response = await _sbd.Client.PostAsJsonAsync("v1/exec", new ExecRequest { Command = "true", TimeoutSeconds = 3601 }, SandboxdJsonContext.Default.ExecRequest, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
