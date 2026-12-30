using Otomo.Core.Agents;
using Shouldly;

namespace Otomo.Core.Tests;

/// <summary>AG-02: requirements and validation rules (spec 05 §4.1, §6.1).</summary>
public sealed class AgentConfigValidatorTests
{
    private static readonly Guid Connection = Guid.CreateVersion7();
    private static readonly ModelRef ToolModel = new(Connection, "tool-model");
    private static readonly ModelRef PlainModel = new(Connection, "plain-model");
    private static readonly ModelRef HiddenModel = new(Connection, "old-model");
    private static readonly Guid ScriptSkill = Guid.CreateVersion7();
    private static readonly Guid PlainSkill = Guid.CreateVersion7();
    private static readonly Guid StdioMcp = Guid.CreateVersion7();
    private static readonly Guid HttpMcp = Guid.CreateVersion7();
    private static readonly Guid DocxOutput = Guid.CreateVersion7();
    private static readonly Guid CodeTemplateOutput = Guid.CreateVersion7();
    private static readonly Guid MarkdownOutput = Guid.CreateVersion7();
    private static readonly Guid Template = Guid.CreateVersion7();
    private static readonly Guid OtherAgent = Guid.CreateVersion7();
    private static readonly Guid KnowledgeBase = Guid.CreateVersion7();
    private static readonly Guid Secret = Guid.CreateVersion7();

    private static AgentReferenceFacts Facts(bool sandboxAvailable = true, ModelRef? workspaceDefault = null) => new()
    {
        Skills = new Dictionary<Guid, SkillFacts> { [ScriptSkill] = new("pdf", true), [PlainSkill] = new("style", false) },
        McpServers = new Dictionary<Guid, McpServerFacts> { [StdioMcp] = new("github", McpTransport.Stdio), [HttpMcp] = new("search", McpTransport.Http) },
        OutputTypes = new Dictionary<Guid, OutputTypeFacts>
        {
            [DocxOutput] = new("Word document", OutputKind.Docx, false),
            [CodeTemplateOutput] = new("Starter", OutputKind.Code, true),
            [MarkdownOutput] = new("Markdown document", OutputKind.Markdown, false),
        },
        KnowledgeBases = new HashSet<Guid> { KnowledgeBase },
        SandboxTemplates = new HashSet<Guid> { Template },
        Agents = new HashSet<Guid> { OtherAgent },
        Secrets = new HashSet<Guid> { Secret },
        Connections = new HashSet<Guid> { Connection },
        Models = new Dictionary<ModelRef, ModelFacts>
        {
            [ToolModel] = new(true, true, false),
            [PlainModel] = new(false, false, false),
            [HiddenModel] = new(true, false, true),
        },
        WorkspaceDefaultModel = workspaceDefault,
        SandboxAvailable = sandboxAvailable,
    };

    private static AgentConfig Valid => new() { Model = new ModelSelection { Primary = ToolModel } };

    private static AgentValidationResult Validate(AgentConfig config, AgentReferenceFacts? facts = null) =>
        AgentConfigValidator.Validate(config, facts ?? Facts());

