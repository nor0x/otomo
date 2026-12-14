using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using Otomo.Sandbox.Contracts;
using Otomo.TestKit;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// Runs the real sandboxd as a local process with a temporary home folder (spec 09 §10): no container, the current user
/// plays <c>agent</c>. Disposing stops it, its tmux server and deletes the home folder.
/// </summary>
public sealed class SandboxdProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringWriterLog _log;

    private SandboxdProcess(Process process, StringWriterLog log, string home, int port, int? bridgePort, string token)
    {
        _process = process;
        _log = log;
        Home = home;
        Port = port;
        BridgePort = bridgePort;
        Token = token;
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        Client = new HttpClient { BaseAddress = BaseUri, Timeout = TimeSpan.FromSeconds(60) };
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public string Home { get; }
    public string Workspace => Path.Combine(Home, "workspace");
    public int Port { get; }
    public int? BridgePort { get; }
    public string Token { get; }
    public Uri BaseUri { get; }

    /// <summary>An HTTP client with the bearer token.</summary>
    public HttpClient Client { get; }

    public string Log => _log.ToString();

    /// <summary>The sandboxd built next to the tests (same configuration).</summary>
    public static string DaemonPath
    {
        get
        {
            var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ? "Release" : "Debug";
            var path = Path.Combine(RepoPaths.Root, "src", "Otomo.Sandboxd", "bin", configuration, "net11.0", "otomo-sandboxd.dll");
            return File.Exists(path) ? path : throw new FileNotFoundException("Build Otomo.Sandboxd first.", path);
        }
    }

    public static async Task<SandboxdProcess> StartAsync(string[]? capabilities = null, bool bridge = false, CancellationToken ct = default) =>
        await StartAsync(capabilities, bridge, env: null, ct);

    /// <summary>Starts sandboxd with extra environment variables (e.g. where the browser service lives).</summary>
    public static async Task<SandboxdProcess> StartAsync(string[]? capabilities, bool bridge, IReadOnlyDictionary<string, string>? env, CancellationToken ct = default)
    {
        // sandboxd is a Linux daemon (setsid, tmux, /proc); the Windows and macOS CI legs skip these tests.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "sandboxd runs on Linux only.");
        // Short paths: the tmux socket lives in the home folder and Unix socket paths are limited to ~100 bytes.
        var root = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        var home = Path.Combine(root, "otomo-sbd-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
        Directory.CreateDirectory(home);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var tokenFile = Path.Combine(home, ".token");
        await File.WriteAllTextAsync(tokenFile, token, ct);
        var port = FreePort();
        int? bridgePort = bridge ? FreePort() : null;

        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[]
        {
            DaemonPath, "--listen", $"127.0.0.1:{port}", "--bridge-listen", bridgePort is { } b ? $"127.0.0.1:{b}" : "none",
            "--token-file", tokenFile, "--home", home, "--capabilities", string.Join(',', capabilities ?? ["shell"]),
        })
        {
            info.ArgumentList.Add(arg);
        }
        info.Environment.Remove("TMUX");
        foreach (var (key, value) in env ?? new Dictionary<string, string>())
        {
            info.Environment[key] = value;
        }
        if (bridgePort is { } bp)
        {
            info.Environment["OTOMO_BRIDGE_URL"] = $"http://127.0.0.1:{bp}"; // as the provider sets it in containers
        }
        var process = Process.Start(info) ?? throw new InvalidOperationException("sandboxd did not start.");
        var log = new StringWriterLog();
        process.OutputDataReceived += (_, e) => log.Add(e.Data);
        process.ErrorDataReceived += (_, e) => log.Add(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var daemon = new SandboxdProcess(process, log, home, port, bridgePort, token);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var health = await daemon.Client.GetAsync("v1/health", ct);
                if (health.IsSuccessStatusCode)
                {
                    return daemon;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            if (process.HasExited || deadline.Elapsed > TimeSpan.FromSeconds(20))
            {
                var output = log.ToString();
                await daemon.DisposeAsync();
                throw new InvalidOperationException("sandboxd did not become healthy:\n" + output);
            }
            await Task.Delay(100, ct);
        }
    }

    public async Task<ExecResult> ExecAsync(string command, int? timeoutSeconds = null, CancellationToken ct = default)
    {
        var response = await Client.PostAsJsonAsync("v1/exec", new ExecRequest { Command = command, TimeoutSeconds = timeoutSeconds }, SandboxdJsonContext.Default.ExecRequest, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.ExecResult, ct))!;
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
        // The tmux server is a daemon of its own.
        var socket = Path.Combine(Home, ".otomo", "tmux.sock");
        if (File.Exists(socket))
        {
            using var kill = Process.Start(new ProcessStartInfo("tmux", ["-S", socket, "kill-server"]) { RedirectStandardError = true, UseShellExecute = false });
            if (kill is not null)
            {
                await kill.WaitForExitAsync();
            }
        }
        try
        {
            Directory.Delete(Home, recursive: true);
        }
        catch (IOException)
        {
            // Something still writes there; the temp folder is cleaned eventually.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    private sealed class StringWriterLog
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public void Add(string? line)
        {
            if (line is not null)
            {
                _lines.Enqueue(line);
            }
        }

        public override string ToString() => string.Join('\n', _lines);
    }
}
