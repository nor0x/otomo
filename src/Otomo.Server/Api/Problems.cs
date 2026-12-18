using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;

namespace Otomo.Server.Api;

/// <summary>Problem Details with an <c>errorCode</c> extension (spec 03 §5.2).</summary>
public static class Problems
{
    public static string DefaultCode(int status) => status switch
    {
        400 => "bad_request",
        401 => "unauthenticated",
        403 => "forbidden",
        404 => "not_found",
        405 => "method_not_allowed",
        409 => "conflict",
        412 => "concurrency_conflict",
        413 => "payload_too_large",
        415 => "unsupported_media_type",
        422 => "unprocessable",
        428 => "if_match_required",
        429 => "rate_limited",
        503 => "unavailable",
        >= 500 => "internal_error",
        _ => "http_error",
    };

    /// <summary>Adds <c>errorCode</c> (when missing) and <c>traceId</c> to every problem the framework writes.</summary>
    public static void Customize(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var problem = context.ProblemDetails;
        var status = problem.Status ?? context.HttpContext.Response.StatusCode;
        problem.Extensions.TryAdd("errorCode", DefaultCode(status));
        problem.Extensions.TryAdd("traceId", Activity.Current?.Id ?? context.HttpContext.TraceIdentifier);
    }

    public static IResult Result(int status, string errorCode, string title, string? detail = null, IDictionary<string, string[]>? errors = null)
    {
        var extensions = new Dictionary<string, object?> { ["errorCode"] = errorCode };
        if (errors is not null)
        {
            return TypedResults.ValidationProblem(errors, detail, title: title, extensions: extensions);
        }
        return TypedResults.Problem(detail, statusCode: status, title: title, extensions: extensions);
    }
}

/// <summary>Maps exceptions to Problem Details (spec 03 §6, item 5).</summary>
internal sealed class OtomoExceptionHandler(IProblemDetailsService problems, ILogger<OtomoExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, code, title, detail, extensions) = exception switch
        {
            OtomoException e => (e.StatusCode, e.ErrorCode, TitleFor(e.StatusCode), e.Message, e.Details),
            DbUpdateConcurrencyException => (412, "concurrency_conflict", "Precondition Failed",
                "The resource was changed by someone else. Reload it and try again.", null),
            BadHttpRequestException { StatusCode: 413 } => (413, "payload_too_large", "Payload Too Large", "The request body is too large.", null),
            BadHttpRequestException bad => (bad.StatusCode, Problems.DefaultCode(bad.StatusCode), TitleFor(bad.StatusCode), bad.Message, null),
            _ => (500, "internal_error", "Internal Server Error", "An unexpected error occurred.", (IDictionary<string, object?>?)null),
        };
        if (status >= 500)
        {
            // A webhook URL carries its token: never log it (spec 16 §8).
            logger.LogError(exception, "Unhandled exception for {Method} {Path}", httpContext.Request.Method,
                Endpoints.WebhookEndpoints.Redact(httpContext.Request.Path.ToString()));
        }

        httpContext.Response.StatusCode = status;
        var problem = new ProblemDetails { Status = status, Title = title, Detail = detail };
        problem.Extensions["errorCode"] = code;
        if (extensions is not null)
        {
            foreach (var (key, value) in extensions)
            {
                problem.Extensions[key] = value;
            }
        }
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = httpContext, ProblemDetails = problem, Exception = exception });
    }

    private static string TitleFor(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        412 => "Precondition Failed",
        413 => "Payload Too Large",
        422 => "Unprocessable Entity",
        428 => "Precondition Required",
        429 => "Too Many Requests",
        503 => "Service Unavailable",
        _ => "Error",
    };
}
