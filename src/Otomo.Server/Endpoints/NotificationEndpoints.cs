using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;

namespace Otomo.Server.Endpoints;

public sealed record NotificationDto(Guid Id, NotificationKind Kind, string Title, string Body, string Route, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);

/// <summary>A page of the user's notifications and how many are unread (for the bell's badge).</summary>
public sealed record NotificationPageDto(IReadOnlyList<NotificationDto> Items, string? NextCursor, int UnreadCount);

/// <summary>The current user's notifications: the notification center (spec 15 §5.2, §7).</summary>
internal static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var notifications = app.MapGroup("/api/notifications").WithTags("Notifications");
        notifications.MapGet("/", ListAsync).WithName("Notifications_List").ProducesProblem(StatusCodes.Status400BadRequest);
        notifications.MapPost("/{id:guid}/read", ReadAsync).WithName("Notifications_Read").ProducesProblem(StatusCodes.Status404NotFound);
        notifications.MapPost("/read-all", ReadAllAsync).WithName("Notifications_ReadAll");
    }

    private static async Task<Ok<NotificationPageDto>> ListAsync(
        bool? unread, int? limit, string? cursor, ClaimsPrincipal user, OtomoDbContext db, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var userId = RequireUser(user);
        var mine = db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        var query = unread == true ? mine.Where(n => n.ReadAt == null) : mine;
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(n => n.CreatedAt < afterTime || (n.CreatedAt == afterTime && n.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).Take(page.Limit + 1).ToListAsync(ct);
        var result = page.ToPage(rows, n => Cursor.From(n.CreatedAt, n.Id), n => new NotificationDto(n.Id, n.Kind, n.Title, n.Body, n.Route, n.CreatedAt, n.ReadAt));
        var unreadCount = await mine.CountAsync(n => n.ReadAt == null, ct);
        return TypedResults.Ok(new NotificationPageDto(result.Items, result.NextCursor, unreadCount));
    }

    private static async Task<NoContent> ReadAsync(Guid id, ClaimsPrincipal user, OtomoDbContext db, TimeProvider time, CancellationToken ct)
    {
        var userId = RequireUser(user);
        var row = await db.Notifications.FirstOrDefaultAsync(n => n.Id == id && n.UserId == userId, ct)
            ?? throw OtomoException.NotFound("notification_not_found", "The notification does not exist.");
        row.ReadAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> ReadAllAsync(ClaimsPrincipal user, OtomoDbContext db, TimeProvider time, CancellationToken ct)
    {
        var userId = RequireUser(user);
        var now = time.GetUtcNow();
        var rows = await db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.ReadAt = now;
        }
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    private static Guid RequireUser(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw new OtomoException("user_required", "This needs a signed-in user.", StatusCodes.Status403Forbidden);
}
