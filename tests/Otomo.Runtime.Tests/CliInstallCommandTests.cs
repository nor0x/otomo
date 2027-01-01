using NSubstitute;
using Otomo.Core;
using Otomo.ExternalHarness;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>MI-05: the install command of CLIs installed by npm or uv (spec 33 §6.5, D93).</summary>
public sealed class CliInstallCommandTests
{
    private static ExternalCliAdapterBase Adapter(CliInstallManager manager, string package)
    {
        var adapter = Substitute.ForPartsOf<ExternalCliAdapterBase>();
        adapter.Kind.Returns(ExternalCliKind.Codex);
        adapter.Install.Returns(new CliInstallSpec(package, "tool", [], [], [], "~/.tool/skills") { Manager = manager });
        return adapter;
    }

    [Fact]
    public void Npm_stays_the_default()
    {
        new CliInstallSpec("@openai/codex", "codex", [], [], [], "~/.codex/skills").Manager.ShouldBe(CliInstallManager.Npm);
        new CliInstallSpec("@openai/codex", "codex", [], [], [], "~/.codex/skills").PackageIndex.ShouldBe(CliPackageIndex.Npm);
        new CodexAdapter().InstallCommand("0.177.4").ShouldContain("else npm install -g --no-audit --no-fund --prefix \"$HOME/.local\" @openai/codex@0.177.4; fi");
    }

    [Theory]
    [InlineData("2.1.0", "mistral-vibe==2.1.0")]
    [InlineData(null, "mistral-vibe;")]
    public void Without_the_helper_uv_installs_into_the_local_bin(string? version, string expected)
    {
        var command = Adapter(CliInstallManager.Uv, "mistral-vibe").InstallCommand(version);

        // The helper path is the same for every manager; the helper itself knows how each CLI is installed.
        command.ShouldStartWith("if command -v otomo-cli-account >/dev/null 2>&1; then OTOMO_CLI_ACCOUNTS_ROOT=\"$HOME/.local/lib/otomo-cli\" otomo-cli-account install codex ");
        command.ShouldContain($"else UV_TOOL_BIN_DIR=\"$HOME/.local/bin\" uv tool install --force --python {ExternalCliAdapterBase.UvPython} {expected.TrimEnd(';')}");
        command.ShouldNotContain("npm install");
    }
}
