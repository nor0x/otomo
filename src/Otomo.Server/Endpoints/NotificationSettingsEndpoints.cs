using System.Buffers.Text;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Notifications;

namespace Otomo.Server.Endpoints;

public sealed record VapidPublicKeyDto(string PublicKey);

public sealed record PushSubscriptionKeys([property: Required, StringLength(200)] string P256dh, [property: Required, StringLength(100)] string Auth);

/// <summary>A browser's <c>PushSubscription.toJSON()</c>.</summary>
public sealed record CreatePushSubscription([property: Required, StringLength(2000)] string Endpoint, [property: Required] PushSubscriptionKeys Keys, Guid? DeviceId = null);

public sealed record PushSubscriptionDto(Guid Id, string Endpoint, DateTimeOffset CreatedAt);

public sealed record NotificationTestDto(IReadOnlyList<ChannelResult> Results);

/// <summary>Web Push subscriptions and notification settings (spec 15 §5.2, HL-07).</summary>
internal static class NotificationSettingsEndpoints
{
    public static void MapNotificationSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/push/vapid-public-key", VapidKeyAsync).WithTags("Notifications").WithName("Push_VapidPublicKey");
        var push = app.MapGroup("/api/push-subscriptions").WithTags("Notifications");
        push.MapPost("/", SubscribeAsync).WithValidation().WithName("Push_Subscribe").ProducesProblem(StatusCodes.Status400BadRequest);
        push.MapDelete("/{id:guid}", UnsubscribeAsync).WithName("Push_Unsubscribe").ProducesProblem(StatusCodes.Status404NotFound);

        var settings = app.MapGroup("/api/notification-settings").WithTags("Notifications");
        settings.MapGet("/", GetAsync).WithName("NotificationSettings_Get");
        settings.MapPut("/", SaveAsync).WithName("NotificationSettings_Save")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        settings.MapPost("/test", TestAsync).WithName("NotificationSettings_Test");
    }

    private static async Task<Ok<VapidPublicKeyDto>> VapidKeyAsync(VapidKeyStore keys, CancellationToken ct) =>
        TypedResults.Ok(new VapidPublicKeyDto((await keys.GetAsync(ct)).PublicKey));

    private static async Task<Created<PushSubscriptionDto>> SubscribeAsync(CreatePushSubscription request, ClaimsPrincipal user, OtomoDbContext db, CancellationToken ct)
    {
        var userId = RequireUser(user);
        if (!Uri.TryCreate(request.Endpoint, UriKind.Absolute, out var endpoint) || !(endpoint.Scheme == "https" || (endpoint.Scheme == "http" && endpoint.IsLoopback)))
        {
            throw OtomoException.Validation("invalid_subscription", "The push endpoint must be an https URL.");
        }
        try
        {
            var p256dh = Base64Url.DecodeFromChars(request.Keys.P256dh);
            var auth = Base64Url.DecodeFromChars(request.Keys.Auth);
            if (p256dh.Length != 65 || p256dh[0] != 0x04 || auth.Length < 16)
            {
                throw new FormatException();
            }
        }
        catch (FormatException)
        {
            throw OtomoException.Validation("invalid_subscription", "The push subscription keys are not valid.");
        }
        var row = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Endpoint == request.Endpoint, ct);
        if (row is null)
        {
            row = new PushSubscription { Endpoint = request.Endpoint, Kind = PushSubscriptionKind.WebPush };
            db.PushSubscriptions.Add(row);
        }
        row.UserId = userId;
        row.DeviceId = request.DeviceId;
        row.P256dh = request.Keys.P256dh;
        row.Auth = request.Keys.Auth;
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/push-subscriptions/{row.Id}", new PushSubscriptionDto(row.Id, row.Endpoint, row.CreatedAt));
    }

    private static async Task<NoContent> UnsubscribeAsync(Guid id, ClaimsPrincipal user, OtomoDbContext db, CancellationToken ct)
    {
        var userId = RequireUser(user);
        var row = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId, ct)
            ?? throw OtomoException.NotFound("push_subscription_not_found", "The push subscription does not exist.");
        db.PushSubscriptions.Remove(row);
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<NotificationSettingsDto>> GetAsync(ClaimsPrincipal user, NotificationSettingsStore store, HttpResponse response, CancellationToken ct)
    {
        var (settings, _) = await store.LoadAsync(RequireUser(user), ct);
        ETags.Set(response, NotificationSettingsStore.Stamp(settings));
        return TypedResults.Ok(NotificationSettingsStore.ToDto(settings));
    }

    /// <summary>URLs and tokens are write-only: the response shows only hints (spec 15 §8).</summary>
    private static async Task<Ok<NotificationSettingsDto>> SaveAsync(
        SaveNotificationSettings request, ClaimsPrincipal user, NotificationSettingsStore store, HttpRequest http, HttpResponse response, CancellationToken ct)
    {
        var userId = RequireUser(user);
        var (current, _) = await store.LoadAsync(userId, ct);
        ETags.RequireIfMatch(http, NotificationSettingsStore.Stamp(current));
        var saved = await store.SaveAsync(userId, request, ct);
        ETags.Set(response, NotificationSettingsStore.Stamp(saved));
        return TypedResults.Ok(NotificationSettingsStore.ToDto(saved));
    }

    /// <summary>Sends a test notification on every enabled channel and returns the outcome per channel.</summary>
    private static async Task<Ok<NotificationTestDto>> TestAsync(
        ClaimsPrincipal user, NotificationSettingsStore store, NotificationSender sender, TimeProvider time, CancellationToken ct)
    {
        var userId = RequireUser(user);
        var (settings, _) = await store.LoadAsync(userId, ct);
        var message = new OutgoingNotification(Guid.CreateVersion7(), NotificationKind.System, "Test notification", "Notifications from otomo reach you here.", "/settings/notifications", null, time.GetUtcNow());
        return TypedResults.Ok(new NotificationTestDto(await sender.SendAsync(userId, settings, message, ct)));
    }

    private static Guid RequireUser(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw new OtomoException("user_required", "This needs a signed-in user.", StatusCodes.Status403Forbidden);
}
