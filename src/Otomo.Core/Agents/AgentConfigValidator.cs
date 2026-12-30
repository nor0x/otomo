using System.Text.RegularExpressions;

namespace Otomo.Core.Agents;

/// <summary>One validation finding; <paramref name="Field"/> is a camelCase path such as <c>model.fallbacks[0]</c>.</summary>
public sealed record AgentConfigIssue(string Field, string Code, string Message);

public sealed record AgentValidationResult(
    IReadOnlyList<AgentConfigIssue> Errors,
    IReadOnlyList<AgentConfigIssue> Warnings,
    AgentRequirements Requirements)
{
    public bool IsValid => Errors.Count == 0;

    /// <summary>Throws <c>422 invalid_config</c> with the errors by field when there are any.</summary>
    public void ThrowIfInvalid()
    {
        if (IsValid)
        {
            return;
        }
        var exception = new OtomoException("invalid_config", "The agent configuration is not valid: " + Errors[0].Message, 422);
        exception.Details["errors"] = Errors.GroupBy(e => e.Field).ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray());
        exception.Details["issues"] = Errors;
        throw exception;
    }
}

/// <summary>
/// Validates an agent configuration (spec 05 §6.1). Errors block saving; warnings are shown in the editor.
/// </summary>
public static partial class AgentConfigValidator
{
    public const int MaxInstructionsLength = 50_000;

    /// <summary>Agent secret variables per agent (spec 32 §4).</summary>
    public const int MaxSecretEnv = 20;

    public static AgentValidationResult Validate(AgentConfig config, AgentReferenceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(facts);
        var errors = new List<AgentConfigIssue>();
        var warnings = new List<AgentConfigIssue>();
        void Error(string field, string code, string message) => errors.Add(new AgentConfigIssue(field, code, message));
        void Warn(string field, string code, string message) => warnings.Add(new AgentConfigIssue(field, code, message));

        // Instructions and variables
        if (config.Instructions.Length > MaxInstructionsLength)
        {
            Error("instructions", "instructions_too_long", $"Instructions can have at most {MaxInstructionsLength:N0} characters.");
        }
        foreach (var name in config.Variables.Keys)
        {
            if (!VariableName().IsMatch(name))
            {
                Error($"variables.{name}", "invalid_variable_name", $"'{name}' is not a valid variable name (letters, digits and _, not starting with a digit).");
            }
        }

        // Models
        var requirements = AgentRequirements.Compute(config, facts);
        CheckModel("model.primary", config.Model.Primary, primary: true);
        for (var i = 0; i < config.Model.Fallbacks.Length; i++)
        {
            CheckModel($"model.fallbacks[{i}]", config.Model.Fallbacks[i], primary: false);
        }
        if (config.Approval.AutoApproverModel is { } approver)
        {
            CheckModel("approval.autoApproverModel", approver, primary: false);
        }
        if (config.Memory.Model is { } memoryModel)
        {
            CheckModel("memory.model", memoryModel, primary: false);
        }
        if (config.Model.Primary is null && facts.WorkspaceDefaultModel is null && config.Harness.Kind == HarnessKind.Native)
        {
            Warn("model.primary", "no_model", "No model is selected and the workspace has no default model.");
        }
        var effective = config.Model.Primary ?? facts.WorkspaceDefaultModel;
        if (effective is not null && facts.Models.TryGetValue(effective, out var model) && config.Harness.Kind == HarnessKind.Native)
        {
            if (requirements.NeedsToolModel && !model.SupportsTools)
            {
                Warn("model.primary", "model_lacks_tools", $"The model {effective.ModelId} may not support tool calling; tools may not work.");
            }
            if (requirements.NeedsVisionModel && !model.SupportsVision)
            {
                Warn("model.primary", "model_lacks_vision", $"The headful browser sends screenshots, but {effective.ModelId} may not support images.");
            }
        }
        if (config.Model.Temperature is < 0 or > 2)
        {
            Error("model.temperature", "invalid_value", "Temperature must be between 0 and 2.");
        }
        if (config.Model.MaxOutputTokens is < 1)
        {
            Error("model.maxOutputTokens", "invalid_value", "Max output tokens must be at least 1.");
        }

        // Harness
        if (config.Harness.Kind == HarnessKind.ExternalCli)
        {
            var cli = config.Harness.ExternalCli;
            if (cli is null)
            {
                Error("harness.externalCli", "external_cli_required", "An external CLI agent needs its CLI settings.");
            }
            else if (cli.ApiKeySecretId is { } secretId && !facts.Secrets.Contains(secretId))
            {
                Error("harness.externalCli.apiKeySecretId", "secret_not_found", "The API key secret does not exist.");
            }
            else if (cli.Auth == ExternalCliAuth.ApiKey && cli.ApiKeySecretId is null)
            {
                Error("harness.externalCli.apiKeySecretId", "secret_required", "API-key authentication needs an API key secret.");
            }
            else if (cli.Auth == ExternalCliAuth.Account && cli.AccountId is { } accountId)
            {
                // Spec 28 §6.11: an account of the agent's own CLI; null uses the CLI's default account at run time.
                if (!facts.CliAccounts.TryGetValue(accountId, out var accountCli))
                {
                    Error("harness.externalCli.accountId", "cli_account_not_found", "The CLI account does not exist.");
                }
                else if (accountCli != cli.Cli)
                {
                    Error("harness.externalCli.accountId", "cli_account_mismatch", "The CLI account belongs to another CLI.");
                }
            }
            if (cli is not null)
            {
                // Spec 08 §6.1 step 4 and §8 (D5): the warnings the editor shows.
                if (cli.Auth == ExternalCliAuth.ApiKey)
                {
                    Warn("harness.externalCli.auth", "external_cli_api_key",
                        "The API key is passed to the CLI process inside the sandbox; programs running there can read it.");
                }
                if (cli.PermissionMode == ExternalPermissionMode.BypassAll)
                {
                    Warn("harness.externalCli.permissionMode", "external_cli_bypass_all",
                        "The CLI runs every action without asking; the sandbox container is the only boundary.");
                }
                else if (cli.PermissionMode == ExternalPermissionMode.AskOtomo && cli.Cli == ExternalCliKind.Codex)
                {
                    Warn("harness.externalCli.permissionMode", "external_cli_no_approvals",
                        "Codex cannot ask otomo for approval; it runs with the \"Accept edits\" behavior and the sandbox as its boundary.");
                }
                for (var i = 0; i < cli.ExtraArgs.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(cli.ExtraArgs[i]) || cli.ExtraArgs[i].Length > 1000 || cli.ExtraArgs[i].Contains('\0', StringComparison.Ordinal))
                    {
                        Error($"harness.externalCli.extraArgs[{i}]", "invalid_value", "Extra arguments must be non-empty and at most 1,000 characters.");
                    }
                }
                if (cli.ExtraArgs.Length > 50)
                {
                    Error("harness.externalCli.extraArgs", "invalid_value", "At most 50 extra arguments are allowed.");
                }
                if (cli.Model is { Length: > 200 } || (cli.Model is { } cliModel && cliModel.Any(char.IsWhiteSpace)))
                {
                    Error("harness.externalCli.model", "invalid_value", "The model name must be one word of at most 200 characters.");
                }
                if (cli.CliVersion is { } version && !CliVersionPattern().IsMatch(version))
                {
                    Error("harness.externalCli.cliVersion", "invalid_value", "The CLI version must be an npm version or tag such as 2.1.0 or latest.");
                }
            }
        }

