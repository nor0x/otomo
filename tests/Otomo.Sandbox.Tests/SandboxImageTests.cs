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

        public static async Task<ImageContainer> StartAsync(string image, CancellationToken ct)
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var tokenDir = Path.Combine(Path.GetTempPath(), "otomo-img-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
            Directory.CreateDirectory(tokenDir);
            var tokenFile = Path.Combine(tokenDir, "token");
            await File.WriteAllTextAsync(tokenFile, token, ct);
            // The test runner's uid may differ from agent's (1000); the token is a throwaway.
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var id = await DockerTestEngine.RunAsync(["run", "-d", "--rm", "--label", "io.otomo.test=true", "-p", "127.0.0.1::7000",
                "-v", $"{tokenFile}:/run/otomo/token:ro", image], ct);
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
                      "python3 -c 'import docx, openpyxl, pptx, reportlab, matplotlib, pandas'; sudo -n true && echo sudo-ok; echo $OTOMO_BRIDGE_URL",
            TimeoutSeconds = 60,
        }, Ct);
        result.Stderr.ShouldBeEmpty();
        result.Stdout.ShouldBe("agent\n/home/agent/workspace\nsudo-ok\nhttp://127.0.0.1:7001\n");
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
    public void Image_labels_match_the_capabilities_sandboxd_reports()
    {
        foreach (var (file, caps) in new[] { ("base", "shell,office-gen"), ("full", "shell,office-gen,office-convert,browser,desktop") })
        {
            var dockerfile = File.ReadAllText(Path.Combine(TestKit.RepoPaths.Root, "sandbox", "images", file, "Dockerfile"));
            dockerfile.ShouldContain($"OTOMO_CAPABILITIES={caps}");
            dockerfile.ShouldContain($"io.otomo.capabilities={caps}");
        }
    }
}
