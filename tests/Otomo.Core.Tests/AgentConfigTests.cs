using System.Text.Json;
using Otomo.Core.Agents;
using Shouldly;

namespace Otomo.Core.Tests;

/// <summary>AG-01: defaults and JSON round-trip of <see cref="AgentConfig"/>.</summary>
public sealed class AgentConfigTests
{
    [Fact]
    public void Defaults_match_the_spec()
    {
        var config = new AgentConfig();

        config.Instructions.ShouldBe("");
        config.Model.Primary.ShouldBeNull();
        config.Model.ReasoningEffort.ShouldBe(ReasoningEffort.Default);
        config.Harness.Kind.ShouldBe(HarnessKind.Native);
        config.Tools.EnabledBuiltins.ShouldBe(["ask_user", "update_plan", "wait", "web_fetch", "publish_artifact", "request_secret"]);
        config.Knowledge.AutoRetrieve.ShouldBeFalse();
        config.Knowledge.AutoRetrieveTopK.ShouldBe(5);
        config.Knowledge.AllowWrite.ShouldBeFalse();
        config.Sandbox.Enabled.ShouldBeFalse();
        config.Sandbox.Resources.ShouldBe(new SandboxResources { CpuLimit = 2, MemoryMb = 4096, PidsLimit = 1024 });
        config.Sandbox.IdleSuspendMinutes.ShouldBe(30);
        config.Browser.Mode.ShouldBe(BrowserMode.Off);
        config.Approval.Mode.ShouldBe(ApprovalMode.Ask);
        config.Context.ShouldBe(new ContextSettings { CompactAtPercent = 80, KeepRecentTurns = 6, MaxToolResultChars = 30_000 });
        config.Limits.ShouldBe(new RunLimits { MaxSteps = 50, MaxDurationMinutes = 120, MaxCostUsd = null });
        config.Delegation.Enabled.ShouldBeFalse();
        config.Delegation.MaxDepth.ShouldBe(2);
        config.WorkspaceControl.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void A_full_config_round_trips_through_json()
    {
        var config = new AgentConfig
        {
            Instructions = "You are {{agent.name}} for {{company}}.",
            Variables = new() { ["company"] = "ACME" },
            Model = new ModelSelection
            {
                Primary = new ModelRef(Guid.CreateVersion7(), "claude-x"),
                Fallbacks = [new ModelRef(Guid.CreateVersion7(), "gpt-x")],
                Temperature = 0.3,
                MaxOutputTokens = 4000,
                ReasoningEffort = ReasoningEffort.High,
            },
            Harness = new HarnessConfig
            {
                Kind = HarnessKind.ExternalCli,
                ExternalCli = new ExternalCliConfig
                {
                    Cli = ExternalCliKind.Codex,
                    Model = "gpt-x-codex",
                    CliVersion = "0.177.4",
                    ExtraArgs = ["--fast"],
                    Auth = ExternalCliAuth.ApiKey,
                    ApiKeySecretId = Guid.CreateVersion7(),
                    PermissionMode = ExternalPermissionMode.BypassAll,
                },
            },
            Tools = new ToolSettings { EnabledBuiltins = ["shell", "web_fetch"], Overrides = new() { ["shell"] = ToolApprovalOverride.AlwaysAsk } },
            SkillIds = [Guid.CreateVersion7()],
            McpServers = [new McpBinding(Guid.CreateVersion7(), ["search"]), new McpBinding(Guid.CreateVersion7())],
            Knowledge = new KnowledgeSettings { KnowledgeBaseIds = [Guid.CreateVersion7()], AutoRetrieve = true, AutoRetrieveTopK = 8, AllowWrite = true },
            OutputTypeId = Guid.CreateVersion7(),
            Sandbox = new SandboxSettings { Enabled = true, TemplateId = Guid.CreateVersion7(), Resources = new SandboxResources { CpuLimit = 1.5, MemoryMb = 2048, DiskGb = 20 }, IdleSuspendMinutes = 10 },
            Browser = new BrowserSettings { Mode = BrowserMode.Headful },
            Approval = new ApprovalPolicy { Mode = ApprovalMode.Auto, Allow = ["read_file"], Block = ["shell:rm -rf *"], TimeoutMinutes = 30 },
            Context = new ContextSettings { CompactAtPercent = 70, KeepRecentTurns = 4, MaxToolResultChars = 10_000 },
            Limits = new RunLimits { MaxSteps = 20, MaxDurationMinutes = 30, MaxCostUsd = 2.5m },
            Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = [Guid.CreateVersion7()], MaxDepth = 1 },
            WorkspaceControl = new WorkspaceControlSettings { Enabled = true },
        };

        var json = JsonSerializer.Serialize(config, OtomoJson.Options);
        var back = JsonSerializer.Deserialize<AgentConfig>(json, OtomoJson.Options)!;

        JsonSerializer.Serialize(back, OtomoJson.Options).ShouldBe(json);
        json.ShouldContain("\"reasoningEffort\":\"High\"");
        json.ShouldContain("\"mode\":\"Headful\"");
        json.ShouldContain("\"permissionMode\":\"BypassAll\"");
        back.Harness.ExternalCli.ShouldBe(config.Harness.ExternalCli, new ExternalCliComparer());
    }

    private sealed class ExternalCliComparer : IEqualityComparer<ExternalCliConfig?>
    {
        public bool Equals(ExternalCliConfig? x, ExternalCliConfig? y) =>
            x is not null && y is not null && (x with { ExtraArgs = [] }) == (y with { ExtraArgs = [] }) && x.ExtraArgs.SequenceEqual(y.ExtraArgs);

        public int GetHashCode(ExternalCliConfig? obj) => 0;
    }

    [Fact]
    public void Missing_and_null_sections_get_defaults()
    {
        var config = JsonSerializer.Deserialize<AgentConfig>("""{"instructions":"Hi","model":null,"tools":{"enabledBuiltins":null},"skillIds":null}""", OtomoJson.Options)
            .Normalize();

        config.Instructions.ShouldBe("Hi");
        config.Model.ShouldNotBeNull().Fallbacks.ShouldBeEmpty();
        config.Tools.EnabledBuiltins.ShouldBe(BuiltinToolNames.DefaultSet);
        config.SkillIds.ShouldBeEmpty();
        config.Limits.MaxSteps.ShouldBe(50);
        config.Memory.ShouldBe(new MemorySettings());
        ((AgentConfig?)null).Normalize().ShouldBe(new AgentConfig(), new AgentConfigComparer());
    }

    [Fact]
    public void A_null_memory_section_and_reflection_time_get_defaults()
    {
        var config = JsonSerializer.Deserialize<AgentConfig>("""{"memory":{"enabled":true,"reflectAt":null}}""", OtomoJson.Options).Normalize();

        config.Memory.Enabled.ShouldBeTrue();
        config.Memory.ReflectAt.ShouldBe("03:00");
        JsonSerializer.Deserialize<AgentConfig>("""{"memory":null}""", OtomoJson.Options).Normalize().Memory.ShouldBe(new MemorySettings());
    }

    private sealed class AgentConfigComparer : IEqualityComparer<AgentConfig>
    {
        public bool Equals(AgentConfig? x, AgentConfig? y) =>
            JsonSerializer.Serialize(x, OtomoJson.Options) == JsonSerializer.Serialize(y, OtomoJson.Options);

        public int GetHashCode(AgentConfig obj) => 0;
    }
}
