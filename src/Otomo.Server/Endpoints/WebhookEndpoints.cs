using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;
using Otomo.Server.Auth;

namespace Otomo.Server.Endpoints;

public sealed record WebhookAcceptedDto(Guid JobRunId, JobRunStatus Status);

/// <summary>
/// The webhook entry point (spec 16 §6.2, JB-06): <c>POST /api/hooks/{jobId}/{token}</c>, no user authentication. The token
/// is compared by its SHA-256 in constant time; unknown, disabled or archived jobs and triggers and wrong tokens all answer
/// the same <c>404</c>. At most 1 MB, 60 requests per minute per job; <c>X-Otomo-Delivery</c> is the occurrence key.
/// </summary>
internal static partial class WebhookEndpoints
{
    public const int MaxBodyBytes = 1024 * 1024;
    public const string DeliveryHeader = "X-Otomo-Delivery";
    public const int MaxDeliveryIdLength = 190;

    public static void MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/hooks/{jobId:guid}/{token}", ReceiveAsync)
            .WithTags("Jobs").WithName("Hooks_Receive")
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Webhooks)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .DisableAntiforgery()
            .Accepts<JsonElement>("application/json", "application/x-www-form-urlencoded", "multipart/form-data", "text/plain")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge).ProducesProblem(StatusCodes.Status429TooManyRequests);
    }

    private static async Task<Accepted<WebhookAcceptedDto>> ReceiveAsync(
        Guid jobId, string token, HttpRequest request, OtomoDbContext db, IJobService jobs, TimeProvider time, CancellationToken ct)
    {
        var trigger = await FindTriggerAsync(db, jobId, token, ct)
            ?? throw OtomoException.NotFound("not_found", "Not found.");
        var delivery = request.Headers[DeliveryHeader].ToString().Trim();
        if (delivery.Length > MaxDeliveryIdLength)
        {
            throw OtomoException.Validation("invalid_delivery_id", $"{DeliveryHeader} may have at most {MaxDeliveryIdLength} characters.");
        }
        var body = await ReadBodyAsync(request, ct);
        var payload = await ParseAsync(request, body, ct);
        var key = "webhook:" + (delivery.Length > 0 ? delivery : Guid.CreateVersion7(time.GetUtcNow()).ToString("N"));
        var input = new JobInput { Payload = payload, HasPayload = true }.ToJson();
        var run = await jobs.TriggerAsync(new JobOccurrence(trigger.JobId, JobTriggerKind.Webhook, key, input, trigger.Id), ct);
        return TypedResults.Accepted((string?)null, new WebhookAcceptedDto(run.Id, run.Status));
    }

    /// <summary>The enabled webhook trigger of an enabled job of this workspace whose token hash matches; null otherwise.</summary>
    private static async Task<JobTrigger?> FindTriggerAsync(OtomoDbContext db, Guid jobId, string token, CancellationToken ct)
    {
        var hash = AuthTokens.Hash(token ?? "");
        var candidates = await (from trigger in db.JobTriggers.AsNoTracking()
                                join job in db.Jobs on trigger.JobId equals job.Id
                                where trigger.JobId == jobId && trigger.Kind == JobTriggerKind.Webhook && trigger.Enabled
                                      && trigger.WebhookTokenHash != null && job.Enabled && job.ArchivedAt == null
                                select trigger).ToListAsync(ct);
        JobTrigger? match = null;
        foreach (var candidate in candidates)
        {
            // Every candidate is compared, in constant time.
            if (AuthTokens.FixedTimeEquals(candidate.WebhookTokenHash!, hash))
            {
                match ??= candidate;
            }
        }
        return match;
    }

    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            throw TooLarge();
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                throw TooLarge();
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>JSON as it is, form fields as an object (a repeated field becomes an array), anything else as a string.</summary>
    private static async Task<JsonNode?> ParseAsync(HttpRequest request, byte[] body, CancellationToken ct)
    {
        var type = MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ? media.MediaType.Value?.ToLowerInvariant() ?? "" : "";
        if (type == "application/json" || type.EndsWith("+json", StringComparison.Ordinal))
        {
            if (body.Length == 0)
            {
                return null;
            }
            try
            {
                return JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                throw OtomoException.Validation("invalid_payload", "The body is not valid JSON.");
            }
        }
        if (type == "application/x-www-form-urlencoded")
        {
            return Fields(QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body)).Select(f => (f.Key, f.Value.ToArray())));
        }
        if (type == "multipart/form-data")
        {
            // File parts are not part of the payload.
            request.Body = new MemoryStream(body);
            var form = await request.ReadFormAsync(ct);
            return Fields(form.Select(f => (f.Key, f.Value.ToArray())));
        }
        return JsonValue.Create(Encoding.UTF8.GetString(body));
    }

    private static JsonObject Fields(IEnumerable<(string Key, string?[] Values)> fields)
    {
        var result = new JsonObject();
        foreach (var (key, values) in fields)
        {
            result[key] = values.Length == 1 ? JsonValue.Create(values[0]) : new JsonArray([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);
        }
        return result;
    }

    private static OtomoException TooLarge() => new("payload_too_large", $"The body may have at most {MaxBodyBytes / 1024} KB.", 413);

    [GeneratedRegex(@"(/api/hooks/[^/?#\s""]+/)[^/?#\s""]+", RegexOptions.IgnoreCase)]
    private static partial Regex HookPath();

    /// <summary>The text with the token of every webhook URL replaced by <c>***</c> (for logs and traces).</summary>
    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains("/api/hooks/", StringComparison.OrdinalIgnoreCase) ? HookPath().Replace(text, "$1***") : text;
    }
}
