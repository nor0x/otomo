namespace Otomo.Core;

/// <summary>
/// A domain error with a stable machine-readable <see cref="ErrorCode"/>. The API maps it to
/// Problem Details with the same code and <see cref="StatusCode"/> (spec 00 §8, spec 03 §6).
/// </summary>
public class OtomoException : Exception
{
    public OtomoException(string errorCode, string message, int statusCode = 422, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }

    public OtomoException() : this("internal_error", "An unexpected error occurred.", 500) { }

    public OtomoException(string message) : this("internal_error", message, 500) { }

    public OtomoException(string message, Exception innerException) : this("internal_error", message, 500, innerException) { }

    public string ErrorCode { get; }

    /// <summary>HTTP status the API returns for this error.</summary>
    public int StatusCode { get; }

    /// <summary>Extra fields copied into the Problem Details response (for example the agents that use an item).</summary>
    public IDictionary<string, object?> Details { get; } = new Dictionary<string, object?>();

    public static OtomoException NotFound(string errorCode, string message) => new(errorCode, message, 404);

    public static OtomoException Conflict(string errorCode, string message) => new(errorCode, message, 409);

    public static OtomoException Validation(string errorCode, string message) => new(errorCode, message, 400);

    public static OtomoException Forbidden(string errorCode, string message) => new(errorCode, message, 403);

    public static OtomoException Unavailable(string errorCode, string message) => new(errorCode, message, 503);
}
