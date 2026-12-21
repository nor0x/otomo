using System.Formats.Tar;
using System.Text;
using Otomo.Core;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Fake;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// SB-05: the <see cref="ISandboxSession"/> contract. The same tests run against the real sandboxd (through
/// <see cref="SandboxdClient"/>) and against <see cref="FakeSandboxSession"/>, so the fake stays honest.
/// Paths are relative to the workspace, which differs between the two.
/// </summary>
public abstract class SandboxSessionContractTests : IAsyncLifetime
{
    protected ISandboxSession Session { get; set; } = null!;
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public abstract ValueTask InitializeAsync();

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Scripts the fake for commands the real sandbox simply runs.</summary>
    protected virtual void Arrange(Action<FakeSandboxSession> script) { }

    private async Task WriteAsync(string path, string text, string? mode = null)
    {
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await Session.WriteFileAsync(path, body, mode, Ct);
    }

    private async Task<string> ReadAsync(string path) => Encoding.UTF8.GetString((await Session.ReadFileAsync(path, 0, null, Ct)).Data);

    private static async Task<OtomoException> FailsAsync(Func<Task> call, string code, int status)
    {
        var ex = await Should.ThrowAsync<OtomoException>(call);
        ex.ErrorCode.ShouldBe(code);
        ex.StatusCode.ShouldBe(status);
        return ex;
    }

    [Fact]
    public async Task Health_reports_capabilities()
    {
        var health = await Session.HealthAsync(Ct);
        health.Capabilities.ShouldContain("shell");
    }

    [Fact]
    public async Task Exec_returns_output_and_exit_code_and_validates()
    {
        Arrange(s => s.OnExec("echo hello", "hello\n").OnExec("exit 4", "", 4, "bad\n"));
        var ok = await Session.ExecAsync(new ExecRequest { Command = "echo hello" }, Ct);
        ok.ExitCode.ShouldBe(0);
        ok.Stdout.ShouldBe("hello\n");
        var failed = await Session.ExecAsync(new ExecRequest { Command = "echo bad >&2; exit 4" }, Ct);
        failed.ExitCode.ShouldBe(4);
        failed.Stderr.ShouldBe("bad\n");

        await FailsAsync(() => Session.ExecAsync(new ExecRequest { Command = "true", Cwd = "missing-dir" }, Ct), "cwd_not_found", 400);
        await FailsAsync(() => Session.ExecAsync(new ExecRequest { Command = "true", TimeoutSeconds = 0 }, Ct), "invalid_request", 400);
    }

    [Fact]
    public async Task Files_write_read_ranges_and_errors()
    {
        await WriteAsync("dir/a.txt", "0123456789", "0600");
        var part = await Session.ReadFileAsync("dir/a.txt", 2, 3, Ct);
        Encoding.UTF8.GetString(part.Data).ShouldBe("234");
        part.Offset.ShouldBe(2);
        part.TotalSize.ShouldBe(10);

        var stat = await Session.StatAsync("dir/a.txt", Ct);
        stat.Type.ShouldBe(FileTypes.File);
        stat.Size.ShouldBe(10);
        stat.Mode.ShouldBe("0600");
        stat.Path.ShouldEndWith("/workspace/dir/a.txt");
        (await Session.StatAsync("dir", Ct)).Type.ShouldBe(FileTypes.Dir);

        // Overwriting keeps the mode.
        await WriteAsync("dir/a.txt", "new");
        (await Session.StatAsync("dir/a.txt", Ct)).Mode.ShouldBe("0600");
        (await ReadAsync("dir/a.txt")).ShouldBe("new");

        await FailsAsync(() => Session.ReadFileAsync("dir/missing.txt", 0, null, Ct), "file_not_found", 404);
        await FailsAsync(() => Session.ReadFileAsync("dir", 0, null, Ct), "is_directory", 400);
        await FailsAsync(() => Session.StatAsync("nope", Ct), "file_not_found", 404);
    }

