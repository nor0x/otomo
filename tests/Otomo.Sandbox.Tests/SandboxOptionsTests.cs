using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>Spec 22 DP-04 (§5.4, D36): the default sandbox image follows the server build.</summary>
public sealed class SandboxOptionsTests
{
    [Theory]
    // Builds without a published repository (dev, tests): the image dev.sh builds.
    [InlineData(null, null, "0.1.0+abc", "otomo-sandbox-full:dev")]
    [InlineData("", "edge", "0.1.0", "otomo-sandbox-full:dev")]
    // Releases: the server's own version, without build metadata.
    [InlineData("ghcr.io/nor0x", "", "1.2.3+0123456789abcdef", "ghcr.io/nor0x/otomo-sandbox-full:1.2.3")]
    [InlineData("ghcr.io/nor0x/", null, "1.2.3-rc.1", "ghcr.io/nor0x/otomo-sandbox-full:1.2.3-rc.1")]
    // Main builds: the edge channel.
    [InlineData("ghcr.io/nor0x", "edge", "0.1.0+abc", "ghcr.io/nor0x/otomo-sandbox-full:edge")]
    // No version at all: fall back rather than produce an invalid reference.
    [InlineData("ghcr.io/nor0x", null, null, "otomo-sandbox-full:dev")]
    public void The_default_base_image_follows_the_build(string? repository, string? tag, string? version, string expected) =>
        SandboxOptions.ResolveDefaultBaseImage(repository, tag, version).ShouldBe(expected);

    [Fact]
    public void Test_builds_default_to_the_dev_image() =>
        new SandboxOptions().BaseImage.ShouldBe(SandboxOptions.DevBaseImage);
}
