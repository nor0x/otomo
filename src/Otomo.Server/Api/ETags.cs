using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Otomo.Core;

namespace Otomo.Server.Api;

/// <summary>ETag / If-Match helpers for editable entities (spec 03 §5.2).</summary>
public static class ETags
{
    public static string For(int concurrencyStamp) => $"\"{concurrencyStamp}\"";

    public static void Set(HttpResponse response, int concurrencyStamp)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.ETag = For(concurrencyStamp);
    }

    /// <summary>
    /// Reads <c>If-Match</c>: missing → 428 <c>if_match_required</c>; not matching → 412 <c>concurrency_conflict</c>.
    /// Returns the stamp the client saw, to set as the original value before saving.
    /// </summary>
    public static int RequireIfMatch(HttpRequest request, int currentStamp)
    {
        ArgumentNullException.ThrowIfNull(request);
        var header = request.Headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            throw new OtomoException("if_match_required", "This request needs an If-Match header with the resource's ETag.", 428);
        }
        if (!EntityTagHeaderValue.TryParse(header, out var tag) || !int.TryParse(tag.Tag.AsSpan().Trim('"'), out var stamp))
        {
            throw OtomoException.Validation("invalid_if_match", "If-Match must be an ETag returned by the API.");
        }
        if (stamp != currentStamp)
        {
            throw new OtomoException("concurrency_conflict", "The resource was changed by someone else. Reload it and try again.", 412);
        }
        return stamp;
    }
}