    [Fact]
    public async Task List_honours_depth_and_glob()
    {
        await WriteAsync("l/one.md", "1");
        await WriteAsync("l/two.txt", "2");
        await WriteAsync("l/sub/three.md", "3");

        var shallow = await Session.ListAsync("l", 1, null, Ct);
        shallow.Truncated.ShouldBeFalse();
        shallow.Entries.Select(e => Path.GetFileName(e.Path)).ShouldBe(["sub", "one.md", "two.txt"]);

        var deep = await Session.ListAsync("l", 2, "*.md", Ct);
        deep.Entries.Select(e => Path.GetFileName(e.Path)).Order(StringComparer.Ordinal).ShouldBe(["one.md", "three.md"]);
    }

    [Fact]
    public async Task Edit_replaces_unique_text_and_reports_conflicts()
    {
        await WriteAsync("e.txt", "alpha beta beta");
        (await Session.EditFileAsync("e.txt", "alpha", "ALPHA", false, Ct)).Replacements.ShouldBe(1);
        await FailsAsync(() => Session.EditFileAsync("e.txt", "beta", "x", false, Ct), "ambiguous", 409);
        await FailsAsync(() => Session.EditFileAsync("e.txt", "gamma", "x", false, Ct), "not_found", 409);
        (await Session.EditFileAsync("e.txt", "beta", "B", true, Ct)).Replacements.ShouldBe(2);
        (await ReadAsync("e.txt")).ShouldBe("ALPHA B B");
    }

    [Fact]
    public async Task Delete_needs_recursive_for_non_empty_folders()
    {
        await WriteAsync("d/x.txt", "x");
        await FailsAsync(() => Session.DeleteFileAsync("d", false, Ct), "directory_not_empty", 409);
        await Session.DeleteFileAsync("d", true, Ct);
        await FailsAsync(() => Session.StatAsync("d/x.txt", Ct), "file_not_found", 404);
    }

    [Fact]
    public async Task Search_finds_lines_and_caps_results()
    {
        await WriteAsync("s/a.cs", "class A\n// TODO one\n");
        await WriteAsync("s/b.cs", "// TODO two\n// TODO three\n");
        await WriteAsync("s/c.md", "TODO not code\n");

        var result = await Session.SearchAsync(new SearchRequest { Pattern = "TODO", Path = "s", Glob = "*.cs" }, Ct);
        result.Truncated.ShouldBeFalse();
        result.Matches.Select(m => (Path.GetFileName(m.Path), m.Line, m.Text)).Order().ShouldBe(
            [("a.cs", 2, "// TODO one"), ("b.cs", 1, "// TODO two"), ("b.cs", 2, "// TODO three")]);

        var capped = await Session.SearchAsync(new SearchRequest { Pattern = "TODO", Path = "s", MaxResults = 2 }, Ct);
        capped.Matches.Length.ShouldBe(2);
        capped.Truncated.ShouldBeTrue();
    }

    [Fact]
    public async Task Archives_round_trip_and_reject_traversal()
    {
        using (var tar = new MemoryStream())
        {
            using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "in/hello.txt") { DataStream = new MemoryStream("hi"u8.ToArray()) });
            }
            tar.Position = 0;
            await Session.UploadArchiveAsync("up", tar, Ct);
        }
        (await ReadAsync("up/in/hello.txt")).ShouldBe("hi");

        await using (var download = await Session.DownloadArchiveAsync("up", Ct))
        {
            await using var reader = new TarReader(download);
            var names = new List<string>();
            while (await reader.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
            {
                names.Add(entry.Name.TrimEnd('/'));
            }
            names.ShouldContain("in/hello.txt");
        }

        using var bad = new MemoryStream();
        using (var writer = new TarWriter(bad, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../escape.txt") { DataStream = new MemoryStream("x"u8.ToArray()) });
        }
        bad.Position = 0;
        await FailsAsync(() => Session.UploadArchiveAsync("up", bad, Ct), "archive_entry_outside_path", 400);
    }

    [Fact]
    public async Task Processes_run_in_background_with_readable_output()
    {
        Arrange(s => s.OnProcess(p => p.Command.Contains("echo out", StringComparison.Ordinal) ? new ExecResult(0, "out\n", "", 1, false, false) : null));
        var started = await Session.StartProcessAsync(new ProcessStartSpec { Command = "echo out", Shell = true, Name = "printer" }, Ct);
        started.ProcessId.ShouldNotBeNullOrEmpty();
        started.Name.ShouldBe("printer");

        var output = new StringBuilder();
        await foreach (var chunk in Session.ReadProcessOutputAsync(started.ProcessId, ProcessStream.Stdout, 0, follow: true, Ct))
        {
            output.Append(Encoding.UTF8.GetString(chunk.Span));
        }
        output.ToString().ShouldBe("out\n");

        var info = await Session.GetProcessAsync(started.ProcessId, Ct);
        info.Status.ShouldBe(ProcessStatuses.Exited);
        info.ExitCode.ShouldBe(0);
        (await Session.ListProcessesAsync(Ct)).ShouldContain(p => p.ProcessId == started.ProcessId);

        await FailsAsync(() => Session.GetProcessAsync("p0000000000000000", Ct), "process_not_found", 404);
        await FailsAsync(() => Session.SignalProcessAsync(started.ProcessId, "SIGSTOP", Ct), "invalid_signal", 400);
    }

    [Fact]
    public async Task Unknown_terminal_cannot_be_killed()
    {
        (await Session.ListTerminalsAsync(Ct)).ShouldBeEmpty();
        await FailsAsync(() => Session.KillTerminalAsync("nope", Ct), "terminal_not_found", 404);
    }
}

