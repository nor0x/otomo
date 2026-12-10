using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Server.Api;

namespace Otomo.Server.Tests;

/// <summary>
/// Adds <c>/api/test/*</c> behind the whole pipeline (after endpoint routing found no match), so the real
/// exception handler, auth and setup gate apply. Used to check error shapes no M0 endpoint produces yet.
/// </summary>
internal sealed class ThrowingEndpointsStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        next(app);
        app.Run(context =>
        {
            switch (context.Request.Path.Value)
            {
                case "/api/test/concurrency":
                    throw new DbUpdateConcurrencyException("stale");
                case "/api/test/if-match":
                    ETags.RequireIfMatch(context.Request, currentStamp: 3);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return Task.CompletedTask;
                case "/api/test/conflict":
                    throw OtomoException.Conflict("name_taken", "That name is taken.");
                case "/api/test/crash":
                    throw new InvalidOperationException("secret internal detail");
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
            }
        });
    };
}
