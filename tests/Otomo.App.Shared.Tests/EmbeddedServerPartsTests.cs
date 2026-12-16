using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.EmbeddedServer;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>The shared implementations behind the embedded server manager's abstractions (spec 21 §5.4).</summary>
public sealed class EmbeddedServerPartsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "otomo-na05-" + Guid.CreateVersion7().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task Files_write_secrets_0600_also_over_an_existing_file_and_create_the_folder_0700()
    {
        var files = new EmbeddedServerFiles();
        await files.CreateDirectoryAsync(_folder, Ct);
        var path = Path.Combine(_folder, "embedded.token");
        await File.WriteAllTextAsync(path, "old", Ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        await files.WriteSecretAsync(path, "ote_secret", Ct);

        (await files.ReadTextAsync(path, Ct)).ShouldBe("ote_secret");
        Directory.GetFiles(_folder).ShouldBe([path], "no temporary file is left");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(_folder).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Files_read_missing_files_as_null_and_delete_missing_files_quietly()
    {
        var files = new EmbeddedServerFiles();
        var path = Path.Combine(_folder, "missing.json");

        (await files.ReadTextAsync(path, Ct)).ShouldBeNull();
        await files.DeleteAsync(Path.Combine(Path.GetTempPath(), "otomo-missing-" + Guid.CreateVersion7()), Ct);
    }

    [Fact]
    public void Ports_are_free_loopback_ports_and_a_bound_one_is_not_free()
    {
        var ports = new LoopbackPorts();
        var port = ports.Allocate();
        port.ShouldBeInRange(1, 65535);
        ports.IsFree(port).ShouldBeTrue();

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            ports.IsFree(port).ShouldBeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Client_probes_health_checks_the_token_and_asks_for_shutdown()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/health/ready" => HttpStatusCode.OK,
            "/api/me" => request.Headers.Authorization?.Parameter == "ote_good" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized,
            "/api/internal/shutdown" => request.Method == HttpMethod.Post ? HttpStatusCode.Accepted : HttpStatusCode.MethodNotAllowed,
            _ => HttpStatusCode.NotFound,
        });
        using var http = new HttpClient(handler);
        var client = new EmbeddedServerClient(http);
        var url = new Uri("http://127.0.0.1:41000/");

        (await client.IsReadyAsync(url, Ct)).ShouldBeTrue();
        (await client.AcceptsTokenAsync(url, "ote_good", Ct)).ShouldBeTrue();
        (await client.AcceptsTokenAsync(url, "ote_bad", Ct)).ShouldBeFalse();
        (await client.RequestShutdownAsync(url, "ote_good", Ct)).ShouldBeTrue();

        handler.Requests.ShouldBe([
            "GET http://127.0.0.1:41000/health/ready ",
            "GET http://127.0.0.1:41000/api/me Bearer",
            "GET http://127.0.0.1:41000/api/me Bearer",
            "POST http://127.0.0.1:41000/api/internal/shutdown Bearer",
        ]);
    }

    [Theory]
    [InlineData("""{"userId":"x","hasPassword":true}""", true)]
    [InlineData("""{"hasPassword":false}""", false)]
    [InlineData("""{"hasPassword":"yes"}""", null)]
    [InlineData("""[]""", null)]
    [InlineData("""not json""", null)]
    public async Task Client_reads_whether_the_owner_has_a_password(string body, bool? expected)
    {
        using var http = new HttpClient(new BodyHandler(body));
        (await new EmbeddedServerClient(http).OwnerHasPasswordAsync(new Uri("http://127.0.0.1:41000/"), "ote_good", Ct)).ShouldBe(expected);
    }

    [Fact]
    public async Task Client_has_no_password_answer_from_a_server_that_refuses_the_token()
    {
        using var http = new HttpClient(new RecordingHandler(_ => HttpStatusCode.Unauthorized));
        (await new EmbeddedServerClient(http).OwnerHasPasswordAsync(new Uri("http://127.0.0.1:41000/"), "ote_bad", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Client_answers_false_when_the_server_cannot_be_reached()
    {
        var port = new LoopbackPorts().Allocate();
        using var http = EmbeddedServerClient.CreateHttpClient();
        var client = new EmbeddedServerClient(http);
        var url = new Uri($"http://127.0.0.1:{port}/");

        (await client.IsReadyAsync(url, Ct)).ShouldBeFalse();
        (await client.RequestShutdownAsync(url, "ote_x", Ct)).ShouldBeFalse();
    }

    [Fact]
    public void Locator_looks_in_server_rid_next_to_the_app_first()
    {
        EmbeddedServerLocator.RuntimeId.ShouldMatch("^(linux|osx|win)-(x64|arm64|x86|arm|[a-z0-9]+)$");
        EmbeddedServerLocator.Candidates()[0].ShouldBe(
            Path.Combine(AppContext.BaseDirectory, "server", EmbeddedServerLocator.RuntimeId, EmbeddedServerLocator.ExecutableName));
    }

    [Fact]
    public async Task Launcher_starts_the_server_with_its_arguments_captures_output_and_kills_it()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The stand-in server is a shell script.");
            return;
        }
        var folder = Path.Combine(AppContext.BaseDirectory, "server", EmbeddedServerLocator.RuntimeId);
        var script = Path.Combine(folder, EmbeddedServerLocator.ExecutableName);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(script, "#!/bin/sh\necho \"args: $*\"\necho \"cwd: $(pwd)\"\necho oops >&2\nexec sleep 60\n", Ct);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var launcher = new ProcessServerLauncher(NullLogger<ProcessServerLauncher>.Instance);
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();

            using var process = launcher.Start(["--mode", "embedded", "--data-dir", "/tmp/with space"], lines.Enqueue);
            await EmbeddedServerFakes.Until(() => lines.Count >= 3, "three lines");

            lines.ShouldContain("args: --mode embedded --data-dir /tmp/with space");
            lines.ShouldContain($"cwd: {folder}");
            lines.ShouldContain("oops");
            process.Exited.IsCompleted.ShouldBeFalse();

            process.Kill();
            var code = await process.Exited.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            code.ShouldNotBe(0);
        }
        finally
        {
            Directory.Delete(Path.Combine(AppContext.BaseDirectory, "server"), recursive: true);
        }
    }

    [Fact]
    public void Launcher_attaches_only_to_running_otomo_server_processes()
    {
        var launcher = new ProcessServerLauncher(NullLogger<ProcessServerLauncher>.Instance);

        launcher.Attach(Environment.ProcessId).ShouldBeNull("this test process is no otomo-server");
        launcher.Attach(int.MaxValue).ShouldBeNull();
    }

    private sealed class BodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpStatusCode> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri} {request.Headers.Authorization?.Scheme}");
            return Task.FromResult(new HttpResponseMessage(answer(request)));
        }
    }
}
