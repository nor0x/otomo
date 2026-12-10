using Microsoft.AspNetCore.Http;
using Otomo.Persistence;
using Otomo.Server.Api;

namespace Otomo.Server.Auth;

/// <summary>
/// Before the owner exists, every <c>/api</c> route except <c>/api/meta</c> and <c>/api/setup</c> answers
/// 403 <c>setup_required</c> (spec 03 §5.5).
/// </summary>
internal sealed class SetupGateMiddleware(RequestDelegate next, SetupState state)
{
    public async Task InvokeAsync(HttpContext context, OtomoDbContext db)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api")
            && !path.StartsWithSegments("/api/meta")
            && !path.StartsWithSegments("/api/setup")
            && await state.NeedsSetupAsync(db, context.RequestAborted))
        {
            await Problems.Result(403, "setup_required", "Setup required", "Create the owner account first.").ExecuteAsync(context);
            return;
        }
        await next(context);
    }
}

/// <summary>
/// Requests with unsafe methods that do not use a bearer token must carry <c>X-Otomo-Client</c> (spec 03 §5.5).
/// Browsers cannot add that header cross-site without a CORS preflight, which unknown origins fail.
/// </summary>
internal sealed class CsrfHeaderMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Otomo-Client";

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments("/api")
            && !request.Path.StartsWithSegments("/api/hooks")
            && !HttpMethods.IsGet(request.Method)
            && !HttpMethods.IsHead(request.Method)
            && !HttpMethods.IsOptions(request.Method)
            && AuthTokens.GetBearerToken(context) is null
            && !request.Headers.ContainsKey(HeaderName))
        {
            await Problems.Result(400, "csrf_header_missing", "Missing client header",
                $"Requests from browsers must send the {HeaderName} header.").ExecuteAsync(context);
            return;
        }
        await next(context);
    }
}
