using Otomo.Core;

namespace Otomo.Providers;

/// <summary>
/// Why a model call failed (spec 04 §6.2, §6.3). The runtime picks compaction, a fallback model or failure from it.
/// <see cref="QuotaExceeded"/>: the budget or credits behind the key are used up (HTTP 402, spec 33 §6.4); not retried.
/// </summary>
public enum ModelCallErrorKind { RateLimited, Unavailable, AuthFailed, ContextTooLong, InvalidRequest, ContentFiltered, Unknown, QuotaExceeded }

/// <summary>A failed model call, after retries. Messages never contain the API key or the request content.</summary>
public sealed class ModelCallException : OtomoException
{
    public ModelCallException(ModelCallErrorKind kind, string message, Exception? innerException = null, TimeSpan? retryAfter = null, int? httpStatus = null)
        : base(ErrorCodeFor(kind), message, StatusCodeFor(kind), innerException)
    {
        Kind = kind;
        RetryAfter = retryAfter;
        HttpStatus = httpStatus;
    }

    public ModelCallException() : this(ModelCallErrorKind.Unknown, "The model call failed.") { }

    public ModelCallException(string message) : this(ModelCallErrorKind.Unknown, message) { }

    public ModelCallException(string message, Exception innerException) : this(ModelCallErrorKind.Unknown, message, innerException) { }

    public ModelCallErrorKind Kind { get; }

    /// <summary>The provider's <c>Retry-After</c>, if it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The provider's HTTP status, if the call got a response.</summary>
    public int? HttpStatus { get; }

    /// <summary>Rate limits, outages, timeouts and connection resets are worth retrying.</summary>
    public bool IsTransient => Kind is ModelCallErrorKind.RateLimited or ModelCallErrorKind.Unavailable;

    public static string ErrorCodeFor(ModelCallErrorKind kind) => kind switch
    {
        ModelCallErrorKind.RateLimited => "model_rate_limited",
        ModelCallErrorKind.Unavailable => "model_unavailable",
        ModelCallErrorKind.AuthFailed => "model_auth_failed",
        ModelCallErrorKind.ContextTooLong => "model_context_too_long",
        ModelCallErrorKind.InvalidRequest => "model_invalid_request",
        ModelCallErrorKind.ContentFiltered => "model_content_filtered",
        ModelCallErrorKind.QuotaExceeded => "model_quota_exceeded",
        _ => "model_call_failed",
    };

    private static int StatusCodeFor(ModelCallErrorKind kind) => kind switch
    {
        ModelCallErrorKind.RateLimited => 429,
        ModelCallErrorKind.Unavailable => 503,
        _ => 502,
    };
}