    [Fact]
    public void A_default_agent_with_a_tool_model_is_valid_without_warnings()
    {
        var result = Validate(Valid);

        result.IsValid.ShouldBeTrue();
        result.Warnings.ShouldBeEmpty();
        result.Requirements.NeedsSandbox.ShouldBeFalse();
        result.Requirements.NeedsToolModel.ShouldBeTrue();
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void Ui_repairs_are_between_0_and_3(int repairs, bool valid)
    {
        var result = Validate(Valid with { Ui = new UiSettings { Inline = true, MaxRepairs = repairs } });

        result.IsValid.ShouldBe(valid);
        if (!valid)
        {
            result.Errors.ShouldContain(e => e.Field == "ui.maxRepairs");
        }
    }

    [Fact]
    public void Memory_defaults_are_valid_and_off()
    {
        var memory = new MemorySettings();

        memory.Enabled.ShouldBeFalse();
        memory.Capture.ShouldBe(MemoryCaptureMode.Suggest);
        memory.DefaultScope.ShouldBe(MemoryScopeDefault.User);
        Validate(Valid with { Memory = memory with { Enabled = true } }).IsValid.ShouldBeTrue();
    }

    public static TheoryData<string, MemorySettings, bool> MemoryLimitCases() => new()
    {
        { "contextBudgetTokens", new MemorySettings { ContextBudgetTokens = 99 }, false },
        { "contextBudgetTokens", new MemorySettings { ContextBudgetTokens = 100 }, true },
        { "contextBudgetTokens", new MemorySettings { ContextBudgetTokens = 4000 }, true },
        { "contextBudgetTokens", new MemorySettings { ContextBudgetTokens = 4001 }, false },
        { "autoRecallTopK", new MemorySettings { AutoRecallTopK = -1 }, false },
        { "autoRecallTopK", new MemorySettings { AutoRecallTopK = 0 }, true },
        { "autoRecallTopK", new MemorySettings { AutoRecallTopK = 20 }, true },
        { "autoRecallTopK", new MemorySettings { AutoRecallTopK = 21 }, false },
        { "maxItems", new MemorySettings { MaxItems = 49 }, false },
        { "maxItems", new MemorySettings { MaxItems = 50 }, true },
        { "maxItems", new MemorySettings { MaxItems = 5000 }, true },
        { "maxItems", new MemorySettings { MaxItems = 5001 }, false },
        { "maxReflectThreads", new MemorySettings { MaxReflectThreads = 0 }, false },
        { "maxReflectThreads", new MemorySettings { MaxReflectThreads = 1 }, true },
        { "maxReflectThreads", new MemorySettings { MaxReflectThreads = 200 }, true },
        { "maxReflectThreads", new MemorySettings { MaxReflectThreads = 201 }, false },
        { "maxReflectInputTokens", new MemorySettings { MaxReflectInputTokens = 3999 }, false },
        { "maxReflectInputTokens", new MemorySettings { MaxReflectInputTokens = 4000 }, true },
        { "maxReflectInputTokens", new MemorySettings { MaxReflectInputTokens = 500_000 }, true },
        { "maxReflectInputTokens", new MemorySettings { MaxReflectInputTokens = 500_001 }, false },
        { "reflectAt", new MemorySettings { ReflectAt = "00:00" }, true },
        { "reflectAt", new MemorySettings { ReflectAt = "23:59" }, true },
        { "reflectAt", new MemorySettings { ReflectAt = "24:00" }, false },
        { "reflectAt", new MemorySettings { ReflectAt = "3:00" }, false },
        { "reflectAt", new MemorySettings { ReflectAt = "03:60" }, false },
        { "reflectAt", new MemorySettings { ReflectAt = "" }, false },
        { "capture", new MemorySettings { Capture = (MemoryCaptureMode)7 }, false },
        { "defaultScope", new MemorySettings { DefaultScope = (MemoryScopeDefault)7 }, false },
    };

    [Theory]
    [MemberData(nameof(MemoryLimitCases))]
    public void Memory_limits_are_checked(string field, MemorySettings memory, bool valid)
    {
        var result = Validate(Valid with { Memory = memory });

        result.IsValid.ShouldBe(valid);
        if (!valid)
        {
            result.Errors.ShouldHaveSingleItem().Field.ShouldBe("memory." + field);
        }
    }

    [Fact]
    public void The_memory_model_must_exist()
    {
        var result = Validate(Valid with { Memory = new MemorySettings { Model = new ModelRef(Guid.CreateVersion7(), "gone") } });

        result.Errors.ShouldContain(e => e.Field == "memory.model" && e.Code == "model_not_found");
    }

    public static TheoryData<string, AgentConfig, string> SandboxCases() => new()
    {
        { "shell tool", Valid with { Tools = new ToolSettings { EnabledBuiltins = ["shell"] } }, "the shell tool" },
        { "file tool", Valid with { Tools = new ToolSettings { EnabledBuiltins = ["search_files"] } }, "the search_files tool" },
        { "skill with scripts", Valid with { SkillIds = [ScriptSkill] }, "skill 'pdf' (has scripts)" },
        { "stdio MCP", Valid with { McpServers = [new McpBinding(StdioMcp)] }, "stdio MCP server 'github'" },
        { "browser", Valid with { Browser = new BrowserSettings { Mode = BrowserMode.Headless } }, "the headless browser" },
        { "docx output", Valid with { OutputTypeId = DocxOutput }, "output type 'Word document'" },
        { "code output with template", Valid with { OutputTypeId = CodeTemplateOutput }, "output type 'Starter'" },
        {
            "external CLI",
            Valid with { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli, ExternalCli = new ExternalCliConfig() } },
            "the external CLI harness"
        },
    };

