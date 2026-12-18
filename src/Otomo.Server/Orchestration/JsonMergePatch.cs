using System.Text.Json.Nodes;

namespace Otomo.Server.Orchestration;

/// <summary>
/// JSON merge patch (RFC 7386): objects merge key by key, <c>null</c> removes a key, anything else replaces. Keys match the
/// target's keys ignoring case (<c>Approval</c> patches <c>approval</c>), like the case-insensitive JSON options of the API.
/// </summary>
public static class JsonMergePatch
{
    public static JsonNode? Apply(JsonNode? target, JsonNode? patch)
    {
        if (patch is not JsonObject patchObject)
        {
            return patch?.DeepClone();
        }
        var result = target is JsonObject targetObject ? (JsonObject)targetObject.DeepClone() : [];
        foreach (var (key, value) in patchObject)
        {
            var existing = result.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) ?? key;
            if (value is null)
            {
                result.Remove(existing);
            }
            else
            {
                result[existing] = Apply(result[existing], value);
            }
        }
        return result;
    }
}
