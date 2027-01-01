using System.Globalization;
using System.Security.Cryptography;
using Otomo.Core;
using Otomo.Sandbox.Contracts;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-06: the sandbox images answer <c>/v1/health</c> with their capabilities and ship the documented tools.</summary>
[Trait("Category", "Docker")]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxImageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A container of an image with a test token (mounted read-only), sandboxd on a loopback host port.</summary>
    private sealed class ImageContainer : IAsyncDisposable
    {
        private readonly string _tokenDir;

        private ImageContainer(string id, string tokenDir, SandboxdClient client, Uri baseUri, string token)
        {
            Id = id;
            _tokenDir = tokenDir;
            Client = client;
            BaseUri = baseUri;
            Token = token;
        }

        public string Id { get; }
        public SandboxdClient Client { get; }
        public Uri BaseUri { get; }
        public string Token { get; }

        public static async Task<ImageContainer> StartAsync(string image, CancellationToken ct, params string[] dockerArgs)
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var tokenDir = Path.Combine(Path.GetTempPath(), "otomo-img-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
            Directory.CreateDirectory(tokenDir);
            var tokenFile = Path.Combine(tokenDir, "token");
            await File.WriteAllTextAsync(tokenFile, token, ct);
            // The test runner's uid may differ from agent's (1000); the token is a throwaway.
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var id = await DockerTestEngine.RunAsync(["run", "-d", "--rm", "--label", "io.otomo.test=true", "-p", "127.0.0.1::7000",
                "-v", $"{tokenFile}:/run/otomo/token:ro", .. dockerArgs, image], ct);
            var port = (await DockerTestEngine.RunAsync(["port", id, "7000/tcp"], ct)).Split('\n')[0].Split(':')[^1];
            var baseUri = new Uri($"http://127.0.0.1:{int.Parse(port, CultureInfo.InvariantCulture)}/");
            var container = new ImageContainer(id, tokenDir, new SandboxdClient(Guid.CreateVersion7(), baseUri, token), baseUri, token);
            for (var i = 0; ; i++)
            {
                try
                {
                    await container.Client.HealthAsync(ct);
                    return container;
                }
                catch (OtomoException) when (i < 100)
                {
                    await Task.Delay(200, ct);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DockerTestEngine.TryRunAsync(["rm", "-f", Id], TimeSpan.FromSeconds(30), CancellationToken.None);
            Directory.Delete(_tokenDir, recursive: true);
        }
    }

    [Fact]
    public async Task Base_image_answers_health_and_runs_as_agent_with_its_tools()
    {
        var image = await DockerTestEngine.RequireBaseImageAsync();
        (await DockerTestEngine.RunAsync(["image", "inspect", "--format", "{{index .Config.Labels \"io.otomo.capabilities\"}}", image], Ct)).ShouldBe("shell,office-gen");

        await using var container = await ImageContainer.StartAsync(image, Ct);
        (await container.Client.HealthAsync(Ct)).Capabilities.ShouldBe(["shell", "office-gen"]);

        var result = await container.Client.ExecAsync(new ExecRequest
        {
            Command = "whoami; pwd; for t in git rg fd jq tmux vim python3 uv node npm tini otomo; do command -v $t >/dev/null || echo missing:$t; done; " +
                      "python3 -c 'import docx, openpyxl, pptx, reportlab, matplotlib, pandas'; sudo -n true && echo sudo-ok; echo $OTOMO_BRIDGE_URL; " +
                      // uv installs CLIs published on PyPI (spec 33 §6.5): the pinned version, and the Vibe account mount point.
                      "uv --version | cut -d' ' -f1-2; test -d /otomo/accounts/vibe -a -O /otomo/accounts/vibe && echo vibe-mount",
            TimeoutSeconds = 60,
        }, Ct);
        result.Stderr.ShouldBeEmpty();
        result.Stdout.ShouldBe("agent\n/home/agent/workspace\nsudo-ok\nhttp://127.0.0.1:7001\nuv 0.14.0\nvibe-mount\n");
    }

    [Fact]
    public async Task Vim_works_through_the_terminal_in_the_base_image()
    {
        var image = await DockerTestEngine.RequireBaseImageAsync();
        await using var container = await ImageContainer.StartAsync(image, Ct);
        var ws = new UriBuilder(container.BaseUri) { Scheme = "ws", Path = "v1/pty/editor", Query = "cols=100&rows=30" }.Uri;
        await TerminalTestClient.RunVimScenarioAsync(ws, container.Token, "notes.txt", Ct);
        var file = await container.Client.ReadFileAsync("notes.txt", 0, null, Ct);
        System.Text.Encoding.UTF8.GetString(file.Data).ShouldBe("hello from vim\n");
    }

    [Fact]
    public async Task Full_image_answers_health_with_browser_capabilities()
    {
        await DockerTestEngine.RequireAsync();
        // The full image is large (Chromium, LibreOffice): it is not built by tests; ./scripts/dev.sh builds it.
        Assert.SkipUnless(await DockerTestEngine.ImageExistsAsync(DockerTestEngine.FullImage),
            $"{DockerTestEngine.FullImage} is not built (./scripts/dev.sh builds it).");
        await using var container = await ImageContainer.StartAsync(DockerTestEngine.FullImage, Ct);
        (await container.Client.HealthAsync(Ct)).Capabilities.ShouldBe(["shell", "office-gen", "office-convert", "browser", "desktop"]);
        var result = await container.Client.ExecAsync(new ExecRequest { Command = "command -v chromium soffice Xvfb openbox >/dev/null && echo ok", TimeoutSeconds = 60 }, Ct);
        result.Stdout.ShouldBe("ok\n");
    }

    [Fact]
    public async Task Full_image_runs_the_browser_headful_and_headless_without_a_debugging_port()
    {
        await DockerTestEngine.RequireAsync();
        Assert.SkipUnless(await DockerTestEngine.ImageExistsAsync(DockerTestEngine.FullImage),
            $"{DockerTestEngine.FullImage} is not built (./scripts/dev.sh builds it).");
        await using var container = await ImageContainer.StartAsync(DockerTestEngine.FullImage, Ct);
        var tools = await container.Client.ExecAsync(new ExecRequest { Command = "command -v xdotool ffmpeg node >/dev/null && ls /opt/otomo/browser", TimeoutSeconds = 30 }, Ct);
        tools.Stdout.ShouldBe("browser.mjs\npackage.json\nserver.mjs\n");
        await using (var page = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<title>Hello</title><h1>Hello from the sandbox</h1><a href=\"#x\">More</a>")))
        {
            await container.Client.WriteFileAsync("page.html", page, null, Ct);
        }
        const string url = "file:///home/agent/workspace/page.html";
        var browser = container.Client.Browser;

        (await browser.StartAsync(BrowserModes.Headful, Ct)).Status.ShouldBe("started");
        (await browser.NavigateAsync(new BrowserNavigateRequest { Url = url }, Ct)).Title.ShouldBe("Hello");
        (await browser.SnapshotAsync(new BrowserSnapshotRequest(), Ct)).Snapshot.ShouldContain("heading \"Hello from the sandbox\"");
        var png = await browser.ScreenshotAsync(new BrowserScreenshotRequest(), Ct);
        png.AsSpan(1, 3).ToArray().ShouldBe("PNG"u8.ToArray());
        (await browser.StateAsync(Ct)).Mode.ShouldBe(BrowserModes.Headful);

        // Security (spec 10 §7): DevTools runs over a pipe, the service on a Unix socket and Xvfb without TCP, so the
        // only TCP listeners are sandboxd's own (7000, and the host bridge on 7001).
        var check = await container.Client.ExecAsync(new ExecRequest
        {
            Command = "python3 - <<'EOF'\n" +
                      "import glob\n" +
                      "ports = set()\n" +
                      "for f in ('/proc/net/tcp', '/proc/net/tcp6'):\n" +
                      "    for line in open(f).read().splitlines()[1:]:\n" +
                      "        cols = line.split()\n" +
                      "        if cols[3] == '0A': ports.add(int(cols[1].split(':')[1], 16))\n" +
                      "print('ports', sorted(ports))\n" +
                      "flags = set()\n" +
                      "for c in glob.glob('/proc/[0-9]*/cmdline'):\n" +
                      "    try: args = open(c, 'rb').read().replace(b'\\0', b' ').decode()\n" +
                      "    except OSError: continue\n" +
                      "    for a in args.split():\n" +
                      "        if a.startswith('--remote-debugging'): flags.add(a.split('=')[0])\n" +
                      "print('flags', sorted(flags))\n" +
                      "EOF\n" +
                      "stat -c %a /home/agent/.otomo/browser/browser.sock",
            TimeoutSeconds = 30,
        }, Ct);
        check.Stderr.ShouldBeEmpty();
        var lines = check.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBeOneOf("ports [7000]", "ports [7000, 7001]");
        lines[1].ShouldBe("flags ['--remote-debugging-pipe']");
        lines[2].ShouldBe("600");

        // Another mode restarts the browser; the profile stays.
        (await browser.StartAsync(BrowserModes.Headless, Ct)).Status.ShouldBe("started");
        (await browser.NavigateAsync(new BrowserNavigateRequest { Url = url }, Ct)).Title.ShouldBe("Hello");
        (await browser.StateAsync(Ct)).Mode.ShouldBe(BrowserModes.Headless);
        (await container.Client.ExecAsync(new ExecRequest { Command = "test -d /home/agent/.otomo/browser/profile && echo profile", TimeoutSeconds = 10 }, Ct))
            .Stdout.ShouldBe("profile\n");

        await browser.StopAsync(Ct);
        (await browser.StateAsync(Ct)).Running.ShouldBeFalse();

        // "Reset browser profile" (BR-07) deletes the profile through the file API; the next start makes an empty one.
        (await container.Client.ExecAsync(new ExecRequest { Command = "ls /home/agent/.otomo/browser/profile | grep -c . ; ls -A /home/agent/.otomo/browser | sort | tr '\\n' ' '", TimeoutSeconds = 10 }, Ct))
            .Stdout.ShouldNotStartWith("0");
        await container.Client.DeleteFileAsync(BrowserApi.ProfilePath, recursive: true, Ct);
        (await container.Client.ExecAsync(new ExecRequest { Command = "test -e /home/agent/.otomo/browser/profile || echo gone; test -d /home/agent/.otomo/browser && echo kept", TimeoutSeconds = 10 }, Ct))
            .Stdout.ShouldBe("gone\nkept\n");
        (await browser.StartAsync(BrowserModes.Headless, Ct)).Status.ShouldBe("started");
        (await container.Client.ExecAsync(new ExecRequest { Command = "test -d /home/agent/.otomo/browser/profile && echo profile", TimeoutSeconds = 10 }, Ct))
            .Stdout.ShouldBe("profile\n");
        await browser.StopAsync(Ct);
    }

    /// <summary>
    /// BR-05: the real screen capture (ffmpeg x11grab, MJPEG) and input (xdotool) in the full image, limited to 2 CPUs as
    /// the spec's acceptance asks: an animated page streams at ≥ 5 fps, and a click, text and a key typed through the
    /// stream reach the page. Prints the measured frame rate and CPU use (recorded in spec 10 §9.1).
    /// </summary>
    [Fact]
    public async Task Full_image_streams_the_screen_at_5_fps_or_more_on_2_cpus_and_injects_input()
    {
        await DockerTestEngine.RequireAsync();
        Assert.SkipUnless(await DockerTestEngine.ImageExistsAsync(DockerTestEngine.FullImage),
            $"{DockerTestEngine.FullImage} is not built (./scripts/dev.sh builds it).");
        await using var container = await ImageContainer.StartAsync(DockerTestEngine.FullImage, Ct, "--cpus=2");
        const string page = """
            <!doctype html><title>Screen</title>
            <style>body{margin:0;font:20px sans-serif} #box{position:absolute;top:300px;width:160px;height:160px;background:linear-gradient(45deg,#e33,#33e)}</style>
            <button id="go" style="position:absolute;left:40px;top:40px;width:240px;height:80px" onclick="document.title='clicked'">Go</button>
            <input id="field" style="position:absolute;left:40px;top:160px;width:300px;height:40px" onkeydown="if(event.key==='Enter')document.title='entered'">
            <div id="box"></div>
            <script>let x=0;(function f(){x=(x+6)%1000;box.style.left=x+'px';requestAnimationFrame(f)})()</script>
            """;
        await using (var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(page)))
        {
            await container.Client.WriteFileAsync("screen.html", content, null, Ct);
        }
        var browser = container.Client.Browser;
        await browser.StartAsync(BrowserModes.Headful, Ct);
        await browser.NavigateAsync(new BrowserNavigateRequest { Url = "file:///home/agent/workspace/screen.html" }, Ct);
        await Task.Delay(1000, Ct);

        // Spec 26 HD-04: a single snapshot of the display, scaled down.
        var snapshot = await browser.ScreenSnapshotAsync(640, Ct);
        snapshot[..2].ShouldBe(new byte[] { 0xFF, 0xD8 });
        JpegWidth(snapshot).ShouldBe(640);

        using var screen = await browser.ConnectScreenAsync(Ct);
        var frames = 0;
        var buffer = new byte[1024 * 1024];
        async Task<int> CpuMicrosAsync()
        {
            var stat = await container.Client.ExecAsync(new ExecRequest { Command = "grep usage_usec /sys/fs/cgroup/cpu.stat | cut -d' ' -f2", TimeoutSeconds = 10 }, Ct);
            return (int)(long.Parse(stat.Stdout.Trim(), CultureInfo.InvariantCulture) / 1000);
        }
        async Task<double> FfmpegSecondsAsync()
        {
            var stat = await container.Client.ExecAsync(new ExecRequest { Command = "awk '{print $14+$15}' /proc/$(pgrep -xo ffmpeg)/stat", TimeoutSeconds = 10 }, Ct);
            return double.Parse(stat.Stdout.Trim(), CultureInfo.InvariantCulture) / 100;
        }
        // The first frame comes at once (the capture starts with the stream).
        var first = await screen.ReceiveAsync(buffer.AsMemory(), Ct);
        first.MessageType.ShouldBe(System.Net.WebSockets.WebSocketMessageType.Binary);
        buffer[0].ShouldBe(BrowserApi.JpegFrame);
        (buffer[1], buffer[2]).ShouldBe(((byte)0xFF, (byte)0xD8));

        var cpu0 = await CpuMicrosAsync();
        var ffmpeg0 = await FfmpegSecondsAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            var result = await screen.ReceiveAsync(buffer.AsMemory(), Ct);
            if (result.EndOfMessage)
            {
                frames++;
            }
        }
        var seconds = watch.Elapsed.TotalSeconds;
        var cpu = (await CpuMicrosAsync() - cpu0) / 1000.0 / seconds * 100;
        var ffmpeg = (await FfmpegSecondsAsync() - ffmpeg0) / seconds * 100;
        var fps = frames / seconds;
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"screen: {fps:F1} fps over {seconds:F1} s at --cpus=2; container CPU {cpu:F0}% of one core (ffmpeg {ffmpeg:F0}%)"));
        fps.ShouldBeGreaterThanOrEqualTo(5);

        // Input through the stream; frames keep coming meanwhile.
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reader = Task.Run(async () =>
        {
            var sink = new byte[1024 * 1024];
            try
            {
                while (true)
                {
                    await screen.ReceiveAsync(sink.AsMemory(), drain.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, Ct);
        var where = await browser.EvaluateAsync(new BrowserEvaluateRequest
        {
            Expression = "(() => { const top = window.screenY + window.outerHeight - window.innerHeight, left = window.screenX + (window.outerWidth - window.innerWidth) / 2;" +
                         " const at = id => { const r = document.getElementById(id).getBoundingClientRect(); return [Math.round(left + r.left + r.width / 2), Math.round(top + r.top + r.height / 2)]; };" +
                         " return { go: at('go'), field: at('field') }; })()",
        }, Ct);
        using var positions = System.Text.Json.JsonDocument.Parse(where.Result!);
        int[] At(string name) => [.. positions.RootElement.GetProperty(name).EnumerateArray().Select(e => e.GetInt32())];
        async Task SendAsync(string json) =>
            await screen.SendAsync(System.Text.Encoding.UTF8.GetBytes(json), System.Net.WebSockets.WebSocketMessageType.Text, true, Ct);
        async Task<string> TitleAsync(string expected)
        {
            for (var i = 0; i < 50; i++)
            {
                var title = (await browser.EvaluateAsync(new BrowserEvaluateRequest { Expression = "document.title + '|' + document.getElementById('field').value" }, Ct)).Result!;
                if (title.Contains(expected, StringComparison.Ordinal))
                {
                    return title;
                }
                await Task.Delay(100, Ct);
            }
            return "timed out waiting for " + expected;
        }

        var go = At("go");
        await SendAsync($$"""{"type":"mouse","x":{{go[0]}},"y":{{go[1]}},"action":"move"}""");
        await SendAsync($$"""{"type":"mouse","x":{{go[0]}},"y":{{go[1]}},"button":0,"action":"down"}""");
        await SendAsync($$"""{"type":"mouse","x":{{go[0]}},"y":{{go[1]}},"button":0,"action":"up"}""");
        (await TitleAsync("clicked|")).ShouldBe("\"clicked|\"");

        var field = At("field");
        await SendAsync($$"""{"type":"mouse","x":{{field[0]}},"y":{{field[1]}},"button":0,"action":"down"}""");
        await SendAsync($$"""{"type":"mouse","x":{{field[0]}},"y":{{field[1]}},"button":0,"action":"up"}""");
        await SendAsync("""{"type":"text","text":"otomo live"}""");
        await SendAsync("""{"type":"key","key":"Enter","action":"down"}""");
        await SendAsync("""{"type":"key","key":"Enter","action":"up"}""");
        (await TitleAsync("entered|otomo live")).ShouldBe("\"entered|otomo live\"");

        await drain.CancelAsync();
        await reader;
    }

    [Fact]
    public void Image_labels_match_the_capabilities_sandboxd_reports()
    {
        foreach (var (file, caps) in new[] { ("base", "shell,office-gen"), ("full", "shell,office-gen,office-convert,browser,desktop") })
        {
            var dockerfile = File.ReadAllText(Path.Combine(TestKit.RepoPaths.Root, "sandbox", "images", file, "Dockerfile"));
            dockerfile.ShouldContain($"OTOMO_CAPABILITIES={caps}");
            dockerfile.ShouldContain($"io.otomo.capabilities={caps}");
        }
    }

    /// <summary>The width in a JPEG's start-of-frame marker.</summary>
    private static int JpegWidth(byte[] jpeg)
    {
        for (var i = 2; i + 8 < jpeg.Length;)
        {
            if (jpeg[i] != 0xFF)
            {
                i++;
                continue;
            }
            var marker = jpeg[i + 1];
            var length = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (marker is >= 0xC0 and <= 0xC3)
            {
                return (jpeg[i + 7] << 8) | jpeg[i + 8];
            }
            i += 2 + length;
        }
        return -1;
    }
}
