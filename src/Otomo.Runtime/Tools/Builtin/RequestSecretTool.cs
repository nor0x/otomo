using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.SessionSecrets;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>What a request for a secret leads to: an error, a secret that is available, or the payload to ask with.</summary>
public sealed record SecretRequestPlan(SecretPayload? Payload, SessionSecretInfo? Available, string? ErrorCode = null, string? Error = null)
{
    /// <summary>Set when the name is one of the agent's own secret variables and nothing needs asking (spec 32 §6.4).</summary>
    public string? AgentSecret { get; init; }

    /// <summary>The result for an agent secret variable that is already set.</summary>
    public static System.Text.Json.Nodes.JsonObject AgentSecretResult(string name) => new()
    {
        ["status"] = "available",
        ["name"] = name,
        ["source"] = "agent",
        ["use"] = $"${name} is set in your shell commands from your settings. You can't see the value; never print it, write it to files or send it anywhere else. " +
            "If it doesn't work, ask again with replace: true to get a value for this conversation.",
    };

    public static SecretRequestPlan Fail(string code, string message) => new(null, null, code, message);
}

/// <summary>
/// <c>request_secret</c> (spec 30 §5.1): asks the user for a session secret with a <c>Secret</c> input request and sleeps
/// on <c>input.answer</c>. It returns <c>provided</c>, <c>available</c>, <c>declined</c> or <c>unavailable</c> with the
/// name, the expiry and how to use it, never the value.
/// </summary>
public sealed class RequestSecretTool : ISleepingTool
{
    public const int MaxReasonLength = 1000;

    public ToolDescriptor Descriptor { get; } = new(
        BuiltinTools.RequestSecret,
        "Ask the user for a secret you need, such as an API token or a password. The user types it into a protected card; " +
        "you never see the value, but you can use it: as an environment variable of your shell commands, or as " +
        "{{secret:NAME}} in web_fetch headers for the allowed hosts. Never ask for secrets in plain chat.",
        BuiltinTools.Schema("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "pattern": "^[A-Z][A-Z0-9_]{0,63}$", "description": "An environment variable name, e.g. GITHUB_TOKEN." },
            "reason": { "type": "string", "minLength": 1, "maxLength": 1000, "description": "Markdown: what you need it for and which permissions it needs." },
            "allowedHosts": {
              "type": "array", "maxItems": 10, "items": { "type": "string", "minLength": 1, "maxLength": 253 },
              "description": "Hosts web_fetch may send it to, e.g. api.github.com or *.example.com. Leave out when only your shell commands need it."
            },
            "ttlMinutes": { "type": "integer", "minimum": 5, "description": "How long to keep it; the user can choose another value." },
            "replace": { "type": "boolean", "description": "Ask again although a secret with this name is available (e.g. it was wrong)." }
          },
          "required": ["name", "reason"],
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None);

    public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
        throw new InvalidOperationException("request_secret is a sleeping tool; the tool task calls BeginAsync and ResumeAsync.");

