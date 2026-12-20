using Otomo.Core;
using Otomo.ExternalHarness;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>Spec 28 CA-08: what an external run's usage costs and is worth.</summary>
public sealed class ExternalUsagePricingTests
{
    private static ExternalRunState State(ExternalCliKind cli, string model, CliAccountAuth? account, bool apiKey, long reportedCost = 0, bool reported = false) => new()
    {
        Cli = cli,
        Model = model,
        InputTokens = 1_000_000,
        OutputTokens = 100_000,
        CostMicroUsd = reportedCost,
        CostReported = reported,
        AccountAuth = account,
        ApiKeyAuth = apiKey,
    };

    [Fact]
    public void A_subscription_run_adds_value_not_cost()
    {
        var s = State(ExternalCliKind.ClaudeCode, "claude-sonnet-4-6", CliAccountAuth.Subscription, apiKey: false, reportedCost: 4_200_000, reported: true);
        ExternalUsagePricing.Price(s);
        (s.CostMicroUsd, s.ValueMicroUsd).ShouldBe((0L, 4_200_000L));
    }

    [Fact]
    public void An_api_key_codex_run_is_priced_from_the_catalog()
    {
        // gpt-5*: $1.25 input and $10 output per million tokens.
        var s = State(ExternalCliKind.Codex, "gpt-5.5", account: null, apiKey: true);
        ExternalUsagePricing.Price(s);
        (s.CostMicroUsd, s.ValueMicroUsd).ShouldBe((2_250_000L, 0L));

        var account = State(ExternalCliKind.Codex, "gpt-5.5", CliAccountAuth.ApiKey, apiKey: false);
        ExternalUsagePricing.Price(account);
        account.CostMicroUsd.ShouldBe(2_250_000L);

        var unknown = State(ExternalCliKind.Codex, "some-future-model", account: null, apiKey: true);
        ExternalUsagePricing.Price(unknown);
        unknown.CostMicroUsd.ShouldBe(0L);
    }

    [Fact]
    public void An_agent_signed_in_in_its_own_sandbox_keeps_what_the_cli_reported()
    {
        var s = State(ExternalCliKind.Codex, "gpt-5.5", account: null, apiKey: false);
        ExternalUsagePricing.Price(s);
        (s.CostMicroUsd, s.ValueMicroUsd).ShouldBe((0L, 0L));
    }
}
