using System.Net;
using Otomo.Sandbox.Contracts;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-04: terminals as tmux sessions through control mode and the WebSocket protocol.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxdTerminalTests : IAsyncLifetime
{
    private SandboxdProcess _sbd = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _sbd = await SandboxdProcess.StartAsync(ct: Ct);

    public async ValueTask DisposeAsync() => await _sbd.DisposeAsync();

    private Uri Pty(string session, string query = "cols=80&rows=24") => new($"ws://127.0.0.1:{_sbd.Port}/v1/pty/{session}?{query}");

    private Task<TerminalTestClient> ConnectAsync(string session, string query = "cols=80&rows=24") =>
        TerminalTestClient.ConnectAsync(Pty(session, query), _sbd.Token, Ct);

    [Fact]
    public async Task Keystrokes_reach_the_shell_and_output_comes_back()
    {
        await using var terminal = await ConnectAsync("main");
        await terminal.SendAsync("echo hello-$((20+3))\r", Ct);
        await terminal.WaitForAsync("hello-23", Ct);
    }

    [Fact]
    public async Task Resize_applies_to_the_terminal()
    {
        await using var terminal = await ConnectAsync("main", "cols=100&rows=30");
        await terminal.SendAsync("stty size\r", Ct);
        await terminal.WaitForAsync("30 100", Ct);

        await terminal.ResizeAsync(132, 41, Ct);
        await Task.Delay(300, Ct);
        await terminal.SendAsync("stty size\r", Ct);
        await terminal.WaitForAsync("41 132", Ct);
    }

    [Fact]
    public async Task Reattach_shows_scrollback()
    {
        await using (var first = await ConnectAsync("work"))
        {
            await first.SendAsync("for i in $(seq 1 60); do echo scroll-line-$i; done\r", Ct);
            await first.WaitForAsync("scroll-line-60", Ct);
        }

        // The session lives on in tmux; a new client gets the history first.
        await using var second = await ConnectAsync("work");
        await second.WaitForAsync("scroll-line-1\r\n", Ct);
        await second.WaitForAsync("scroll-line-60", Ct);
        await second.SendAsync("echo still-$((2*21))\r", Ct);
        await second.WaitForAsync("still-42", Ct);
    }

    [Fact]
    public async Task Two_clients_share_one_session()
    {
        await using var a = await ConnectAsync("shared");
        await using var b = await ConnectAsync("shared");
        await a.SendAsync("echo from-a-$((3*3))\r", Ct);
        await b.WaitForAsync("from-a-9", Ct);
    }

    [Fact]
    public async Task Interactive_vim_works_through_the_terminal()
    {
        // Spec 09 SB-04 needs a real vim where the tests run; it is not optional (no skip).
        File.Exists("/usr/bin/vim").ShouldBeTrue("vim is required for the SB-04 terminal test: install vim (the Docker test covers the image).");
        await TerminalTestClient.RunVimScenarioAsync(Pty("editor"), _sbd.Token, "notes.txt", Ct);
        File.ReadAllText(Path.Combine(_sbd.Workspace, "notes.txt")).ShouldBe("hello from vim\n");
    }

    [Fact]
    public async Task Exiting_the_shell_sends_the_exit_code()
    {
        await using var terminal = await ConnectAsync("short");
        await terminal.SendAsync("exit 5\r", Ct);
        await terminal.WaitForExitAsync(Ct);
        terminal.Exit.ShouldNotBeNull();
        terminal.Exit.Code.ShouldBe(5);
    }

    [Fact]
    public async Task Custom_command_lists_and_deletes_sessions()
    {
        await using (var terminal = await ConnectAsync("logs", "cols=80&rows=24&command=" + Uri.EscapeDataString("bash --norc")))
        {
            await terminal.SendAsync("echo up\r", Ct);
            await terminal.WaitForAsync("up", Ct);
            var sessions = await _sbd.Client.GetFromJsonAsync("v1/pty", SandboxdJsonContext.Default.TerminalSessionInfoArray, Ct);
            var logs = sessions!.Single(s => s.Session == "logs");
            logs.Command.ShouldBe("bash --norc");
            logs.Attached.ShouldBeTrue();
        }

        (await _sbd.Client.DeleteAsync("v1/pty/logs", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _sbd.Client.GetFromJsonAsync("v1/pty", SandboxdJsonContext.Default.TerminalSessionInfoArray, Ct))!.ShouldNotContain(s => s.Session == "logs");
        (await _sbd.Client.DeleteAsync("v1/pty/logs", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _sbd.Client.GetAsync("v1/pty/Bad_Name", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