        // Tools
        for (var i = 0; i < config.Tools.EnabledBuiltins.Length; i++)
        {
            var tool = config.Tools.EnabledBuiltins[i];
            if (!BuiltinToolNames.IsConfigurable(tool))
            {
                Warn($"tools.enabledBuiltins[{i}]", "unknown_tool", $"'{tool}' is not a built-in tool on this server; it is ignored.");
            }
        }

        // References
        for (var i = 0; i < config.SkillIds.Length; i++)
        {
            if (!facts.Skills.ContainsKey(config.SkillIds[i]))
            {
                Error($"skillIds[{i}]", "skill_not_found", "The skill does not exist.");
            }
        }
        for (var i = 0; i < config.McpServers.Length; i++)
        {
            if (!facts.McpServers.ContainsKey(config.McpServers[i].McpServerId))
            {
                Error($"mcpServers[{i}].mcpServerId", "mcp_server_not_found", "The MCP server does not exist.");
            }
        }
        for (var i = 0; i < config.Knowledge.KnowledgeBaseIds.Length; i++)
        {
            if (!facts.KnowledgeBases.Contains(config.Knowledge.KnowledgeBaseIds[i]))
            {
                Error($"knowledge.knowledgeBaseIds[{i}]", "knowledge_base_not_found", "The knowledge base does not exist.");
            }
        }
        if (config.OutputTypeId is { } outputTypeId && !facts.OutputTypes.ContainsKey(outputTypeId))
        {
            Error("outputTypeId", "output_type_not_found", "The output type does not exist.");
        }
        if (config.Sandbox.TemplateId is { } templateId && !facts.SandboxTemplates.Contains(templateId))
        {
            Error("sandbox.templateId", "sandbox_template_not_found", "The sandbox template does not exist.");
        }
        for (var i = 0; i < config.Delegation.AllowedAgentIds.Length; i++)
        {
            if (!facts.Agents.Contains(config.Delegation.AllowedAgentIds[i]))
            {
                Error($"delegation.allowedAgentIds[{i}]", "agent_not_found", "The agent does not exist.");
            }
        }

