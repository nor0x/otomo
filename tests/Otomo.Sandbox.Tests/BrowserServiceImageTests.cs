using Otomo.TestKit;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// BR-01: the browser service's node tests (<c>sandbox/browser/test/</c>) inside the full image, with its Chromium, Node and
/// globally installed Playwright. The same tests run on the host with the web package's Playwright in <c>npm --prefix web test</c>.
/// </summary>
[Trait("Category", "Docker")]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BrowserServiceImageTests
{
    [Fact]
    public async Task Node_tests_pass_in_the_full_image()
    {
        await DockerTestEngine.RequireAsync();
        Assert.SkipUnless(await DockerTestEngine.ImageExistsAsync(DockerTestEngine.FullImage),
            $"{DockerTestEngine.FullImage} is not built (./scripts/dev.sh builds it).");
        var browser = Path.Combine(RepoPaths.Root, "sandbox", "browser");
        var fixtures = Path.Combine(RepoPaths.Root, "tests", "fixtures", "web");
        var (exit, stdout, stderr) = await DockerTestEngine.TryRunAsync(
            ["run", "--rm", "--label", "io.otomo.test=true", "--entrypoint", "bash",
                "-v", $"{browser}:/src/browser:ro", "-v", $"{fixtures}:/fixtures:ro", "-e", "OTOMO_WEB_FIXTURES=/fixtures", "-e", "NODE_PATH=/usr/local/lib/node_modules",
                DockerTestEngine.FullImage, "-lc", "cd /tmp && node --test --test-concurrency=1 /src/browser/test/browser.test.mjs"],
            TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
        exit.ShouldBe(0, stdout + stderr);
        stdout.ShouldContain("# fail 0");
    }
}