    [Theory]
    [MemberData(nameof(SandboxCases))]
    public void Features_that_need_a_sandbox_are_errors_without_one(string name, AgentConfig config, string reason)
    {
        var result = Validate(config);

        result.Requirements.NeedsSandbox.ShouldBeTrue(name);
        result.Requirements.SandboxReasons.ShouldContain(reason);
        var error = result.Errors.ShouldHaveSingleItem();
        (error.Field, error.Code).ShouldBe(("sandbox.enabled", "sandbox_required"));
        error.Message.ShouldContain(reason);

        Validate(config with { Sandbox = new SandboxSettings { Enabled = true } }).IsValid.ShouldBeTrue(name);
    }

    [Fact]
    public void Features_without_sandbox_needs_do_not_require_one()
    {
        var config = Valid with { SkillIds = [PlainSkill], McpServers = [new McpBinding(HttpMcp)], OutputTypeId = MarkdownOutput };

        var result = Validate(config);

        result.Requirements.NeedsSandbox.ShouldBeFalse();
        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public void A_sandbox_on_a_server_without_a_provider_is_a_warning()
    {
        var result = Validate(Valid with { Sandbox = new SandboxSettings { Enabled = true } }, Facts(sandboxAvailable: false));

        result.IsValid.ShouldBeTrue();
        result.Warnings.ShouldHaveSingleItem().Code.ShouldBe("sandbox_unavailable");
    }

    [Theory]
    [InlineData(true, false, "control the workspace.")]
    [InlineData(false, true, "delegate to other agents.")]
    [InlineData(true, true, "control the workspace and delegate to other agents.")]
    public void A_browser_on_an_agent_with_workspace_control_or_delegation_is_a_warning(bool control, bool delegation, string powers)
    {
        var browser = Valid with
        {
            Sandbox = new SandboxSettings { Enabled = true },
            Browser = new BrowserSettings { Mode = BrowserMode.Headless },
        };
        Validate(browser).Warnings.ShouldBeEmpty();

        var result = Validate(browser with
        {
            WorkspaceControl = new WorkspaceControlSettings { Enabled = control },
            Delegation = new DelegationSettings { Enabled = delegation },
        });

        result.IsValid.ShouldBeTrue();
        var warning = result.Warnings.ShouldHaveSingleItem();
        (warning.Field, warning.Code).ShouldBe(("browser.mode", "browser_with_powerful_tools"));
        warning.Message.ShouldContain("logins");
        warning.Message.ShouldContain(powers.TrimEnd('.'));
        Validate(browser with { Browser = new BrowserSettings(), WorkspaceControl = new WorkspaceControlSettings { Enabled = true } }).Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void External_cli_needs_its_settings()
    {
        var config = Valid with { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli }, Sandbox = new SandboxSettings { Enabled = true } };

        Validate(config).Errors.ShouldHaveSingleItem().Code.ShouldBe("external_cli_required");

        var apiKey = config with { Harness = config.Harness with { ExternalCli = new ExternalCliConfig { Auth = ExternalCliAuth.ApiKey } } };
        Validate(apiKey).Errors.ShouldHaveSingleItem().Code.ShouldBe("secret_required");

        var missingSecret = config with { Harness = config.Harness with { ExternalCli = new ExternalCliConfig { Auth = ExternalCliAuth.ApiKey, ApiKeySecretId = Guid.CreateVersion7() } } };
        Validate(missingSecret).Errors.ShouldHaveSingleItem().Code.ShouldBe("secret_not_found");

        var ok = config with { Harness = config.Harness with { ExternalCli = new ExternalCliConfig { Auth = ExternalCliAuth.ApiKey, ApiKeySecretId = Secret } } };
        Validate(ok).IsValid.ShouldBeTrue();
        AgentRequirements.Compute(ok.Normalize(), Facts()).NeedsToolModel.ShouldBeFalse();
    }

    [Fact]
    public void External_cli_agents_need_a_sandbox_and_warn_about_api_keys_and_bypass()
    {
        var cli = new ExternalCliConfig { Cli = ExternalCliKind.ClaudeCode };
        var config = Valid with { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli, ExternalCli = cli }, Sandbox = new SandboxSettings { Enabled = false } };

        var noSandbox = Validate(config).Errors.ShouldHaveSingleItem();
        noSandbox.Field.ShouldBe("sandbox.enabled");
        noSandbox.Code.ShouldBe("sandbox_required");
        noSandbox.Message.ShouldContain("the external CLI harness");

        config = config with { Sandbox = new SandboxSettings { Enabled = true } };
        var plain = Validate(config);
        plain.IsValid.ShouldBeTrue();
        plain.Warnings.ShouldBeEmpty();

        var apiKey = config with { Harness = config.Harness with { ExternalCli = cli with { Auth = ExternalCliAuth.ApiKey, ApiKeySecretId = Secret } } };
        Validate(apiKey).Warnings.ShouldHaveSingleItem().Code.ShouldBe("external_cli_api_key");

        var bypass = config with { Harness = config.Harness with { ExternalCli = cli with { PermissionMode = ExternalPermissionMode.BypassAll } } };
        var warning = Validate(bypass).Warnings.ShouldHaveSingleItem();
        warning.Code.ShouldBe("external_cli_bypass_all");
        warning.Field.ShouldBe("harness.externalCli.permissionMode");

        var codex = config with { Harness = config.Harness with { ExternalCli = cli with { Cli = ExternalCliKind.Codex } } };
        Validate(codex).Warnings.ShouldHaveSingleItem().Code.ShouldBe("external_cli_no_approvals");
    }