        // Sandbox
        if (requirements.NeedsSandbox && !config.Sandbox.Enabled)
        {
            Error("sandbox.enabled", "sandbox_required", "These features need a sandbox: " + string.Join(", ", requirements.SandboxReasons) + ".");
        }
        if (config.Sandbox.Enabled && !facts.SandboxAvailable)
        {
            Warn("sandbox.enabled", "sandbox_unavailable", "This server has no sandbox provider; tools that need the sandbox are hidden at runtime.");
        }

        // Browser (spec 10 §8): the profile can hold the user's logins, and pages are untrusted input.
        if (config.Browser.Mode != BrowserMode.Off && (config.WorkspaceControl.Enabled || config.Delegation.Enabled))
        {
            var powers = (config.WorkspaceControl.Enabled, config.Delegation.Enabled) switch
            {
                (true, true) => "control the workspace and delegate to other agents",
                (true, false) => "control the workspace",
                _ => "delegate to other agents",
            };
            Warn("browser.mode", "browser_with_powerful_tools",
                $"The browser profile can keep your logins for sites, and this agent can also {powers}. Pages it visits are untrusted and could try to misuse both.");
        }
        var resources = config.Sandbox.Resources;
        if (resources.CpuLimit is <= 0 or > 64)
        {
            Error("sandbox.resources.cpuLimit", "invalid_value", "CPU limit must be between 0 and 64 cores.");
        }
        if (resources.MemoryMb is < 256 or > 262_144)
        {
            Error("sandbox.resources.memoryMb", "invalid_value", "Memory must be between 256 MB and 256 GB.");
        }
        if (resources.PidsLimit < 64)
        {
            Error("sandbox.resources.pidsLimit", "invalid_value", "The process limit must be at least 64.");
        }
        if (resources.DiskGb is < 1)
        {
            Error("sandbox.resources.diskGb", "invalid_value", "Disk size must be at least 1 GB.");
        }
        if (config.Sandbox.IdleSuspendMinutes < 1)
        {
            Error("sandbox.idleSuspendMinutes", "invalid_value", "Idle suspend must be at least 1 minute.");
        }

        // Agent secret variables (spec 32 §4)
        if (config.Sandbox.SecretEnv.Count > MaxSecretEnv)
        {
            Error("sandbox.secretEnv", "too_many_secret_env", $"An agent can have at most {MaxSecretEnv} secret variables.");
        }
        foreach (var (name, secretId) in config.Sandbox.SecretEnv.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            var field = $"sandbox.secretEnv.{name}";
            if (SecretEnvNames.Problem(name) is { } problem)
            {
                Error(field, "invalid_secret_name", problem);
            }
            else if (!facts.Secrets.Contains(secretId))
            {
                Error(field, "secret_not_found", "The secret does not exist.");
            }
            else if (facts.ModelKeySecrets.Contains(secretId))
            {
                Error(field, "model_key_in_sandbox", "This secret is a model provider's API key; model keys never go into sandboxes.");
            }
        }

        // Knowledge, context, limits, delegation
        if (config.Knowledge.AutoRetrieveTopK is < 1 or > 50)
        {
            Error("knowledge.autoRetrieveTopK", "invalid_value", "Top-K must be between 1 and 50.");
        }
        if (config.Context.CompactAtPercent is < 10 or > 95)
        {
            Error("context.compactAtPercent", "invalid_value", "Compaction must start between 10% and 95% of the context window.");
        }
        if (config.Context.KeepRecentTurns is < 0 or > 100)
        {
            Error("context.keepRecentTurns", "invalid_value", "Recent turns to keep must be between 0 and 100.");
        }
        if (config.Context.MaxToolResultChars is < 1000 or > 1_000_000)
        {
            Error("context.maxToolResultChars", "invalid_value", "Max tool result size must be between 1,000 and 1,000,000 characters.");
        }
        if (config.Limits.MaxSteps is < 1 or > 1000)
        {
            Error("limits.maxSteps", "invalid_value", "Max steps must be between 1 and 1,000.");
        }
        if (config.Limits.MaxDurationMinutes is < 1 or > 10_080)
        {
            Error("limits.maxDurationMinutes", "invalid_value", "Max duration must be between 1 minute and 7 days.");
        }
        if (config.Limits.MaxCostUsd is < 0)
        {
            Error("limits.maxCostUsd", "invalid_value", "Max cost cannot be negative.");
        }
        if (config.Ui.MaxRepairs is < 0 or > UiSettings.MaxRepairsLimit)
        {
            Error("ui.maxRepairs", "invalid_value", $"UI repairs must be between 0 and {UiSettings.MaxRepairsLimit}.");
        }
        CheckMemory(config.Memory);
        if (config.Delegation.MaxDepth is < 1 or > 5)
        {
            Error("delegation.maxDepth", "invalid_value", "Delegation depth must be between 1 and 5.");
        }
        if (config.Approval.TimeoutMinutes < 0)
        {
            Error("approval.timeoutMinutes", "invalid_value", "The approval timeout cannot be negative.");
        }
        CheckPatterns("approval.allow", config.Approval.Allow);
        CheckPatterns("approval.block", config.Approval.Block);

