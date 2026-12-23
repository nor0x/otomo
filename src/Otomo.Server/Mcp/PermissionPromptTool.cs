using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.ExternalHarness;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.Tools;

namespace Otomo.Server.Mcp;

/// <summary>
/// <c>permission_prompt</c> (spec 08 §6.4, EH-08): Claude Code asks whether it may use a tool. The agent's approval policy
/// decides like for native calls (block lists first, every mode); "ask" becomes an approval request in the run's thread and
/// the call waits for the answer. The answer is the JSON shape Claude Code expects: <c>{"behavior":"allow","updatedInput":…}</c>
/// or <c>{"behavior":"deny","message":…}</c>, as the result's only content: one text block and no structured content, because
/// Claude Code rejects any other result ("Permission prompt tool returned an invalid result"). The tool's input is untrusted
/// (D16): it is shown, never acted on.
/// </summary>
internal static class PermissionPromptTool
{
    public static readonly OtomoMcpTool Tool = new(
        ExternalPermissions.ToolName,
        "For your CLI's permission prompts: asks otomo whether a tool may run. Answers {behavior: allow|deny}.",
        JsonElement.Parse(ExternalPermissions.Schema), ToolRisk.ReadOnly, ForAgents: true,
        async (call, ct) => AnswerOnly(await RunAsync(call, ct)))
    { Gated = false };

