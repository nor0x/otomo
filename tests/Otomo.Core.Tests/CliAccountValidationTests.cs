using Otomo.Core.Agents;
using Shouldly;

namespace Otomo.Core.Tests;

/// <summary>Spec 28 §6.11: an agent's CLI account must exist and belong to its CLI.</summary>
public sealed class CliAccountValidationTests
{
    private static AgentConfig Config(ExternalCliKind cli, Guid? accountId) => new()
    {
        Sandbox = new SandboxSettings { Enabled = true },
        Harness = new HarnessConfig
        {
            Kind = HarnessKind.ExternalCli,
            ExternalCli = new ExternalCliConfig { Cli = cli, Auth = ExternalCliAuth.Account, AccountId = accountId },
        },
    };

    [Fact]
    public void Account_must_exist_and_match_the_cli()
    {
        var claude = Guid.CreateVersion7();
        var facts = new AgentReferenceFacts { CliAccounts = new Dictionary<Guid, ExternalCliKind> { [claude] = ExternalCliKind.ClaudeCode }, SandboxAvailable = true };

        AgentConfigValidator.Validate(Config(ExternalCliKind.ClaudeCode, claude), facts).Errors.ShouldNotContain(e => e.Field.StartsWith("harness"));
        AgentConfigValidator.Validate(Config(ExternalCliKind.ClaudeCode, null), facts).Errors.ShouldNotContain(e => e.Field.StartsWith("harness"));
        AgentConfigValidator.Validate(Config(ExternalCliKind.Codex, claude), facts).Errors.ShouldContain(e => e.Code == "cli_account_mismatch");
        AgentConfigValidator.Validate(Config(ExternalCliKind.ClaudeCode, Guid.CreateVersion7()), facts).Errors.ShouldContain(e => e.Code == "cli_account_not_found");
    }
}
