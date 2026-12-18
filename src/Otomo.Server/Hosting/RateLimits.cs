using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Server.Api;
using Otomo.Server.Hosting;

namespace Otomo.Server;

/// <summary>Rate-limit policies (spec 03 §5.5).</summary>
public static class RateLimits
{
    /// <summary>Login, token, setup and pairing: per client IP, per minute.</summary>
    public const string Auth = "auth";

    /// <summary>Webhooks: per job, per minute (spec 16 §6.2).</summary>
    public const string Webhooks = "webhooks";

    public const int WebhookRequestsPerMinute = 60;

    internal static IServiceCollection AddOtomoRateLimits(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) => new ValueTask(
                Problems.Result(429, "rate_limited", "Too many requests", "Wait a minute and try again.").ExecuteAsync(context.HttpContext));
            options.AddPolicy(Auth, http =>
            {
                var limit = http.RequestServices.GetRequiredService<IOptions<OtomoServerOptions>>().Value.Auth.RateLimitPerMinute;
                return RateLimitPartition.GetFixedWindowLimiter(
                    http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
            options.AddPolicy(Webhooks, http => RateLimitPartition.GetFixedWindowLimiter(
                "hook:" + (http.Request.RouteValues["jobId"]?.ToString() ?? "unknown"),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = WebhookRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return services;
    }
}
