using System.Text;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.ExternalHarness;
using Otomo.Sandbox.Contracts;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>EH-02: status checks (version, credential existence) and the install action, with the fake sandbox.</summary>
public sealed class ExternalCliStatusTests
{
    private static (ExternalCliStatusService Service, FakeSandboxManager Sandboxes, Agent Agent) Setup(ExternalCliConfig cli)
    {
        var store = new FakeRuntimeStore();
        var agent = new Agent { Name = "Cli", Slug = "cli", HarnessKind = HarnessKind.ExternalCli };
        var version = new AgentVersion
        {
            AgentId = agent.Id,
            Number = 1,
            Config = new AgentConfig { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli, ExternalCli = cli }, Sandbox = new SandboxSettings { Enabled = true } },
        };
        agent.CurrentVersionId = version.Id;
        store.Agents[agent.Id] = agent;
        store.Versions[version.Id] = version;
        var sandboxes = new FakeSandboxManager();
        var adapters = new ExternalCliAdapters([new ClaudeCodeAdapter(), new CodexAdapter()]);
        return (new ExternalCliStatusService(sandboxes, store, adapters, new ExternalCliStatusCache(), TimeProvider.System), sandboxes, agent);
    }

    [Theory]
    [InlineData(ExternalCliKind.ClaudeCode, "claude", "/home/agent/.claude/.credentials.json", "2.1.346 (Claude Code)", "2.1.346")]
    [InlineData(ExternalCliKind.Codex, "codex", "/home/agent/.codex/auth.json", "codex-cli 0.177.4", "0.177.4")]
    public async Task A_missing_credential_file_means_not_signed_in_and_an_existing_one_signed_in_without_reading_it(
        ExternalCliKind kind, string binary, string credentials, string versionOutput, string version)
    {
        var (service, sandboxes, agent) = Setup(new ExternalCliConfig { Cli = kind });
        var session = sandboxes.For(agent.Id);
        session.OnExec(r => r.Command.Contains($"command -v {binary}", StringComparison.Ordinal) ? new ExecResult(127, "", "", 1, false, false) : null);

        var missing = await service.CheckAsync(agent.Id, TestContext.Current.CancellationToken);
        missing.Installed.ShouldBeFalse();
        missing.Version.ShouldBeNull();
        missing.SignedIn.ShouldBeFalse();
        missing.Ready.ShouldBeFalse();

        var installed = Setup(new ExternalCliConfig { Cli = kind });
        var signedIn = installed.Sandboxes.For(installed.Agent.Id);
        signedIn.OnExec($"command -v {binary}", versionOutput + "\n");
        await CheckSignedOutThenIn(installed.Service, installed.Agent, signedIn, credentials, version);
    }

    private static async Task CheckSignedOutThenIn(ExternalCliStatusService service, Agent agent, Otomo.Sandbox.Fake.FakeSandboxSession session, string credentials, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await service.CheckAsync(agent.Id, ct);
        before.Installed.ShouldBeTrue();
        before.Version.ShouldBe(version);
        before.SignedIn.ShouldBeFalse();
        before.Ready.ShouldBeFalse();

        session.AddFile(credentials, "{\"secret\":\"subscription-token-value\"}", "0600");
        var after = await service.CheckAsync(agent.Id, ct);
        after.SignedIn.ShouldBeTrue();
        after.Ready.ShouldBeTrue();
        service.Last(agent.Id).ShouldBe(after);

        // The credential's content is never requested: no read, no download, and no command names the file.
        session.FileReads.ShouldBeEmpty();
        session.ExecCalls.ShouldAllBe(e => !e.Command.Contains(".credentials", StringComparison.Ordinal) && !e.Command.Contains("auth.json", StringComparison.Ordinal));
        session.ProcessCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Api_key_agents_are_ready_once_installed()
    {
        var (service, sandboxes, agent) = Setup(new ExternalCliConfig { Cli = ExternalCliKind.ClaudeCode, Auth = ExternalCliAuth.ApiKey, ApiKeySecretId = Guid.CreateVersion7() });
        sandboxes.For(agent.Id).OnExec("command -v claude", "2.1.346 (Claude Code)\n");

        var status = await service.CheckAsync(agent.Id, TestContext.Current.CancellationToken);

        status.SignedIn.ShouldBeFalse();
        status.Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task Install_runs_npm_into_the_volume_as_a_named_process_and_only_its_output_can_be_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, sandboxes, agent) = Setup(new ExternalCliConfig { Cli = ExternalCliKind.ClaudeCode, CliVersion = "2.1.346" });
        var session = sandboxes.For(agent.Id);

        var process = await service.InstallAsync(agent.Id, ct);
        var spec = session.ProcessCalls.ShouldHaveSingleItem();
        spec.Name.ShouldBe(ExternalCliAdapterBase.InstallProcessName);
        spec.Shell.ShouldBeTrue();
        // ~/.npm is given back to the agent user first: older images left it root-owned (npm then fails with EACCES).
        spec.Command.ShouldBe("{ " + ExternalCliAdapterBase.RepairNpmCacheCommand
            + "; npm install -g --no-audit --no-fund --prefix \"$HOME/.local\" @anthropic-ai/claude-code@2.1.346; } 2>&1");
        ExternalCliAdapterBase.RepairNpmCacheCommand.ShouldContain("sudo -n chown -R");
        // A second click while it runs returns the same process.
        (await service.InstallAsync(agent.Id, ct)).ProcessId.ShouldBe(process.ProcessId);
        session.ProcessCalls.Count.ShouldBe(1);

        session.AppendProcessOutput(process.ProcessId, "added 3 packages ✓\n");
        var first = await service.ReadInstallOutputAsync(agent.Id, process.ProcessId, 0, ct);
        first.Text.ShouldBe("added 3 packages ✓\n");
        first.Status.ShouldBe(ProcessStatuses.Running);
        session.CompleteProcess(process.ProcessId, 0, "done\n");
        var rest = await service.ReadInstallOutputAsync(agent.Id, process.ProcessId, first.NextOffset, ct);
        rest.Text.ShouldBe("done\n");
        rest.ExitCode.ShouldBe(0);

        var other = await session.StartProcessAsync(new ProcessStartSpec { Command = "cat secrets", Name = "something-else" }, ct);
        (await Should.ThrowAsync<OtomoException>(() => service.ReadInstallOutputAsync(agent.Id, other.ProcessId, 0, ct))).ErrorCode.ShouldBe("process_not_found");
    }

    [Fact]
    public async Task Native_agents_have_no_cli()
    {
        var (service, _, agent) = Setup(new ExternalCliConfig());
        agent.HarnessKind = HarnessKind.Native;

        (await Should.ThrowAsync<OtomoException>(() => service.CheckAsync(agent.Id, TestContext.Current.CancellationToken))).ErrorCode
            .ShouldBe(ExternalCliErrors.NotExternal);
    }

    [Theory]
    [InlineData("abc", 3)]
    [InlineData("ab✓", 5)]
    public void Output_is_never_cut_inside_a_character(string text, int complete)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Utf8.CompleteLength(bytes).ShouldBe(complete);
        Utf8.CompleteLength(bytes[..^1]).ShouldBe(text.EndsWith('✓') ? 2 : 2);
        Utf8.CompleteLength(bytes[..^2]).ShouldBe(text.EndsWith('✓') ? 2 : 1);
    }
}
