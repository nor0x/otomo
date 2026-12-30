using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Inputs;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Tools;
using Otomo.Server.Agents;
using Otomo.Server.Jobs;
using Otomo.Server.Knowledge;
using Otomo.Server.Preferences;
using Otomo.Server.Runtime;
using Otomo.Server.Skills;

namespace Otomo.Server.Orchestration;

/// <summary>
/// Who calls a workspace-control tool: an agent during one of its runs (always approval-gated, spec 15 §6.1 rule 2), or a
/// signed-in user on <c>/mcp</c> (trusted).
/// </summary>
public sealed record WorkspaceCaller(Guid? AgentId, Guid? RunId, Guid? ThreadId, Guid? UserId)
{
    /// <summary>The agent's tool call, whose approval request holds what the user saw (e.g. a pinned download).</summary>
    public Guid? ToolCallId { get; init; }

    /// <summary>
    /// The preview the user approved this call with, for calls over otomo's MCP server (spec 08), which have no tool call
    /// to find their approval by. Null when the call ran without asking.
    /// </summary>
    public ApprovalPreview? ApprovedPreview { get; init; }

    public static WorkspaceCaller ForAgent(Guid agentId, Guid runId, Guid threadId) => new(agentId, runId, threadId, null);

    public static WorkspaceCaller ForUser(Guid userId) => new(null, null, null, userId);
}

public sealed record WorkspaceCall(IServiceProvider Services, WorkspaceCaller Caller, JsonElement Arguments)
{
    public string? String(string name) => DelegationToolProvider.StringArg(Arguments, name);

    public string RequiredString(string name) =>
        String(name) is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : throw OtomoException.Validation("invalid_arguments", $"'{name}' is required.");