        return new AgentValidationResult(errors, warnings, requirements);

        void CheckMemory(MemorySettings memory)
        {
            if (!Enum.IsDefined(memory.Capture))
            {
                Error("memory.capture", "invalid_value", "Capture must be off, suggest or auto.");
            }
            if (!Enum.IsDefined(memory.DefaultScope))
            {
                Error("memory.defaultScope", "invalid_value", "The default scope must be user or agent.");
            }
            if (!ReflectTime().IsMatch(memory.ReflectAt))
            {
                Error("memory.reflectAt", "invalid_value", "The reflection time must be a time of day such as 03:00.");
            }
            if (memory.ContextBudgetTokens is < MemorySettings.MinContextBudgetTokens or > MemorySettings.MaxContextBudgetTokens)
            {
                Error("memory.contextBudgetTokens", "invalid_value",
                    $"The memory budget must be between {MemorySettings.MinContextBudgetTokens} and {MemorySettings.MaxContextBudgetTokens:N0} tokens.");
            }
            if (memory.AutoRecallTopK is < 0 or > MemorySettings.MaxAutoRecallTopK)
            {
                Error("memory.autoRecallTopK", "invalid_value", $"Recalled items must be between 0 and {MemorySettings.MaxAutoRecallTopK}.");
            }
            if (memory.MaxItems is < MemorySettings.MinItems or > MemorySettings.MaxItemsLimit)
            {
                Error("memory.maxItems", "invalid_value", $"Max items must be between {MemorySettings.MinItems} and {MemorySettings.MaxItemsLimit:N0}.");
            }
            if (memory.MaxReflectThreads is < 1 or > MemorySettings.MaxReflectThreadsLimit)
            {
                Error("memory.maxReflectThreads", "invalid_value", $"Threads per reflection must be between 1 and {MemorySettings.MaxReflectThreadsLimit}.");
            }
            if (memory.MaxReflectInputTokens is < MemorySettings.MinReflectInputTokens or > MemorySettings.MaxReflectInputTokensLimit)
            {
                Error("memory.maxReflectInputTokens", "invalid_value",
                    $"Reflection input must be between {MemorySettings.MinReflectInputTokens:N0} and {MemorySettings.MaxReflectInputTokensLimit:N0} tokens.");
            }
        }

        void CheckPatterns(string field, string[] patterns)
        {
            for (var i = 0; i < patterns.Length; i++)
            {
                if (ApprovalPattern.Parse(patterns[i], out var problem) is null)
                {
                    Error($"{field}[{i}]", "invalid_pattern", problem!);
                }
            }
        }

        void CheckModel(string field, ModelRef? model, bool primary)
        {
            if (model is null)
            {
                return;
            }
            if (!facts.Connections.Contains(model.ConnectionId))
            {
                Error(field, "model_not_found", "The model's provider connection does not exist.");
            }
            else if (string.IsNullOrWhiteSpace(model.ModelId))
            {
                Error(field, "model_not_found", "No model ID is given.");
            }
            else if (!facts.Models.TryGetValue(model, out var info) || info.Hidden)
            {
                // The catalog can lag behind the provider, and agents must stay editable when a model disappears.
                Warn(field, "model_unavailable", $"The model {model.ModelId} is not in the connection's model list" + (primary ? "; runs may fail." : "."));
            }
        }
    }

    /// <summary><c>HH:mm</c>, 00:00–23:59.</summary>
    [GeneratedRegex("^([01][0-9]|2[0-3]):[0-5][0-9]$")]
    private static partial Regex ReflectTime();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex VariableName();

    /// <summary>An npm version, range-free: digits and dots with an optional pre-release, or a dist-tag.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.+-]{0,63}$")]
    private static partial Regex CliVersionPattern();
}
