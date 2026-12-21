using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Sandbox.Tests;
using Otomo.Server.CliAccounts;
using Otomo.Server.Sandboxes;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 28 CA-04 against the real engine: the account sandbox runs the base image's <c>otomo-cli-account</c> with
/// <c>tests/fixtures/fake-cli</c> installed as the account's CLIs. No vendor account or network call is involved.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerServerCollection.Name)]
public sealed class CliAccountDockerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory(Timeout = 300_000)]
    [InlineData(ExternalCliKind.ClaudeCode, "fake-claude.sh")]
    [InlineData(ExternalCliKind.Codex, "fake-codex.sh")]
    public async Task The_helper_signs_in_reads_limits_and_signs_out_without_returning_the_credential(ExternalCliKind cli, string script)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var image = await DockerTestEngine.RequireBaseImageAsync();
        var network = "otomo-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        await using var app = new OtomoAppFactory(new Dictionary<string, string?>
        {
            ["Otomo:Sandbox:Provider"] = "Docker",
            ["Otomo:Sandbox:BaseImage"] = image,
            ["Otomo:Sandbox:SharedNetwork"] = network,
        })
        { UseSystemClock = true };
        await app.AuthenticatedClientAsync();
        var (_, sandboxId) = await CliAccountSandboxTests.AddAccountAsync(app, cli);
        var helper = app.Services.GetRequiredService<CliAccountHelper>();
        var manager = app.Services.GetRequiredService<SandboxManager>();
        var timeout = TimeSpan.FromMinutes(2);
        try
        {
            var session = await helper.SessionAsync(sandboxId, Ct);
            var binary = cli == ExternalCliKind.Codex ? "codex" : "claude";
            var bytes = await File.ReadAllBytesAsync(Path.Combine(RepoPaths.Root, "tests", "fixtures", "fake-cli", script), Ct);
            // What `install` leaves in the account volume: the CLI under <account>/cli/bin.
            await session.WriteFileAsync($"{CliAccountPaths.Mount(cli)}/cli/bin/{binary}", new MemoryStream(bytes), "0755", Ct);

            var status = await helper.RunAsync(sandboxId, cli, "status", null, timeout, Ct);
            status.GetProperty("installed").GetBoolean().ShouldBeTrue();
            status.GetProperty("signedIn").GetBoolean().ShouldBeFalse();

            var login = await helper.RunAsync(sandboxId, cli, "login", null, timeout, Ct);
            login.GetProperty("signedIn").GetBoolean().ShouldBeTrue();
            login.GetRawText().ShouldNotContain("sk-ant-oat");

            var limits = await helper.RunAsync(sandboxId, cli, "limits", null, timeout, Ct);
            limits.GetRawText().ShouldNotContain("sk-ant-oat");
            if (cli == ExternalCliKind.ClaudeCode)
            {
                // The fake answers /usage only with CLAUDE_CODE_OAUTH_TOKEN set: the helper passed the stored token.
                limits.GetProperty("usage").GetString()!.ShouldContain("21% used");
                var token = await session.ExecAsync(new() { Command = $"stat -c %a {CliAccountPaths.ClaudeToken}" }, Ct);
                token.Stdout.Trim().ShouldBe("600");
            }
            else
            {
                limits.GetProperty("plan").GetString().ShouldBe("plus");
                limits.GetProperty("rateLimits").GetProperty("secondary").GetProperty("windowDurationMins").GetInt32().ShouldBe(10080);
            }

            (await helper.RunAsync(sandboxId, cli, "logout", null, timeout, Ct)).GetProperty("signedIn").GetBoolean().ShouldBeFalse();
            (await helper.RunAsync(sandboxId, cli, "status", null, timeout, Ct)).GetProperty("signedIn").GetBoolean().ShouldBeFalse();
            var limitsError = await Should.ThrowAsync<OtomoException>(() => helper.RunAsync(sandboxId, cli, "limits", null, timeout, Ct));
            limitsError.ErrorCode.ShouldBe("not_signed_in");
        }
        finally
        {
            await manager.DeleteDataAsync(sandboxId, CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }
}