    public int? Int(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    public bool? Bool(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public JsonElement? Element(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();
}

/// <summary>
/// A workspace-control tool (spec 17 §5.3). <c>Mutates</c>: it changes the workspace, so a crashed call is not rerun.
/// <c>Preview</c>: the document before and after the call, for its approval card (D34). <c>Exempt</c>: the reason a call
/// of an agent runs without approval, or null when it asks (D71; only the home tools have one).
/// </summary>
public sealed record WorkspaceTool(
    string Name,
    string Description,
    JsonElement Schema,
    ToolRisk Risk,
    bool Mutates,
    Func<WorkspaceCall, CancellationToken, Task<object>> Run,
    Func<WorkspaceCall, CancellationToken, Task<string>> Summarize,
    Func<WorkspaceCall, CancellationToken, Task<ApprovalPreview?>>? Preview = null,
    Func<WorkspaceCall, CancellationToken, Task<string?>>? Exempt = null)
{
    /// <summary>Refuses an agent's call before the approval gate (<see cref="IApprovalRefusal"/>); null lets it go on.</summary>
    public Func<WorkspaceCall, CancellationToken, Task<WorkspaceRefusal?>>? Refuse { get; init; }
}

/// <summary>Why a workspace-control call is refused without asking (spec 32 §8).</summary>
public sealed record WorkspaceRefusal(string Code, string Message);

/// <summary>
/// The workspace-control tools (spec 17 §5.3): agents with <c>WorkspaceControl.Enabled</c> get them as tools of source
/// <c>Workspace</c>, users get them on <c>/mcp</c>. Each one calls the service the API uses (validation included); none of
/// them reads or writes secrets, provider connections or devices, deletes anything or returns a webhook token. An agent can
/// never raise its own permissions: <c>update_agent_config</c> refuses changes to the caller's own approval policy (including
/// per-tool approval overrides), workspace control and delegation settings.
/// <c>get_layout</c> / <c>update_layout</c> work on the <c>layout</c> preference (spec 20 ST-05, <see cref="LayoutControl"/>).
/// </summary>
public static class WorkspaceControl
{
    public const int MaxListed = 200;

    private static JsonElement Schema(string json) => JsonElement.Parse(json);

    private const string AgentArg = """ "agent": { "type": "string", "description": "The agent's slug or ID." } """;

    public static IReadOnlyList<WorkspaceTool> Tools { get; } =
    [
        new("list_agents", "Lists the agents of the workspace with their slug, description, status and whether they are enabled.",
            Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""), ToolRisk.ReadOnly, false,
            ListAgentsAsync, (_, _) => Task.FromResult("List the agents of the workspace.")),
        new("get_agent_config", "Returns an agent's configuration (the current version) with its name, slug and description.",
            Schema($$"""{ "type": "object", "properties": { {{AgentArg}} }, "required": ["agent"], "additionalProperties": false }"""), ToolRisk.ReadOnly, false,
            GetAgentConfigAsync, async (c, ct) => $"Read the configuration of {await AgentLabelAsync(c, ct)}."),
        new("create_agent", "Creates an agent. `config` is a partial agent configuration (the defaults fill the rest); `templateKey` starts from a template instead.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "minLength": 1, "maxLength": 100 },
                "description": { "type": "string", "maxLength": 500 },
                "config": { "type": "object", "description": "Partial AgentConfig (JSON merge patch on the defaults)." },
                "templateKey": { "type": "string", "description": "Optional: an agent template (assistant, researcher, coder, analyst, writer)." }
              },
              "required": ["name"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            CreateAgentAsync, (c, _) => Task.FromResult($"Create the agent \"{c.String("name")}\"{(c.String("templateKey") is { } k ? $" from the template {k}" : "")}."))
        {
            Refuse = SecretEnvRefusalAsync,
        },
        new("update_agent_config", "Changes an agent's configuration with a JSON merge patch on its AgentConfig and saves it as a new version.",
            Schema($$"""
            {
              "type": "object",
              "properties": {
                {{AgentArg}},
                "patch": { "type": "object", "description": "JSON merge patch (RFC 7386) on the AgentConfig; null removes a value." },
                "changeNote": { "type": "string", "maxLength": 500, "description": "Why, shown in the version history." }
              },
              "required": ["agent", "patch", "changeNote"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            UpdateAgentConfigAsync, async (c, ct) => $"Change the configuration of {await AgentLabelAsync(c, ct)}: {c.String("changeNote")}")
        {
            Refuse = SecretEnvRefusalAsync,
        },
        new("list_jobs", "Lists the jobs (scheduled or triggered prompts) of the workspace, optionally of one agent.",
            Schema($$"""{ "type": "object", "properties": { {{AgentArg}} }, "additionalProperties": false }"""), ToolRisk.ReadOnly, false,
            ListJobsAsync, (_, _) => Task.FromResult("List the jobs of the workspace.")),
        new("create_job", "Creates a job: a prompt template that runs on an agent. `cron` (5 fields) adds a schedule; without it the job runs only when started by hand.",
            Schema($$$"""
            {
              "type": "object",
              "properties": {
                {{{AgentArg}}},
                "name": { "type": "string", "minLength": 1, "maxLength": 100 },
                "description": { "type": "string", "maxLength": 500 },
                "promptTemplate": { "type": "string", "minLength": 1, "description": "The prompt; placeholders like {{now}} and {{lastRunAt}}." },
                "cron": { "type": "string", "description": "Optional cron expression, e.g. '0 7 * * 1-5'." },
                "timeZone": { "type": "string", "description": "Optional IANA time zone of the cron schedule (default: the workspace's)." },
                "threadPolicy": { "type": "string", "enum": ["NewThreadPerRun", "FixedThread"] },
                "concurrencyPolicy": { "type": "string", "enum": ["Skip", "Queue", "Allow"] },
                "maxAttempts": { "type": "integer", "minimum": 1, "maximum": 10 },
                "timeoutMinutes": { "type": "integer", "minimum": 1, "maximum": 1440 },
                "enabled": { "type": "boolean" }
              },
              "required": ["agent", "name", "promptTemplate"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            CreateJobAsync, async (c, ct) => $"Create the job \"{c.String("name")}\" for {await AgentLabelAsync(c, ct)}{(c.String("cron") is { } cron ? $" on the schedule {cron}" : "")}."),
        new("update_job", "Changes a job's settings; fields left out keep their value.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "jobId": { "type": "string" },
                "name": { "type": "string", "minLength": 1, "maxLength": 100 },
                "description": { "type": "string", "maxLength": 500 },
                "promptTemplate": { "type": "string", "minLength": 1 },
                "concurrencyPolicy": { "type": "string", "enum": ["Skip", "Queue", "Allow"] },
                "maxAttempts": { "type": "integer", "minimum": 1, "maximum": 10 },
                "timeoutMinutes": { "type": "integer", "minimum": 1, "maximum": 1440 }
              },
              "required": ["jobId"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            UpdateJobAsync, async (c, ct) => $"Change the job \"{await JobNameAsync(c, ct)}\"."),
        new("set_job_enabled", "Enables or disables a job.",
            Schema("""{ "type": "object", "properties": { "jobId": { "type": "string" }, "enabled": { "type": "boolean" } }, "required": ["jobId", "enabled"], "additionalProperties": false }"""),
            ToolRisk.Write, true,
            SetJobEnabledAsync, async (c, ct) => $"{(c.Bool("enabled") == true ? "Enable" : "Disable")} the job \"{await JobNameAsync(c, ct)}\"."),
        new("create_skill", "Creates a skill (a folder with SKILL.md) from a name, a description and the SKILL.md body.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "minLength": 1, "maxLength": 64, "description": "lowercase-with-dashes" },
                "description": { "type": "string", "minLength": 1, "maxLength": 1024 },
                "body": { "type": "string", "description": "The instructions (markdown) below the SKILL.md front matter." }
              },
              "required": ["name", "description", "body"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            CreateSkillAsync, (c, _) => Task.FromResult($"Create the skill \"{c.String("name")}\".")),
        new("update_skill_file", "Creates or replaces a text file of a skill (e.g. SKILL.md or references/style.md).",
            Schema("""
            {
              "type": "object",
              "properties": {
                "skill": { "type": "string", "description": "The skill's name or ID." },
                "path": { "type": "string", "minLength": 1 },
                "content": { "type": "string" }
              },
              "required": ["skill", "path", "content"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            UpdateSkillFileAsync, (c, _) => Task.FromResult($"Write {c.String("path")} of the skill \"{c.String("skill")}\".")),
        new("list_knowledge_bases", "Lists the knowledge bases of the workspace.",
            Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""), ToolRisk.ReadOnly, false,
            ListKnowledgeBasesAsync, (_, _) => Task.FromResult("List the knowledge bases of the workspace.")),
        new("create_knowledge_base", "Creates an empty knowledge base with the workspace's default embedding model.",
            Schema("""
            {
              "type": "object",
              "properties": { "name": { "type": "string", "minLength": 1, "maxLength": 100 }, "description": { "type": "string", "maxLength": 500 } },
              "required": ["name"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            CreateKnowledgeBaseAsync, (c, _) => Task.FromResult($"Create the knowledge base \"{c.String("name")}\".")),
        new("send_message", "Sends a message to another agent and starts its work without waiting (in a new thread, or in threadId); returns the thread and run IDs.",
            Schema($$"""
            {
              "type": "object",
              "properties": {
                {{AgentArg}},
                "text": { "type": "string", "minLength": 1 },
                "threadId": { "type": "string", "description": "Optional: one of that agent's threads to continue." }
              },
              "required": ["agent", "text"],
              "additionalProperties": false
            }
            """), ToolRisk.External, true,
            SendMessageAsync, async (c, ct) => $"Send a message to {await AgentLabelAsync(c, ct)}."),
        new("get_layout", "Returns the user's layout (sidebar items and order, pinned agents, overview dashboard widgets) and the JSON Schema it must match.",
            Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""), ToolRisk.ReadOnly, false,
            LayoutControl.GetAsync, (_, _) => Task.FromResult("Read the layout of the sidebar and the overview dashboard.")),
        new("update_layout", LayoutControl.UpdateDescription,
            Schema("""
            {
              "type": "object",
              "properties": {
                "patch": { "type": "object", "description": "JSON merge patch (RFC 7386) on the layout document; arrays replace the whole list." }
              },
              "required": ["patch"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            LayoutControl.UpdateAsync, LayoutControl.SummarizeAsync, LayoutControl.PreviewAsync),
        .. Home.HomeControl.Tools,
    ];

    /// <summary>The tools a user gets on <c>/mcp</c> next to spec 13's own (which keep <c>list_agents</c> and <c>send_message</c>).</summary>
    public static IEnumerable<WorkspaceTool> ForUsers(IEnumerable<string> taken) => Tools.Where(t => !taken.Contains(t.Name, StringComparer.Ordinal));

    // ---------- agents ----------

    private static async Task<Agent> AgentAsync(WorkspaceCall call, CancellationToken ct, string arg = "agent")
    {
        var key = DelegationDirectory.NormalizeSlug(call.RequiredString(arg));
        var db = call.Service<OtomoDbContext>();
        var slug = key.ToLowerInvariant();
        var agent = Guid.TryParse(key, out var id)
            ? await db.Agents.FirstOrDefaultAsync(a => a.Id == id && a.ArchivedAt == null, ct)
            : await db.Agents.FirstOrDefaultAsync(a => a.Slug == slug && a.ArchivedAt == null, ct);
        return agent ?? throw OtomoException.NotFound("agent_not_found", $"There is no agent '{key}'.");
    }

    private static async Task<string> AgentLabelAsync(WorkspaceCall call, CancellationToken ct)
    {
        try
        {
            var agent = await AgentAsync(call, ct);
            return $"{agent.Name} (@{agent.Slug})";
        }
        catch (OtomoException)
        {
            return $"'{call.String("agent")}'";
        }
    }

    private static async Task<object> ListAgentsAsync(WorkspaceCall call, CancellationToken ct)
    {
        var db = call.Service<OtomoDbContext>();
        var states = await db.AgentRuntimeStates.AsNoTracking().ToDictionaryAsync(s => s.AgentId, ct);
        var agents = await db.Agents.AsNoTracking().Where(a => a.ArchivedAt == null).OrderBy(a => a.Name).Take(MaxListed).ToListAsync(ct);
        return new
        {
            agents = agents.Select(a => new
            {
                id = a.Id,
                slug = a.Slug,
                name = a.Name,
                description = a.Description,
                enabled = a.Enabled,
                harness = a.HarnessKind.ToString(),
                status = (states.GetValueOrDefault(a.Id)?.Status ?? AgentStatus.Idle).ToString(),
            }).ToList(),
        };
    }

    private static async Task<object> GetAgentConfigAsync(WorkspaceCall call, CancellationToken ct)
    {
        var agent = await AgentAsync(call, ct);
        var version = await call.Service<OtomoDbContext>().AgentVersions.AsNoTracking().FirstAsync(v => v.Id == agent.CurrentVersionId, ct);
        return new { id = agent.Id, slug = agent.Slug, name = agent.Name, description = agent.Description, enabled = agent.Enabled, version = version.Number, config = version.Config };
    }

    private static async Task<object> CreateAgentAsync(WorkspaceCall call, CancellationToken ct)
    {
        var name = call.RequiredString("name");
        var description = call.String("description");
        Agent agent;
        if (call.String("templateKey") is { Length: > 0 } key)
        {
            if (call.Element("config") is not null)
            {
                throw OtomoException.Validation("invalid_arguments", "Give either a templateKey or a config, not both.");
            }
            agent = (await call.Service<AgentTemplates>().InstantiateAsync(key, name, null, description, null, ct)).Agent;
        }
        else
        {
            var config = Patch(new AgentConfig(), call.Element("config"));
            if (call.Caller.AgentId is not null && config.Sandbox.SecretEnv.Count > 0)
            {
                throw SecretEnvByAgent();
            }
            agent = await call.Service<AgentService>().CreateAsync(new AgentDraft(name, null, description ?? "", new AgentAppearance(), config,
                ChangeNote: call.Caller.AgentId is null ? "Created over MCP" : "Created by an agent"), ct);
        }
        return new { id = agent.Id, slug = agent.Slug, name = agent.Name };
    }

    private static async Task<object> UpdateAgentConfigAsync(WorkspaceCall call, CancellationToken ct)
    {
        var patch = call.Element("patch") is { ValueKind: JsonValueKind.Object } p ? p : throw OtomoException.Validation("invalid_arguments", "'patch' must be an object.");
        var changeNote = call.RequiredString("changeNote");
        var db = call.Service<OtomoDbContext>();
        var agent = await AgentAsync(call, ct);
        var current = (await db.AgentVersions.AsNoTracking().FirstAsync(v => v.Id == agent.CurrentVersionId, ct)).Config;
        var config = Patch(current, patch);
        if (call.Caller.AgentId is not null && !Same(current.Sandbox.SecretEnv, config.Sandbox.SecretEnv))
        {
            throw SecretEnvByAgent();
        }
        if (call.Caller.AgentId == agent.Id && RaisesOwnPermissions(current, config) is { } section)
        {
            throw OtomoException.Forbidden("self_escalation",
                $"An agent cannot change its own {section} settings. Ask the user to change them in the agent editor.");
        }
        var version = await call.Service<AgentService>().SaveConfigAsync(agent, config, changeNote, ct);
        return new { id = agent.Id, slug = agent.Slug, version = version.Number };
    }

    /// <summary>
    /// Spec 32 §8: agents never set agent secret variables, for any agent and even with approval, so a manipulated agent
    /// cannot ask the user to route a workspace secret into a sandbox. Checked before the approval gate and again in the call.
    /// </summary>
    private static async Task<WorkspaceRefusal?> SecretEnvRefusalAsync(WorkspaceCall call, CancellationToken ct)
    {
        if (call.Caller.AgentId is null)
        {
            return null;
        }
        try
        {
            if (call.Element("patch") is { ValueKind: JsonValueKind.Object } patch)
            {
                var agent = await AgentAsync(call, ct);
                var current = (await call.Service<OtomoDbContext>().AgentVersions.AsNoTracking().FirstAsync(v => v.Id == agent.CurrentVersionId, ct)).Config;
                return Same(current.Sandbox.SecretEnv, Patch(current, patch).Sandbox.SecretEnv) ? null : Refusal();
            }
            return call.String("templateKey") is not { Length: > 0 } && Patch(new AgentConfig(), call.Element("config")).Sandbox.SecretEnv.Count > 0
                ? Refusal()
                : null;
        }
        catch (OtomoException)
        {
            return null; // the call itself reports a bad agent or patch
        }

        static WorkspaceRefusal Refusal()
        {
            var ex = SecretEnvByAgent();
            return new WorkspaceRefusal(ex.ErrorCode, ex.Message);
        }
    }

    private static OtomoException SecretEnvByAgent() => OtomoException.Forbidden("not_allowed_by_agent",
        "Agents cannot set secret environment variables (sandbox.secretEnv). Ask the user to set them in the agent's settings.");

    /// <summary>The section of its own config an agent may not change (spec 17 §5.3), or null.</summary>
    public static string? RaisesOwnPermissions(AgentConfig current, AgentConfig next)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        if (!Same(current.Approval, next.Approval) || !Same(current.Tools.Overrides, next.Tools.Overrides))
        {
            return "approval";
        }
        if (!Same(current.WorkspaceControl, next.WorkspaceControl))
        {
            return "workspace control";
        }
        return !Same(current.Delegation, next.Delegation) ? "delegation" : null;
    }

    private static bool Same<T>(T a, T b) =>
        JsonSerializer.Serialize(a, OtomoJson.Options) == JsonSerializer.Serialize(b, OtomoJson.Options);

    /// <summary>A JSON merge patch on a config; a patch that does not produce a valid config is <c>invalid_patch</c>.</summary>
    private static AgentConfig Patch(AgentConfig config, JsonElement? patch)
    {
        if (patch is null)
        {
            return config;
        }
        if (patch.Value.ValueKind != JsonValueKind.Object)
        {
            throw OtomoException.Validation("invalid_patch", "The config patch must be an object.");
        }
        var merged = JsonMergePatch.Apply(JsonSerializer.SerializeToNode(config, OtomoJson.Options), JsonNode.Parse(patch.Value.GetRawText()));
        try
        {
            return merged.Deserialize<AgentConfig>(OtomoJson.Options) ?? throw OtomoException.Validation("invalid_patch", "The patch removes the whole config.");
        }
        catch (JsonException ex)
        {
            throw OtomoException.Validation("invalid_patch", $"The patched config is not valid: {ex.Message}");
        }
    }

    // ---------- jobs ----------

    private static async Task<Job> JobAsync(WorkspaceCall call, CancellationToken ct) =>
        Guid.TryParse(call.String("jobId"), out var id)
            ? await call.Service<JobManagementService>().FindAsync(id, ct)
            : throw OtomoException.Validation("invalid_arguments", "'jobId' must be a job's ID.");

    private static async Task<string> JobNameAsync(WorkspaceCall call, CancellationToken ct)
    {
        try
        {
            return (await JobAsync(call, ct)).Name;
        }
        catch (OtomoException)
        {
            return call.String("jobId") ?? "?";
        }
    }

    private static async Task<object> ListJobsAsync(WorkspaceCall call, CancellationToken ct)
    {
        var db = call.Service<OtomoDbContext>();
        var agentId = call.String("agent") is { Length: > 0 } ? (await AgentAsync(call, ct)).Id : (Guid?)null;
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.ArchivedAt == null && (agentId == null || j.AgentId == agentId))
            .OrderBy(j => j.Name).Take(MaxListed).ToListAsync(ct);
        var ids = jobs.Select(j => j.Id).ToList();
        var triggers = await db.JobTriggers.AsNoTracking().Where(t => ids.Contains(t.JobId)).ToListAsync(ct);
        var agents = await db.Agents.AsNoTracking().Select(a => new { a.Id, a.Slug }).ToDictionaryAsync(a => a.Id, a => a.Slug, ct);
        return new
        {
            jobs = jobs.Select(j => new
            {
                id = j.Id,
                name = j.Name,
                description = j.Description,
                agent = agents.GetValueOrDefault(j.AgentId),
                enabled = j.Enabled,
                promptTemplate = j.PromptTemplate,
                triggers = triggers.Where(t => t.JobId == j.Id)
                    .Select(t => new { kind = t.Kind.ToString(), cron = t.CronExpression, enabled = t.Enabled, nextFireAt = t.NextFireAt }).ToList(),
            }).ToList(),
        };
    }

    private static async Task<object> CreateJobAsync(WorkspaceCall call, CancellationToken ct)
    {
        var agent = await AgentAsync(call, ct);
        var jobs = call.Service<JobManagementService>();
        var settings = new JobSettings(
            agent.Id,
            call.RequiredString("name"),
            call.String("description"),
            call.RequiredString("promptTemplate"),
            Enum<JobThreadPolicy>(call, "threadPolicy") ?? JobThreadPolicy.NewThreadPerRun,
            null,
            null,
            Enum<JobConcurrencyPolicy>(call, "concurrencyPolicy") ?? JobConcurrencyPolicy.Skip,
            call.Int("maxAttempts") ?? 1,
            call.Int("timeoutMinutes") ?? 60,
            call.Bool("enabled") ?? true);
        var cron = call.String("cron");
        // Check the schedule before anything is saved, so a bad one creates no job (the trigger checks it again).
        if (cron is not null)
        {
            Otomo.Runtime.Jobs.CronSchedule.Parse(cron);
            if (call.String("timeZone") is { } zone && Otomo.Runtime.Jobs.CronSchedule.FindZone(zone) is null)
            {
                throw OtomoException.Validation("invalid_time_zone", $"There is no time zone '{zone}'.");
            }
        }
        var job = await jobs.CreateAsync(settings, ct);
        if (cron is not null)
        {
            await jobs.AddTriggerAsync(job.Id, new JobTriggerSettings(JobTriggerKind.Cron, cron, call.String("timeZone"), true), ct);
        }
        return new { id = job.Id, name = job.Name, agent = agent.Slug, enabled = job.Enabled, schedule = cron };
    }

    private static async Task<object> UpdateJobAsync(WorkspaceCall call, CancellationToken ct)
    {
        var job = await JobAsync(call, ct);
        var settings = new JobSettings(
            job.AgentId,
            call.String("name") ?? job.Name,
            call.String("description") ?? job.Description,
            call.String("promptTemplate") ?? job.PromptTemplate,
            job.ThreadPolicy,
            job.FixedThreadId,
            job.OutputTypeId,
            Enum<JobConcurrencyPolicy>(call, "concurrencyPolicy") ?? job.ConcurrencyPolicy,
            call.Int("maxAttempts") ?? job.MaxAttempts,
            call.Int("timeoutMinutes") ?? job.TimeoutMinutes,
            job.Enabled);
        var saved = await call.Service<JobManagementService>().UpdateAsync(job.Id, settings, job.ConcurrencyStamp, ct);
        return new { id = saved.Id, name = saved.Name, enabled = saved.Enabled };
    }

    private static async Task<object> SetJobEnabledAsync(WorkspaceCall call, CancellationToken ct)
    {
        var job = await JobAsync(call, ct);
        var enabled = call.Bool("enabled") ?? throw OtomoException.Validation("invalid_arguments", "'enabled' is required.");
        var saved = await call.Service<JobManagementService>().SetEnabledAsync(job.Id, enabled, ct);
        return new { id = saved.Id, name = saved.Name, enabled = saved.Enabled };
    }

    private static T? Enum<T>(WorkspaceCall call, string name) where T : struct, Enum =>
        call.String(name) is { } text
            ? System.Enum.TryParse<T>(text, ignoreCase: true, out var value) ? value : throw OtomoException.Validation("invalid_arguments", $"'{name}' has an unknown value.")
            : null;

    // ---------- skills ----------

    private static async Task<object> CreateSkillAsync(WorkspaceCall call, CancellationToken ct)
    {
        var skill = await call.Service<SkillService>().CreateAsync(call.RequiredString("name"), call.RequiredString("description"), call.String("body") ?? "", ct);
        return new { id = skill.Id, name = skill.Name, version = skill.Version };
    }

    private static async Task<object> UpdateSkillFileAsync(WorkspaceCall call, CancellationToken ct)
    {
        var key = call.RequiredString("skill");
        var db = call.Service<OtomoDbContext>();
        var skill = Guid.TryParse(key, out var id)
            ? await db.Skills.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct)
            : await db.Skills.AsNoTracking().FirstOrDefaultAsync(s => s.Name == key, ct);
        if (skill is null)
        {
            throw OtomoException.NotFound("skill_not_found", $"There is no skill '{key}'.");
        }
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(call.String("content") ?? ""));
        var saved = await call.Service<SkillService>().UpdateFileAsync(skill.Id, call.RequiredString("path"), content, ct);
        return new { id = saved.Id, name = saved.Name, version = saved.Version };
    }

    // ---------- knowledge ----------

    private static async Task<object> ListKnowledgeBasesAsync(WorkspaceCall call, CancellationToken ct)
    {
        var bases = await call.Service<OtomoDbContext>().KnowledgeBases.AsNoTracking().OrderBy(k => k.Name).Take(MaxListed).ToListAsync(ct);
        return new { knowledgeBases = bases.Select(k => new { id = k.Id, name = k.Name, description = k.Description, status = k.Status.ToString() }).ToList() };
    }

    private static async Task<object> CreateKnowledgeBaseAsync(WorkspaceCall call, CancellationToken ct)
    {
        var kb = await call.Service<KnowledgeService>().CreateBaseAsync(new KnowledgeBaseSettings(call.RequiredString("name"), call.String("description"), null, null, null, null), ct);
        return new { id = kb.Id, name = kb.Name };
    }

    // ---------- messages ----------

    private static async Task<object> SendMessageAsync(WorkspaceCall call, CancellationToken ct)
    {
        var agent = await AgentAsync(call, ct);
        var text = call.RequiredString("text");
        if (text.Length > ThreadService.MaxTextLength)
        {
            throw OtomoException.Validation("message_too_long", $"A message has at most {ThreadService.MaxTextLength} characters.");
        }
        if (call.Caller.AgentId is not { } callerId || call.Caller.RunId is not { } runId)
        {
            throw OtomoException.Validation("run_required", "send_message for users is the otomo MCP server's own tool.");
        }
        if (agent.Id == callerId)
        {
            throw OtomoException.Validation("invalid_arguments", "Send messages to other agents; you are already working on this.");
        }
        var db = call.Service<OtomoDbContext>();
        var caller = await db.Agents.AsNoTracking().FirstAsync(a => a.Id == callerId, ct);
        var time = call.Service<TimeProvider>();
        Guid threadId;
        if (call.String("threadId") is { Length: > 0 } threadText)
        {
            var thread = Guid.TryParse(threadText, out var t) ? await db.Threads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == t, ct) : null;
            if (thread is null || thread.AgentId != agent.Id)
            {
                throw OtomoException.NotFound("thread_not_found", $"{agent.Slug} has no thread '{threadText}'.");
            }
            threadId = thread.Id;
        }
        else
        {
            var thread = new AgentThread
            {
                Id = Guid.CreateVersion7(time.GetUtcNow()),
                AgentId = agent.Id,
                Title = DelegationToolProvider.Cut($"From {caller.Name}: {DelegationToolProvider.Cut(text.ReplaceLineEndings(" "), DelegateToAgentTool.TitleTaskChars)}", ThreadService.MaxTitleLength),
                Origin = ThreadOrigin.Delegation,
                ParentThreadId = call.Caller.ThreadId,
                CreatedAt = time.GetUtcNow(),
            };
            await ChildThreads.CreateAsync(call.Services, thread, ct);
            threadId = thread.Id;
        }
        var childRunId = Guid.CreateVersion7(time.GetUtcNow());
        var submission = new ThreadSubmission
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"{text}\n\n---\nMessage from {caller.Name} (@{caller.Slug}), who does not wait for an answer."),
            Mode = SubmissionMode.Queue,
            RunId = childRunId,
            ParentRunId = runId,
        };
        var requestId = "msg:" + Guid.CreateVersion7(time.GetUtcNow()).ToString("N");
        if (await ChildThreads.SubmitAsync(call.Services, threadId, requestId, submission, ct) is { } rejected)
        {
            throw OtomoException.Conflict("message_rejected", rejected);
        }
        return new { agent = agent.Slug, threadId, runId = childRunId };
    }
}

/// <summary>Offers the workspace-control tools to agents with <c>WorkspaceControl.Enabled</c> (spec 17 §5.3).</summary>
public sealed class WorkspaceControlToolProvider : IToolProvider
{
    private static readonly IReadOnlyList<IAgentTool> AgentTools = [.. WorkspaceControl.Tools.Select(t => new WorkspaceAgentTool(t))];

    public ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ValueTask.FromResult(ctx.Config.WorkspaceControl.Enabled ? AgentTools : []);
    }
}

/// <summary>
/// A workspace-control tool as an agent's tool: source <c>Workspace</c>, so every call asks (spec 15 §6.1 rule 2) and the
/// approval card shows the full arguments (the patch) and a summary. Calls that change the workspace are not rerun after a
/// crash (<c>Interrupted</c>).
/// </summary>
public sealed class WorkspaceAgentTool(WorkspaceTool tool) : IAgentTool, IApprovalSummary, IApprovalPreview, IApprovalExemption, IApprovalRefusal
{
    public ToolDescriptor Descriptor { get; } = new(
        tool.Name,
        tool.Exempt is null ? tool.Description + " The user approves every call." : tool.Description,
        tool.Schema,
        ToolSource.Workspace,
        tool.Risk,
        tool.Mutates ? ToolReplay.Interrupted : ToolReplay.Safe,
        ToolNeeds.None,
        args => DelegationToolProvider.StringArg(args, "agent") ?? DelegationToolProvider.StringArg(args, "name") ?? DelegationToolProvider.StringArg(args, "jobId"));

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        try
        {
            return ToolResult.Json(await tool.Run(Call(invocation), ct));
        }
        catch (OtomoException ex)
        {
            return ToolResult.Error(ex.ErrorCode, ex.Message);
        }
    }

    public async ValueTask<string?> SummarizeAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var caller = await invocation.Host.Services.GetRequiredService<OtomoDbContext>().Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == invocation.AgentId, ct);
        var what = await tool.Summarize(Call(invocation), ct);
        return caller is null ? what : $"{caller.Name} (@{caller.Slug}) wants to: {what}";
    }

    public async ValueTask<ApprovalPreview?> PreviewAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return tool.Preview is null ? null : await tool.Preview(Call(invocation), ct);
    }

    public async ValueTask<ToolResult?> RefuseAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return tool.Refuse is not null && await tool.Refuse(Call(invocation), ct) is { } refused ? ToolResult.Error(refused.Code, refused.Message) : null;
    }

    public async ValueTask<string?> ExemptAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return tool.Exempt is null ? null : await tool.Exempt(Call(invocation), ct);
    }

    private static WorkspaceCall Call(ToolInvocation invocation) =>
        new(invocation.Host.Services, WorkspaceCaller.ForAgent(invocation.AgentId, invocation.RunId, invocation.ThreadId) with { ToolCallId = invocation.ToolCallId },
            invocation.Arguments);
}