    /// <summary>The answer as one text block, without the structured content other tools get.</summary>
    internal static CallToolResult AnswerOnly(object answer) =>
        new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, OtomoJson.Options) }] };

    private static async Task<object> RunAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var toolName = call.String("tool_name");
        var input = call.Arguments.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i.Clone() : JsonSerializer.SerializeToElement(new { });
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return ExternalPermissions.Deny("The permission prompt names no tool.");
        }
        var services = call.Services;
        var db = services.GetRequiredService<OtomoDbContext>();
        var store = services.GetRequiredService<IRuntimeStore>();
        var agent = await store.GetAgentAsync(caller.Identity.AgentId, ct);
        var run = caller.RunId is { } runId ? await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) : null;
        if (agent is null || agent.HarnessKind != HarnessKind.ExternalCli || run is null)
        {
            return ExternalPermissions.Deny("otomo answers permission prompts only during a run of an external CLI agent.");
        }
        var useId = call.String("tool_use_id") is { Length: > 0 and <= 200 } id ? id : $"{toolName}:{input.GetRawText().GetHashCode(StringComparison.Ordinal):x8}";
        var storage = services.GetRequiredService<IDurableStorage>();

        // The same prompt again (the CLI retried after a restart): the earlier decision, or the request that is still open.
        var doc = await storage.GetStateDocAsync(run.Id, ExternalPermissions.Doc, ct);
        var prompts = EntryJson.Read<ExternalPermissionsDoc>(doc?.Value)?.Prompts ?? [];
        if (prompts.TryGetValue(useId, out var known))
        {
            if (known.Allowed is { } allowed)
            {
                return allowed ? ExternalPermissions.Allow(input) : ExternalPermissions.Deny(known.Message ?? "The user did not approve the call.");
            }
            if (known.RequestId is { } requestId && await RejoinAsync(services, db, requestId, ct) is { } rejoined)
            {
                return await DecideAsync(services, run.Id, useId, requestId, rejoined, input, ct);
            }
        }

        var config = (await store.GetAgentVersionAsync(agent.CurrentVersionId, ct))?.Config ?? new AgentConfig();
        var descriptor = ExternalPermissions.Describe(toolName);
        var allow = await storage.GetStateDocAsync(run.ThreadId, ThreadDocs.Approvals, ct);
        var context = new ApprovalContext(agent.Id, run.ThreadId, run.Id, config, descriptor, input, new CallerIdentity.Agent(agent.Id))
        {
            ThreadAllow = EntryJson.Read<ThreadApprovalsDoc>(allow?.Value)?.Allow ?? [],
        };
        var decision = await services.GetRequiredService<IApprovalGate>().EvaluateAsync(context, ct);
        switch (decision)
        {
            case GateDecision.Allow:
                return ExternalPermissions.Allow(input);
            case GateDecision.Deny deny:
                return ExternalPermissions.Deny($"Denied by the agent's approval policy in otomo: {deny.Reason}");
        }

        var toolCallId = await db.ToolCalls.AsNoTracking().Where(c => c.RunId == run.Id && c.ProviderCallId == useId).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
        var payload = new ApprovalPayload
        {
            ToolName = descriptor.Name,
            ToolSource = descriptor.Source,
            Arguments = input,
            ApprovalKey = descriptor.KeyOf(input),
            Risk = descriptor.Risk.ToString(),
            Reason = decision.Reason,
            // Only this call's key (spec 15 §6.4): remembering `git status` must not allow every shell command.
            RememberPatterns = [.. ApprovalMatcher.ExactPatterns(descriptor.Name, descriptor.KeyOf(input), descriptor.KeyKind)],
        };
        var timeout = config.Approval.TimeoutMinutes > 0 ? TimeSpan.FromMinutes(config.Approval.TimeoutMinutes) : OtomoMcpServer.InputTimeout;
        Guid created = Guid.Empty;
        var answer = await services.GetRequiredService<InProcessInputs>().AskAsync(
            new InputRequestDraft(agent.Id, agent.Name, run.ThreadId, run.Id, toolCallId, InputRequestKind.Approval, payload, null, null), timeout,
            (tx, requestId) =>
            {
                created = requestId;
                prompts[useId] = new ExternalPermission(requestId, null, null);
                tx.SetStateDoc(run.Id, ExternalPermissions.Doc, new ExternalPermissionsDoc(prompts), doc?.Version ?? 0);
            }, ct);
        return await DecideAsync(services, run.Id, useId, created, answer, input, ct);
    }

    /// <summary>Waits again for an open request of this prompt; null when it is no longer pending.</summary>
    private static async Task<InputAnswer?> RejoinAsync(IServiceProvider services, OtomoDbContext db, Guid requestId, CancellationToken ct)
    {
        var request = await db.InputRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null)
        {
            return null;
        }
        if (request.Status != InputRequestStatus.Pending)
        {
            return request.Response is { } response
                ? new InputAnswer(response, request.Status == InputRequestStatus.Answered ? InputAnsweredBy.User : InputAnsweredBy.Cancelled, request.AnsweredByUserId)
                : null;
        }
        return await services.GetRequiredService<InProcessInputs>().RejoinAsync(
            new InputRequestRef(request.Id, request.AgentId, request.ThreadId, request.RunId), request.ExpiresAt, ct)
            ?? new InputAnswer(JsonSerializer.SerializeToElement(new { ended = "Expired" }), InputAnsweredBy.Timeout, null);
    }

    /// <summary>Turns the answer into the CLI's allow/deny and remembers it for a repeated prompt.</summary>
    private static async Task<object> DecideAsync(IServiceProvider services, Guid runId, string useId, Guid requestId, InputAnswer? answer, JsonElement input, CancellationToken ct)
    {
        var response = answer is { AnsweredBy: InputAnsweredBy.User } ? answer.Response.Deserialize<ApprovalResponse>(OtomoJson.Options) : null;
        var allowed = response?.Decision == ApprovalChoice.Approve;
        var message = allowed ? null
            : answer is null || answer.AnsweredBy == InputAnsweredBy.Timeout ? "The approval request in otomo expired."
            : response is null ? InputRequestCommits.DismissedMessage
            : string.IsNullOrWhiteSpace(response.Note) ? "The user did not approve the call in otomo."
            : $"The user did not approve the call in otomo: {response.Note}";
        var harness = services.GetRequiredService<DurableHarness>();
        var storage = services.GetRequiredService<IDurableStorage>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var doc = await storage.GetStateDocAsync(runId, ExternalPermissions.Doc, ct);
            var prompts = EntryJson.Read<ExternalPermissionsDoc>(doc?.Value)?.Prompts ?? [];
            prompts[useId] = new ExternalPermission(requestId, allowed, message);
            try
            {
                await harness.CommitAsync(tx => tx.SetStateDoc(runId, ExternalPermissions.Doc, new ExternalPermissionsDoc(prompts), doc?.Version ?? 0), ct);
                break;
            }
            catch (DurableCommitException)
            {
                // Another prompt of the run wrote the doc meanwhile: read it again.
            }
        }
        return allowed ? ExternalPermissions.Allow(input) : ExternalPermissions.Deny(message!);
    }
}
