using System.Buffers.Text;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Hosting;

namespace Otomo.Server.Endpoints;

internal static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var devices = app.MapGroup("/api/devices").WithTags("Devices");
        devices.MapPost("/pairing", StartPairing).WithName("Devices_StartPairing").ProducesProblem(StatusCodes.Status403Forbidden);
        devices.MapPost("/pair", PairAsync)
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth).WithValidation()
            .WithName("Devices_Pair").ProducesProblem(StatusCodes.Status400BadRequest);
        devices.MapGet("", ListAsync).WithName("Devices_List");
        devices.MapDelete("/{id:guid}", RevokeAsync).WithName("Devices_Revoke").ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>
    /// A pairing code lets a new device sign in as the owner, so it needs a fresh authentication (D35, D56):
    /// <c>403 reauthentication_required</c> unless the password was confirmed in the last 10 minutes (embedded mode always is).
    /// </summary>
    private static Ok<PairingDto> StartPairing(HttpContext http, PairingService pairing, Reauthentication reauthentication, IOptions<OtomoServerOptions> options)
    {
        var userId = http.User.GetUserId() ?? throw new OtomoException("unauthenticated", "Sign in first.", 401);
        reauthentication.Require(http.User);
        var code = pairing.Create(userId);
        var baseUrl = string.IsNullOrWhiteSpace(options.Value.PublicBaseUrl)
            ? $"{http.Request.Scheme}://{http.Request.Host}"
            : options.Value.PublicBaseUrl.TrimEnd('/');
        var qr = $"otomo://pair?url={Base64Url.EncodeToString(Encoding.UTF8.GetBytes(baseUrl))}&code={code.Code}";
        return TypedResults.Ok(new PairingDto(code.Code, code.ExpiresAt, qr));
    }

    private static async Task<Ok<DeviceTokenDto>> PairAsync(PairRequest request, PairingService pairing, OtomoDbContext db, CancellationToken ct)
    {
        var userId = pairing.Redeem(request.Code) ?? throw OtomoException.Validation("invalid_code", "The pairing code is wrong or has expired.");
        return TypedResults.Ok(await CreateDeviceAsync(db, userId, request.DeviceName, request.Platform, ct));
    }

    /// <summary>The user's devices, newest first; <paramref name="revoked"/> keeps only revoked (true) or active (false) ones.</summary>
    private static async Task<Ok<CursorPage<DeviceDto>>> ListAsync(
        HttpContext http, OtomoDbContext db, int? limit, string? cursor, bool? revoked, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var userId = http.User.GetUserId();
        var current = http.User.GetDeviceId();
        var query = db.Devices.AsNoTracking().Where(d => d.UserId == userId);
        if (revoked is { } wantRevoked)
        {
            query = wantRevoked ? query.Where(d => d.RevokedAt != null) : query.Where(d => d.RevokedAt == null);
        }
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(d => d.CreatedAt < afterTime || (d.CreatedAt == afterTime && d.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(page.Limit + 1).ToListAsync(ct);
        return TypedResults.Ok(page.ToPage(rows, d => Cursor.From(d.CreatedAt, d.Id),
            d => new DeviceDto(d.Id, d.Name, d.Platform, d.CreatedAt, d.LastSeenAt, d.RevokedAt, d.Id == current)));
    }

    private static async Task<NoContent> RevokeAsync(Guid id, HttpContext http, OtomoDbContext db, TimeProvider time, CancellationToken ct)
    {
        var userId = http.User.GetUserId();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == id && d.UserId == userId, ct)
            ?? throw OtomoException.NotFound("device_not_found", "The device does not exist.");
        device.RevokedAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>Creates a device and returns its token; the token is shown only this once.</summary>
    internal static async Task<DeviceTokenDto> CreateDeviceAsync(OtomoDbContext db, Guid userId, string name, DevicePlatform platform, CancellationToken ct)
    {
        var token = AuthTokens.Generate(OtomoAuth.DeviceTokenPrefix);
        var device = new Device { UserId = userId, Name = name.Trim(), Platform = platform, TokenHash = AuthTokens.Hash(token) };
        db.Devices.Add(device);
        await db.SaveChangesAsync(ct);
        return new DeviceTokenDto(device.Id, token);
    }
}
