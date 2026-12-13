using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>An error answered as <see cref="SandboxdError"/> with <see cref="Status"/>.</summary>
public sealed class SandboxdException : Exception
{
    public SandboxdException(int status, string errorCode, string message) : base(message)
    {
        Status = status;
        ErrorCode = errorCode;
    }

    public SandboxdException() : this(500, "internal_error", "An unexpected error occurred.") { }

    public SandboxdException(string message) : this(500, "internal_error", message) { }

    public SandboxdException(string message, Exception innerException) : base(message, innerException)
    {
        Status = 500;
        ErrorCode = "internal_error";
    }

    public int Status { get; }
    public string ErrorCode { get; }

    public static SandboxdException BadRequest(string code, string message) => new(400, code, message);

    public static SandboxdException NotFound(string code, string message) => new(404, code, message);

    public static SandboxdException Conflict(string code, string message) => new(409, code, message);
}

internal static class Http
{
    public static T Service<T>(this HttpContext context) where T : notnull => context.RequestServices.GetRequiredService<T>();

    public static string Route(this HttpContext context, string name) =>
        context.Request.RouteValues[name] as string ?? throw SandboxdException.BadRequest("invalid_request", $"'{name}' is missing.");

    public static Task WriteJsonAsync<T>(HttpContext context, T value, JsonTypeInfo<T> type, int status = 200)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(value, type, contentType: null, context.RequestAborted);
    }

    public static Task WriteErrorAsync(HttpContext context, int status, string code, string message) =>
        WriteJsonAsync(context, new SandboxdError(code, message), SandboxdJsonContext.Default.SandboxdError, status);

    public static async Task<T> ReadJsonAsync<T>(HttpContext context, JsonTypeInfo<T> type)
    {
        try
        {
            return await context.Request.ReadFromJsonAsync(type, context.RequestAborted)
                ?? throw SandboxdException.BadRequest("invalid_request", "The request body is empty.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw SandboxdException.BadRequest("invalid_request", "The request body is not valid JSON: " + ex.Message);
        }
        catch (InvalidOperationException ex) when (!context.Request.HasJsonContentType())
        {
            throw SandboxdException.BadRequest("invalid_request", ex.Message);
        }
    }

    public static string? Query(HttpContext context, string name) =>
        context.Request.Query.TryGetValue(name, out var v) && v.Count > 0 && !string.IsNullOrEmpty(v[0]) ? v[0] : null;

    public static string RequiredQuery(HttpContext context, string name) =>
        Query(context, name) ?? throw SandboxdException.BadRequest("invalid_request", $"The query parameter '{name}' is required.");

    public static long QueryLong(HttpContext context, string name, long fallback)
    {
        var value = Query(context, name);
        if (value is null)
        {
            return fallback;
        }
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0
            ? n
            : throw SandboxdException.BadRequest("invalid_request", $"'{name}' must be a non-negative integer.");
    }

    public static bool QueryBool(HttpContext context, string name) =>
        Query(context, name) is { } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Requires <c>Authorization: Bearer &lt;token&gt;</c> on every request of the API listener and maps
/// <see cref="SandboxdException"/>s to error responses. The token is compared in constant time and never logged.
/// </summary>
internal sealed class TokenAuthMiddleware(RequestDelegate next, SandboxdToken token, ILogger<TokenAuthMiddleware> log)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!token.Matches(context.Request.Headers.Authorization.ToString()))
        {
            await Http.WriteErrorAsync(context, 401, "unauthenticated", "A valid sandboxd token is required.");
            return;
        }
        try
        {
            await next(context);
        }
        catch (SandboxdException ex) when (!context.Response.HasStarted)
        {
            await Http.WriteErrorAsync(context, ex.Status, ex.ErrorCode, ex.Message);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !context.Response.HasStarted)
        {
            await Http.WriteErrorAsync(context, ex is UnauthorizedAccessException ? 403 : 500,
                ex is UnauthorizedAccessException ? "permission_denied" : "io_error", ex.Message);
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            log.LogError(ex, "Request {Method} {Path} failed", context.Request.Method, context.Request.Path);
            await Http.WriteErrorAsync(context, 500, "internal_error", ex.Message);
        }
    }
}

/// <summary>The bearer token, read once at startup from the token file.</summary>
public sealed class SandboxdToken
{
    private readonly byte[] _expected;

    public SandboxdToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _expected = Encoding.UTF8.GetBytes("Bearer " + token.Trim());
    }

    public static SandboxdToken FromFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"The sandboxd token file '{path}' does not exist.");
        }
        return new SandboxdToken(File.ReadAllText(path));
    }

    public bool Matches(string authorization) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization), _expected);
}