    public async ValueTask<ToolSleep> BeginAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var host = invocation.Host;
        var plan = await PlanAsync(host.Services, invocation.ThreadId, invocation.AgentId, invocation.Config, invocation.Arguments, SecretSources.RequestSecret, ct);
        if (plan.ErrorCode is { } code)
        {
            return ToolSleep.Finished(ToolResult.Error(code, plan.Error!));
        }
        if (plan.AgentSecret is { } agentSecret)
        {
            return ToolSleep.Finished(ToolResult.Json(SecretRequestPlan.AgentSecretResult(agentSecret)));
        }
        if (plan.Available is { } existing)
        {
            return ToolSleep.Finished(ToolResult.Json(Result("available", existing, invocation.Config)));
        }
        var agent = await host.Services.GetRequiredService<IRuntimeStore>().GetAgentAsync(invocation.AgentId, ct);
        var id = host.Services.GetRequiredService<IInputRequestService>().Create(host.Tx, new InputRequestDraft(
            invocation.AgentId, agent?.Name ?? "The agent", invocation.ThreadId, invocation.RunId, invocation.ToolCallId,
            InputRequestKind.Secret, plan.Payload!, null, host.TaskId));
        var data = JsonSerializer.SerializeToElement(new SecretAskState(id, plan.Payload!.Name), OtomoJson.Options);
        return new ToolSleep(null, [new SignalWait(InputSignals.Answer.Name, id.ToString())], data, id);
    }

    /// <summary>
    /// Checks a request for a secret (spec 30 §5.1, §6.1), for this tool and for otomo's MCP server (§6.4): an error, the
    /// secret when it is available and not to be replaced, or the payload to ask the user with.
    /// </summary>
    public static async Task<SecretRequestPlan> PlanAsync(
        IServiceProvider services, Guid threadId, Guid agentId, AgentConfig config, JsonElement arguments, string source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        var limits = services.GetRequiredService<IOptions<SessionSecretOptions>>().Value;
        var runtime = services.GetRequiredService<IOptions<RuntimeOptions>>().Value;
        var secrets = services.GetRequiredService<ISessionSecretStore>();
        var store = services.GetRequiredService<IRuntimeStore>();

        Arguments args;
        try
        {
            args = Arguments.Parse(arguments, limits);
        }
        catch (ArgumentException ex)
        {
            return SecretRequestPlan.Fail("invalid_arguments", ex.Message);
        }
        var templateNames = await store.GetSandboxEnvNamesAsync(agentId, config, ct);
        if (SessionSecretNames.Problem(args.Name, templateNames) is { } nameProblem)
        {
            return SecretRequestPlan.Fail("invalid_secret_name", nameProblem);
        }
        var (hosts, hostProblem) = SessionSecretHosts.Normalize(args.AllowedHosts, runtime.WebFetch.AllowPrivateNetworks);
        if (hostProblem is not null)
        {
            return SecretRequestPlan.Fail("invalid_arguments", hostProblem);
        }
        if (!HasSandbox(config) && hosts.Length == 0)
        {
            return SecretRequestPlan.Fail("invalid_arguments",
                "You have no sandbox, so a secret is only usable in web_fetch headers: give the allowedHosts it may be sent to.");
        }
        var existing = secrets.List(threadId, agentId).FirstOrDefault(s => s.Name == args.Name);
        if (existing is not null && !args.Replace)
        {
            return new SecretRequestPlan(null, existing);
        }
        // Spec 32 §6.4: the agent's own variable of that name is already set; only an explicit replace asks, and the
        // session secret then overrides it in this conversation.
        var agentVariable = services.GetService<IAgentSecretEnv>() is { } agentSecrets
            ? (await agentSecrets.ListAsync(agentId, ct)).FirstOrDefault(v => v.Name == args.Name)
            : null;
        if (agentVariable is { Available: true } && existing is null && !args.Replace)
        {
            return new SecretRequestPlan(null, null) { AgentSecret = args.Name };
        }
        return new SecretRequestPlan(new SecretPayload
        {
            Name = args.Name,
            Reason = args.Reason,
            AllowedHosts = hosts,
            TtlMinutes = args.TtlMinutes,
            Replaces = existing is not null,
            OverridesAgentSecret = agentVariable is not null,
            CanKeepForAgent = HasSandbox(config) && services.GetService<IAgentSecretKeeper>() is not null
                && Otomo.Core.Agents.SecretEnvNames.Problem(args.Name) is null,
            Source = source,
        }, null);
    }

    public async ValueTask<ToolResult> ResumeAsync(ToolInvocation invocation, ToolWake wake, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(wake);
        var state = wake.Data?.Deserialize<SecretAskState>(OtomoJson.Options) ?? throw new InvalidOperationException("request_secret woke without its state.");
        var host = invocation.Host;
        var answer = await InputRequestCommits.FindAnswerAsync(wake.Signals, host.Services.GetRequiredService<IDurableStorage>(), host.TaskId, state.RequestId, ct);
        if (answer is null)
        {
            return ToolResult.Error("no_answer", "The request ended without an answer.");
        }
        var response = answer.Response.ValueKind == JsonValueKind.Object && answer.Response.TryGetProperty("provided", out _)
            ? answer.Response.Deserialize<SecretResponse>(OtomoJson.Options)
            : null;
        if (answer.AnsweredBy != InputAnsweredBy.User || response is not { Provided: true })
        {
            return ToolResult.Json(new JsonObject { ["status"] = "declined", ["name"] = state.Name });
        }
        var secrets = host.Services.GetRequiredService<ISessionSecretStore>();
        var info = secrets.List(invocation.ThreadId, invocation.AgentId).FirstOrDefault(s => s.Name == state.Name);
        return info is null
            ? ToolResult.Json(new JsonObject
            {
                ["status"] = "unavailable",
                ["name"] = state.Name,
                ["reason"] = "The secret is no longer available: it expired, was forgotten, or the server restarted. Ask again if you still need it.",
            })
            : ToolResult.Json(Result("provided", info, invocation.Config));
    }

    private static bool HasSandbox(AgentConfig config) => config.Sandbox.Enabled;

    private static JsonObject Result(string status, SessionSecretInfo info, AgentConfig config) => new()
    {
        ["status"] = status,
        ["name"] = info.Name,
        ["expiresAt"] = info.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["use"] = UseText(info, config),
    };

    /// <summary>How the agent uses the secret (spec 30 §5.1).</summary>
    public static string UseText(SessionSecretInfo info, AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(config);
        var parts = new List<string>();
        if (HasSandbox(config))
        {
            parts.Add($"${info.Name} is set in your shell commands.");
        }
        if (info.AllowedHosts.Length > 0)
        {
            parts.Add($"Use {{{{secret:{info.Name}}}}} in web_fetch headers for {string.Join(", ", info.AllowedHosts)}.");
        }
        parts.Add("You can't see the value; never print it, write it to files or send it anywhere else.");
        return string.Join(" ", parts);
    }

    private sealed record SecretAskState(Guid RequestId, string Name);

    /// <summary>The tool's JSON schema, also offered by otomo's MCP server.</summary>
    public static JsonElement Schema => Instance.Descriptor.InputSchema;

    private static readonly RequestSecretTool Instance = new();

    private sealed record Arguments(string Name, string Reason, IReadOnlyList<string> AllowedHosts, int TtlMinutes, bool Replace)
    {
        public static Arguments Parse(JsonElement args, SessionSecretOptions limits)
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("The arguments must be an object.");
            }
            var name = args.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
            var reason = args.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()!.Trim() : "";
            if (reason.Length is 0 or > MaxReasonLength)
            {
                throw new ArgumentException($"Say why you need the secret (1 to {MaxReasonLength:N0} characters).");
            }
            var hosts = new List<string>();
            if (args.TryGetProperty("allowedHosts", out var h) && h.ValueKind != JsonValueKind.Null)
            {
                if (h.ValueKind != JsonValueKind.Array || h.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                {
                    throw new ArgumentException("allowedHosts must be a list of host names.");
                }
                hosts.AddRange(h.EnumerateArray().Select(x => x.GetString()!));
            }
            var ttl = limits.DefaultTtlMinutes;
            if (args.TryGetProperty("ttlMinutes", out var t) && t.ValueKind != JsonValueKind.Null)
            {
                if (!t.TryGetInt32(out ttl) || ttl < InputRequestService.MinSecretTtlMinutes || ttl > limits.MaxTtlMinutes)
                {
                    throw new ArgumentException($"ttlMinutes must be between {InputRequestService.MinSecretTtlMinutes} and {limits.MaxTtlMinutes}.");
                }
            }
            var replace = args.TryGetProperty("replace", out var p) && p.ValueKind == JsonValueKind.True;
            return new Arguments(name, reason, hosts, ttl, replace);
        }
    }
}