    [Theory]
    [InlineData("model", "two words")]
    [InlineData("cliVersion", "^2.0.0")]
    [InlineData("cliVersion", "1.0 && rm -rf /")]
    [InlineData("extraArgs[0]", "")]
    public void External_cli_values_are_checked(string field, string value)
    {
        var cli = field switch
        {
            "model" => new ExternalCliConfig { Model = value },
            "cliVersion" => new ExternalCliConfig { CliVersion = value },
            _ => new ExternalCliConfig { ExtraArgs = [value] },
        };
        var config = Valid with { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli, ExternalCli = cli }, Sandbox = new SandboxSettings { Enabled = true } };

        var error = Validate(config).Errors.ShouldHaveSingleItem();
        error.Field.ShouldBe("harness.externalCli." + field);
        error.Code.ShouldBe("invalid_value");
        Validate(config with { Harness = config.Harness with { ExternalCli = new ExternalCliConfig { Model = "sonnet", CliVersion = "2.1.346" } } }).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Missing_references_are_errors_by_field()
    {
        var config = Valid with
        {
            SkillIds = [PlainSkill, Guid.CreateVersion7()],
            McpServers = [new McpBinding(Guid.CreateVersion7())],
            Knowledge = new KnowledgeSettings { KnowledgeBaseIds = [Guid.CreateVersion7()] },
            OutputTypeId = Guid.CreateVersion7(),
            Sandbox = new SandboxSettings { Enabled = true, TemplateId = Guid.CreateVersion7() },
            Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = [OtherAgent, Guid.CreateVersion7()] },
        };

        var result = Validate(config);

