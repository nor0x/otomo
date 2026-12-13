using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Otomo.Sandbox.Contracts;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-02: detached processes with output files, follow streaming, stdin and signals.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxdProcessTests : IAsyncLifetime
{
    private SandboxdProcess _sbd = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _sbd = await SandboxdProcess.StartAsync(ct: Ct);

    public async ValueTask DisposeAsync() => await _sbd.DisposeAsync();

    private async Task<ProcessInfo> StartAsync(ProcessStartSpec spec, HttpClient? client = null)
    {
        var response = await (client ?? _sbd.Client).PostAsJsonAsync("v1/processes", spec, SandboxdJsonContext.Default.ProcessStartSpec, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.ProcessInfo, Ct))!;
    }

    private async Task<ProcessInfo> GetAsync(string id) =>
        (await _sbd.Client.GetFromJsonAsync($"v1/processes/{id}", SandboxdJsonContext.Default.ProcessInfo, Ct))!;

    private async Task<ProcessInfo> WaitExitedAsync(string id)
    {
        for (var i = 0; i < 200; i++)
        {
            var info = await GetAsync(id);
            if (info.Status == ProcessStatuses.Exited)
            {
                return info;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException($"Process {id} did not exit.");
    }

    private Task<string> OutputAsync(string id, string stream = "stdout", long offset = 0, bool follow = false) =>
        _sbd.Client.GetStringAsync($"v1/processes/{id}/output?stream={stream}&offset={offset}&follow={follow}", Ct);

    [Fact]
    public async Task Follow_streams_output_until_the_process_exits()
    {
        var p = await StartAsync(new ProcessStartSpec { Command = "for i in 1 2 3; do echo line$i; sleep 0.2; done", Shell = true, Name = "loop" });
        p.Status.ShouldBe(ProcessStatuses.Running);
        p.Pid.ShouldBeGreaterThan(0);
        p.Name.ShouldBe("loop");

        (await OutputAsync(p.ProcessId, follow: true)).ShouldBe("line1\nline2\nline3\n");
        var info = await WaitExitedAsync(p.ProcessId);
        info.ExitCode.ShouldBe(0);
        info.EndedAt.ShouldNotBeNull();
        File.Exists(Path.Combine(_sbd.Home, ".otomo", "proc", p.ProcessId, "meta.json")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(_sbd.Home, ".otomo", "proc", p.ProcessId, "stdout")).ShouldBe("line1\nline2\nline3\n");
    }

    [Fact]
    public async Task Process_survives_the_http_client_disconnecting()
    {
        var marker = Path.Combine(_sbd.Workspace, "survived");
        ProcessInfo p;
        using (var client = new HttpClient { BaseAddress = _sbd.BaseUri })
        {
            client.DefaultRequestHeaders.Authorization = _sbd.Client.DefaultRequestHeaders.Authorization;
            p = await StartAsync(new ProcessStartSpec { Command = $"echo started; sleep 1; touch {marker}; echo done", Shell = true }, client);

            // A follower that goes away mid-stream must not take the process with it.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            using var response = await client.GetAsync($"v1/processes/{p.ProcessId}/output?follow=true", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[8];
            (await stream.ReadAsync(buffer, cts.Token)).ShouldBeGreaterThan(0);
            await cts.CancelAsync();
        }

        var info = await WaitExitedAsync(p.ProcessId);
        info.ExitCode.ShouldBe(0);
        File.Exists(marker).ShouldBeTrue();
        (await OutputAsync(p.ProcessId)).ShouldBe("started\ndone\n");
    }

    [Fact]
    public async Task Output_is_readable_from_any_offset_per_stream()
    {
        var p = await StartAsync(new ProcessStartSpec { Command = "printf 0123456789; printf abc >&2", Shell = true });
        await WaitExitedAsync(p.ProcessId);
        (await OutputAsync(p.ProcessId, offset: 0)).ShouldBe("0123456789");
        (await OutputAsync(p.ProcessId, offset: 5)).ShouldBe("56789");
        (await OutputAsync(p.ProcessId, offset: 10)).ShouldBe("");
        (await OutputAsync(p.ProcessId, offset: 99)).ShouldBe("");
        (await OutputAsync(p.ProcessId, "stderr", 1)).ShouldBe("bc");
    }

    [Fact]
    public async Task Signals_reach_the_process_group()
    {
        var p = await StartAsync(new ProcessStartSpec { Command = "trap 'echo caught; exit 7' INT; sleep 30 & wait", Shell = true });
        await Task.Delay(300, Ct);
        (await _sbd.Client.PostAsJsonAsync($"v1/processes/{p.ProcessId}/signal", new SignalRequest("SIGINT"), SandboxdJsonContext.Default.SignalRequest, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await WaitExitedAsync(p.ProcessId)).ExitCode.ShouldBe(7);
        (await OutputAsync(p.ProcessId)).ShouldBe("caught\n");

        var sleeper = await StartAsync(new ProcessStartSpec { Command = "sleep", Args = ["60"] });
        await _sbd.Client.PostAsJsonAsync($"v1/processes/{sleeper.ProcessId}/signal", new SignalRequest("SIGKILL"), SandboxdJsonContext.Default.SignalRequest, Ct);
        (await WaitExitedAsync(sleeper.ProcessId)).ExitCode.ShouldBe(137);

        var bad = await _sbd.Client.PostAsJsonAsync($"v1/processes/{sleeper.ProcessId}/signal", new SignalRequest("SIGSTOP"), SandboxdJsonContext.Default.SignalRequest, Ct);
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Stdin_can_be_written_and_closed()
    {
        var p = await StartAsync(new ProcessStartSpec { Command = "cat", Stdin = "first\n" });
        using var body = new ByteArrayContent("second\n"u8.ToArray());
        (await _sbd.Client.PostAsync($"v1/processes/{p.ProcessId}/stdin?close=true", body, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await WaitExitedAsync(p.ProcessId)).ExitCode.ShouldBe(0);
        (await OutputAsync(p.ProcessId)).ShouldBe("first\nsecond\n");
    }

    [Fact]
    public async Task Lists_processes_and_answers_404_for_unknown_ones()
    {
        var p = await StartAsync(new ProcessStartSpec { Command = "true" });
        var list = await _sbd.Client.GetFromJsonAsync("v1/processes", SandboxdJsonContext.Default.ProcessInfoArray, Ct);
        list!.Select(x => x.ProcessId).ShouldContain(p.ProcessId);

        var missing = await _sbd.Client.GetAsync("v1/processes/pnope", Ct);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await missing.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.SandboxdError, Ct))!.ErrorCode.ShouldBe("process_not_found");
    }

    [Fact]
    public async Task Stdio_bridges_a_process_over_a_websocket()
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _sbd.Token);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_sbd.Port}/v1/stdio?command=bash&args=-c&args=" + Uri.EscapeDataString("read line; echo \"$GREETING $line\"")), Ct);
        var env = JsonSerializer.SerializeToUtf8Bytes(new StdioStart(new() { ["GREETING"] = "hello" }), SandboxdJsonContext.Default.StdioStart);
        await socket.SendAsync(env, WebSocketMessageType.Text, true, Ct);
        await socket.SendAsync("world\n"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);

        var received = new StringBuilder();
        var buffer = new byte[1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, Ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
        received.ToString().ShouldBe("hello world\n");
    }
}