/// <summary>The contract against a real sandboxd process.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxdClientContractTests : SandboxSessionContractTests
{
    private SandboxdProcess _sbd = null!;
    private int _activity;

    public override async ValueTask InitializeAsync()
    {
        _sbd = await SandboxdProcess.StartAsync(ct: Ct);
        Session = new SandboxdClient(Guid.CreateVersion7(), _sbd.BaseUri, _sbd.Token, () => Interlocked.Increment(ref _activity));
    }

    public override async ValueTask DisposeAsync()
    {
        await _sbd.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task Wrong_token_and_dead_daemon_are_sandbox_unavailable()
    {
        var wrong = new SandboxdClient(Guid.CreateVersion7(), _sbd.BaseUri, "wrong-token");
        var ex = await Should.ThrowAsync<OtomoException>(() => wrong.HealthAsync(Ct));
        ex.ErrorCode.ShouldBe("sandbox_unavailable");
        ex.StatusCode.ShouldBe(503);
        ex.Message.ShouldNotContain(_sbd.Token);

        var dead = new SandboxdClient(Guid.CreateVersion7(), new Uri("http://127.0.0.1:1/"), _sbd.Token);
        (await Should.ThrowAsync<OtomoException>(() => dead.HealthAsync(Ct))).ErrorCode.ShouldBe("sandbox_unavailable");
    }

    [Fact]
    public async Task Calls_report_activity_but_health_checks_do_not()
    {
        await Session.HealthAsync(Ct);
        _activity.ShouldBe(0);
        await Session.ListAsync("", 1, null, Ct);
        _activity.ShouldBeGreaterThan(0);
    }
}

/// <summary>The contract against the TestKit fake.</summary>
public sealed class FakeSandboxSessionContractTests : SandboxSessionContractTests
{
    private readonly FakeSandboxSession _fake = new(Guid.CreateVersion7());

    public override ValueTask InitializeAsync()
    {
        Session = _fake;
        return ValueTask.CompletedTask;
    }

    protected override void Arrange(Action<FakeSandboxSession> script) => script(_fake);

    [Fact]
    public async Task Failure_injection_makes_every_call_fail()
    {
        _fake.Failure = new OtomoException("sandbox_unavailable", "down", 503);
        (await Should.ThrowAsync<OtomoException>(() => _fake.HealthAsync(Ct))).ErrorCode.ShouldBe("sandbox_unavailable");
    }

    [Fact]
    public async Task Echo_terminal_answers_and_exits()
    {
        using var socket = await _fake.ConnectTerminalAsync("main", 80, 24, null, null, Ct);
        await socket.SendAsync("echo hi\r"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Binary, true, Ct);
        var text = new StringBuilder();
        var buffer = new byte[4096];
        while (!text.ToString().Contains("hi\r\n", StringComparison.Ordinal))
        {
            var r = await socket.ReceiveAsync(buffer, Ct);
            text.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
        }
        (await _fake.ListTerminalsAsync(Ct)).Single().Session.ShouldBe("main");
    }
}