        result.Errors.Select(e => (e.Field, e.Code)).ShouldBe(
        [
            ("skillIds[1]", "skill_not_found"),
            ("mcpServers[0].mcpServerId", "mcp_server_not_found"),
            ("knowledge.knowledgeBaseIds[0]", "knowledge_base_not_found"),
            ("outputTypeId", "output_type_not_found"),
            ("sandbox.templateId", "sandbox_template_not_found"),
            ("delegation.allowedAgentIds[1]", "agent_not_found"),
        ]);
    }

    [Fact]
    public void Models_must_have_an_existing_connection_and_unknown_models_are_warnings()
    {
        var config = Valid with
        {
            Model = new ModelSelection { Primary = new ModelRef(Guid.CreateVersion7(), "x"), Fallbacks = [HiddenModel, new ModelRef(Connection, "unlisted")] },
            Approval = new ApprovalPolicy { AutoApproverModel = new ModelRef(Connection, "") },
        };

        var result = Validate(config);

        result.Errors.Select(e => (e.Field, e.Code)).ShouldBe([("model.primary", "model_not_found"), ("approval.autoApproverModel", "model_not_found")]);
        result.Warnings.Select(e => (e.Field, e.Code)).ShouldBe([("model.fallbacks[0]", "model_unavailable"), ("model.fallbacks[1]", "model_unavailable")]);
    }

    [Fact]
    public void A_model_without_tool_support_is_a_warning()
    {
        var result = Validate(new AgentConfig { Model = new ModelSelection { Primary = PlainModel } });

        result.IsValid.ShouldBeTrue();
        result.Warnings.ShouldHaveSingleItem().Code.ShouldBe("model_lacks_tools");
    }

    [Fact]
    public void The_workspace_default_model_is_checked_when_no_model_is_selected()
    {
        Validate(new AgentConfig()).Warnings.ShouldHaveSingleItem().Code.ShouldBe("no_model");
        Validate(new AgentConfig(), Facts(workspaceDefault: PlainModel)).Warnings.ShouldHaveSingleItem().Code.ShouldBe("model_lacks_tools");
        Validate(new AgentConfig(), Facts(workspaceDefault: ToolModel)).Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void Headful_browser_needs_a_vision_model()
    {
        var config = new AgentConfig
        {
            Model = new ModelSelection { Primary = HiddenModel },
            Browser = new BrowserSettings { Mode = BrowserMode.Headful },
            Sandbox = new SandboxSettings { Enabled = true },
        };

        var result = Validate(config);

        result.Requirements.NeedsVisionModel.ShouldBeTrue();
        result.Warnings.Select(w => w.Code).ShouldBe(["model_unavailable", "model_lacks_vision"]);
        Validate(config with { Model = new ModelSelection { Primary = ToolModel } }).Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void Instructions_longer_than_50000_characters_are_an_error()
    {
        Validate(Valid with { Instructions = new string('a', 50_000) }).IsValid.ShouldBeTrue();
        Validate(Valid with { Instructions = new string('a', 50_001) }).Errors.ShouldHaveSingleItem().Code.ShouldBe("instructions_too_long");
    }

    public static TheoryData<AgentConfig, string> InvalidValues() => new()
    {
        { Valid with { Model = new ModelSelection { Primary = ToolModel, Temperature = 2.5 } }, "model.temperature" },
        { Valid with { Model = new ModelSelection { Primary = ToolModel, MaxOutputTokens = 0 } }, "model.maxOutputTokens" },
        { Valid with { Context = new ContextSettings { CompactAtPercent = 99 } }, "context.compactAtPercent" },
        { Valid with { Context = new ContextSettings { MaxToolResultChars = 10 } }, "context.maxToolResultChars" },
        { Valid with { Limits = new RunLimits { MaxSteps = 0 } }, "limits.maxSteps" },
        { Valid with { Limits = new RunLimits { MaxCostUsd = -1 } }, "limits.maxCostUsd" },
        { Valid with { Knowledge = new KnowledgeSettings { AutoRetrieveTopK = 0 } }, "knowledge.autoRetrieveTopK" },
        { Valid with { Delegation = new DelegationSettings { MaxDepth = 9 } }, "delegation.maxDepth" },
        { Valid with { Sandbox = new SandboxSettings { Enabled = true, Resources = new SandboxResources { MemoryMb = 16 } } }, "sandbox.resources.memoryMb" },
        { Valid with { Variables = new() { ["1st"] = "x" } }, "variables.1st" },
    };

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void Out_of_range_values_are_errors(AgentConfig config, string field)
    {
        Validate(config).Errors.ShouldHaveSingleItem().Field.ShouldBe(field);
    }

    [Fact]
    public void Unknown_builtin_tools_are_warnings()
    {
        var result = Validate(Valid with { Tools = new ToolSettings { EnabledBuiltins = ["ask_user", "teleport"] } });

        result.IsValid.ShouldBeTrue();
        result.Warnings.ShouldHaveSingleItem().Field.ShouldBe("tools.enabledBuiltins[1]");
    }

    [Fact]
    public void Invalid_results_throw_invalid_config_with_field_errors()
    {
        var result = Validate(Valid with { OutputTypeId = Guid.CreateVersion7() });

        var exception = Should.Throw<OtomoException>(result.ThrowIfInvalid);
        (exception.ErrorCode, exception.StatusCode).ShouldBe(("invalid_config", 422));
        exception.Details["errors"].ShouldBeOfType<Dictionary<string, string[]>>().Keys.ShouldBe(["outputTypeId"]);
    }

    // ---------- Spec 32 §4: agent secret variables ----------

    private static readonly Guid ModelKey = Guid.CreateVersion7();

    private static AgentConfig WithSecretEnv(Dictionary<string, Guid> env, bool sandbox = true) =>
        Valid with { Sandbox = new SandboxSettings { Enabled = sandbox, SecretEnv = env } };

    private static AgentReferenceFacts FactsWithModelKey() => Facts() with
    {
        Secrets = new HashSet<Guid> { Secret, ModelKey },
        ModelKeySecrets = new HashSet<Guid> { ModelKey },
    };

    [Fact]
    public void Secret_variables_referencing_workspace_secrets_are_valid()
    {
        var result = Validate(WithSecretEnv(new() { ["GITHUB_TOKEN"] = Secret, ["DB_PASSWORD"] = Secret }), FactsWithModelKey());

        result.IsValid.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
    }

    [Theory]
    [InlineData("github_token", "invalid_secret_name")]
    [InlineData("1TOKEN", "invalid_secret_name")]
    [InlineData("PATH", "invalid_secret_name")]
    [InlineData("LD_PRELOAD", "invalid_secret_name")]
    [InlineData("OTOMO_TOKEN", "invalid_secret_name")]
    [InlineData("ANTHROPIC_API_KEY", "invalid_secret_name")]
    [InlineData("OPENAI_API_KEY", "invalid_secret_name")]
    public void Secret_variable_names_are_unreserved_environment_variable_names(string name, string code)
    {
        var result = Validate(WithSecretEnv(new() { [name] = Secret }));

        result.Errors.ShouldContain(e => e.Field == $"sandbox.secretEnv.{name}" && e.Code == code);
    }

    [Fact]
    public void A_secret_variable_needs_an_existing_secret_that_is_no_model_key()
    {
        var missing = Validate(WithSecretEnv(new() { ["TOKEN"] = Guid.CreateVersion7() }), FactsWithModelKey());
        var modelKey = Validate(WithSecretEnv(new() { ["TOKEN"] = ModelKey }), FactsWithModelKey());

        missing.Errors.ShouldContain(e => e.Field == "sandbox.secretEnv.TOKEN" && e.Code == "secret_not_found");
        modelKey.Errors.ShouldContain(e => e.Field == "sandbox.secretEnv.TOKEN" && e.Code == "model_key_in_sandbox");
    }

    [Fact]
    public void At_most_twenty_secret_variables()
    {
        var env = Enumerable.Range(0, AgentConfigValidator.MaxSecretEnv + 1).ToDictionary(i => $"TOKEN_{i}", _ => Secret);

        Validate(WithSecretEnv(env)).Errors.ShouldContain(e => e.Field == "sandbox.secretEnv" && e.Code == "too_many_secret_env");
        Validate(WithSecretEnv(env.Take(AgentConfigValidator.MaxSecretEnv).ToDictionary())).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Secret_variables_need_the_sandbox()
    {
        var result = Validate(WithSecretEnv(new() { ["GITHUB_TOKEN"] = Secret }, sandbox: false));

        result.Errors.ShouldContain(e => e.Field == "sandbox.enabled" && e.Code == "sandbox_required" && e.Message.Contains("secret environment variables"));
    }

    [Fact]
    public void A_null_secret_variable_map_is_normalized_to_empty()
    {
        var config = Valid with { Sandbox = new SandboxSettings { SecretEnv = null! } };

        config.Normalize().Sandbox.SecretEnv.ShouldBeEmpty();
    }
}
