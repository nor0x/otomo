using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Inputs;
using Otomo.Persistence;
using Otomo.Server.Orchestration;

namespace Otomo.Server.Preferences;

/// <summary>
/// <c>get_layout</c> and <c>update_layout</c> (spec 20 §6.2, ST-05): the workspace-control tools on the <c>layout</c>
/// preference, the only preference agents can change (spec 20 §8). An agent's call works on the workspace owner's layout
/// and always asks (tool source <c>Workspace</c>, spec 15 §6.1 rule 2); its approval card shows the layout before and after
/// (D34). A user on <c>/mcp</c> works on their own layout without approval. The patch is a JSON merge patch; the result
/// is validated against layout.schema.json, and a document that does not match is a tool error with the schema paths.
/// </summary>
public static class LayoutControl
{
    public static string UpdateDescription { get; } =
        "Changes the user's layout (the rail: order of its agents, expanded or not, and its shortcuts; the room's options; " +
        "the widgets of the board below the room) with a JSON merge patch (RFC 7386) on the layout document (version 2): " +
        "objects merge key by key, null removes a key, and an array is replaced as a whole (send the full `home.widgets`, " +
        "`rail.agentIds` or `rail.shortcuts` list). Call get_layout first. " +
        "The result must match this JSON Schema: " + Minified(PreferenceSchemas.SchemaText(PreferenceSchemas.Layout));

    /// <summary>The user whose layout the call reads or changes.</summary>
    private static async Task<Guid> TargetAsync(WorkspaceCall call, CancellationToken ct) =>
        call.Caller.UserId ?? await call.Service<PreferenceService>().OwnerIdAsync(ct);

    public static async Task<object> GetAsync(WorkspaceCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var stored = await call.Service<PreferenceService>().GetAsync(await TargetAsync(call, ct), PreferenceSchemas.Layout, ct);
        return new
        {
            layout = stored.Value,
            isDefault = stored.IsDefault,
            schema = JsonElement.Parse(PreferenceSchemas.SchemaText(PreferenceSchemas.Layout)),
        };
    }

    public static async Task<object> UpdateAsync(WorkspaceCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var userId = await TargetAsync(call, ct);
        var service = call.Service<PreferenceService>();
        var current = await service.GetAsync(userId, PreferenceSchemas.Layout, ct);
        var after = Apply(current.Value, Patch(call));
        // The stamp read above: a change by the user in between is a conflict, never overwritten.
        var saved = await service.SaveAsync(userId, PreferenceSchemas.Layout, after, current.Stamp, ct);
        return new { saved = true, layout = saved.Value };
    }

    public static async Task<string> SummarizeAsync(WorkspaceCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var userId = await TargetAsync(call, ct);
        var name = await call.Service<OtomoDbContext>().Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
        var what = $"Change the layout (rail, room and board) of {name ?? "the workspace owner"}.";
        try
        {
            var current = await call.Service<PreferenceService>().GetAsync(userId, PreferenceSchemas.Layout, ct);
            PreferenceSchemas.RequireValid(PreferenceSchemas.Layout, Apply(current.Value, Patch(call)));
            return what;
        }
        catch (OtomoException ex)
        {
            return $"{what} The patch does not work and the call will fail: {ex.Message}";
        }
    }

    public static async Task<ApprovalPreview?> PreviewAsync(WorkspaceCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            var current = await call.Service<PreferenceService>().GetAsync(await TargetAsync(call, ct), PreferenceSchemas.Layout, ct);
            return new ApprovalPreview(PreferenceSchemas.Layout, current.Value, Apply(current.Value, Patch(call)));
        }
        catch (OtomoException)
        {
            return null;
        }
    }

    private static JsonElement Patch(WorkspaceCall call) =>
        call.Element("patch") is { ValueKind: JsonValueKind.Object } patch
            ? patch
            : throw OtomoException.Validation("invalid_patch", "'patch' must be an object (a JSON merge patch on the layout document).");

    /// <summary>The layout with the merge patch applied (not validated yet).</summary>
    public static JsonElement Apply(JsonElement layout, JsonElement patch)
    {
        var merged = JsonMergePatch.Apply(JsonNode.Parse(layout.GetRawText()), JsonNode.Parse(patch.GetRawText()));
        return merged is null ? JsonElement.Parse("null") : JsonElement.Parse(merged.ToJsonString());
    }

    private static string Minified(string json) => JsonSerializer.Serialize(JsonElement.Parse(json));
}
