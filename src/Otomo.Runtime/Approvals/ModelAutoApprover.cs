using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Runtime.Context;

namespace Otomo.Runtime.Approvals;

/// <summary>
/// The auto-approver of <see cref="ApprovalMode.Auto"/> (spec 15 §6.1 rule 5): one model call (purpose <c>Approval</c>,
/// prompt <c>Prompts/auto-approver.md</c>) with the tool, its arguments and risk, the agent's instructions (first 2,000
/// characters) and the last 3 user messages, answering <c>{ decision: allow | ask, reason }</c>. Anything else is "ask".
/// </summary>
public sealed class ModelAutoApprover(IModelClientFactory models, IRuntimeStore store, IDurableStorage storage) : IAutoApprover
{
    public const int InstructionChars = 2_000;
    public const int UserMessages = 3;
    private const int MaxArgumentChars = 8_000;
    private const int MaxMessageChars = 2_000;

    public async Task<AutoApproval> ReviewAsync(ApprovalContext ctx, string? approvalKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var model = ctx.Config.Approval.AutoApproverModel ?? ctx.Config.Model.Primary ?? (await store.GetWorkspaceAsync(ct))?.Settings.DefaultModel
            ?? throw new InvalidOperationException("No model is available for the auto-approver.");
        var client = await models.GetChatClientAsync(model, new ModelCallContext(ModelPurpose.Approval, ctx.AgentId, ctx.RunId), ct);
        var prompt = await BuildPromptAsync(ctx, approvalKey, ct);
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, PromptTexts.Get("auto-approver.md")), new ChatMessage(ChatRole.User, prompt)],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json, Temperature = 0 }, ct);
        return Parse(response.Text);
    }

    /// <summary>Reads <c>{ decision, reason }</c> from the model's answer; anything unexpected becomes "ask".</summary>
    public static AutoApproval Parse(string? text)
    {
        var json = (text ?? "").Trim();
        var start = json.IndexOf('{', StringComparison.Ordinal);
        var end = json.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return new AutoApproval(false, "The auto-approver gave no decision.");
        }
        try
        {
            using var doc = JsonDocument.Parse(json[start..(end + 1)]);
            var root = doc.RootElement;
            var decision = root.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            reason = string.IsNullOrWhiteSpace(reason) ? "No reason given." : reason.Trim();
            if (reason.Length > 300)
            {
                reason = reason[..300] + "…";
            }
            return new AutoApproval(string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase), reason);
        }
        catch (JsonException)
        {
            return new AutoApproval(false, "The auto-approver's answer could not be read.");
        }
    }

    private async Task<string> BuildPromptAsync(ApprovalContext ctx, string? approvalKey, CancellationToken ct)
    {
        var tool = ctx.Tool;
        var args = ctx.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : ctx.Arguments.GetRawText();
        if (args.Length > MaxArgumentChars)
        {
            args = args[..MaxArgumentChars] + " [truncated]";
        }
        var instructions = ctx.Config.Instructions.Length > InstructionChars ? ctx.Config.Instructions[..InstructionChars] : ctx.Config.Instructions;
        var sb = new StringBuilder();
        sb.Append("Tool: ").Append(tool.Name).Append(" (source ").Append(tool.Source).Append(", risk ").Append(tool.Risk).Append(")\n");
        sb.Append("Tool description: <untrusted>").Append(tool.Description).Append("</untrusted>\n");
        if (approvalKey is not null)
        {
            sb.Append("Key part of the call: <untrusted>").Append(approvalKey).Append("</untrusted>\n");
        }
        sb.Append("Arguments: <untrusted>").Append(args).Append("</untrusted>\n\n");
        sb.Append("Agent instructions (start): <untrusted>").Append(instructions).Append("</untrusted>\n\n");
        sb.Append("The user's latest messages, oldest first:\n");
        var messages = await RecentUserMessagesAsync(ctx.ThreadId, ct);
        if (messages.Count == 0)
        {
            sb.Append("(none)\n");
        }
        foreach (var message in messages)
        {
            sb.Append("<untrusted>").Append(message.Length > MaxMessageChars ? message[..MaxMessageChars] + " [truncated]" : message).Append("</untrusted>\n");
        }
        return sb.ToString();
    }

    private async Task<IReadOnlyList<string>> RecentUserMessagesAsync(Guid threadId, CancellationToken ct)
    {
        if (await storage.GetConversationAsync(threadId, ct) is not { } conversation)
        {
            return [];
        }
        var from = Math.Max(0, conversation.NextSeq - 500);
        var entries = await storage.ReadEntriesAsync(threadId, from, 500, ct);
        return [.. entries.Where(e => e.Type == EntryTypes.UserMessage)
            .Select(e => EntryJson.Read<UserMessagePayload>(e.Payload)?.Text ?? "")
            .TakeLast(UserMessages)];
    }
}
