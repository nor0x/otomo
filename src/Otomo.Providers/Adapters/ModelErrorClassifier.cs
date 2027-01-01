using System.ClientModel;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Anthropic.Exceptions;
using Otomo.Providers.Http;

namespace Otomo.Providers.Adapters;

/// <summary>
/// Maps SDK and HTTP exceptions to <see cref="ModelCallErrorKind"/> (spec 04 §6.3). Shared by all adapters:
/// the OpenAI SDK throws <see cref="ClientResultException"/>, the Anthropic SDK its own exception types, and
/// plain HTTP calls <see cref="ProviderHttpException"/>. The error body captured by <see cref="ResponseCaptureHandler"/>
/// fills in what an exception does not carry.
/// </summary>
public static partial class ModelErrorClassifier
{
    /// <summary>Mistral's numeric error codes (spec 33 §6.4): <c>"code": "3059"</c> or <c>"code": 3059</c>.</summary>
    [GeneratedRegex("\"code\"\\s*:\\s*\"?(\\d{4})\"?", RegexOptions.CultureInvariant)]
    private static partial Regex MistralCode();

    /// <summary>Provider error codes and messages that mean the prompt does not fit the model's context window.</summary>
    private static readonly string[] ContextTooLongMarkers =
    [
        "context_length_exceeded",      // OpenAI, OpenRouter, vLLM, LiteLLM
        "prompt is too long",           // Anthropic
        "prompt_too_long",              // Mistral (code 3059)
        "maximum context length",       // OpenAI-compatible servers
        "context window",
        "context length",
        "exceeds the context",
        "too many tokens",
        "input is too long",
        "request_too_large",            // Anthropic 413
        "string_above_max_length",
    ];

    private static readonly string[] ContentFilterMarkers =
    [
        "content_filter",
        "content_policy_violation",
        "content management policy",
        "flagged as potentially violating",
        "moderation",
    ];

    public static ModelCallException Classify(Exception exception, string provider)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is ModelCallException known)
        {
            return known;
        }
        var capture = ProviderCallScope.Current;
        var status = StatusOf(exception) ?? (int?)capture?.Status;
        var retryAfter = (exception as ProviderHttpException)?.RetryAfter ?? capture?.RetryAfter;
        var text = string.Join('\n', TextsOf(exception, capture)).ToLowerInvariant();
        var providerMessage = ProviderMessageOf(exception);

        var code = MistralCode().Match(text) is { Success: true } m ? m.Groups[1].Value : null;
        var kind = code == "3059" ? ModelCallErrorKind.ContextTooLong : Kind(exception, status, text);
        var message = kind switch
        {
            ModelCallErrorKind.RateLimited => $"{provider} rate limit reached",
            ModelCallErrorKind.Unavailable => status is null ? $"{provider} could not be reached" : $"{provider} is unavailable",
            ModelCallErrorKind.AuthFailed => $"{provider} rejected the API key",
            ModelCallErrorKind.ContextTooLong => $"The conversation is too long for the model's context window",
            ModelCallErrorKind.ContentFiltered => $"{provider} blocked the request or response by its content policy",
            ModelCallErrorKind.InvalidRequest => $"{provider} rejected the request",
            ModelCallErrorKind.QuotaExceeded => QuotaMessage(provider, code),
            _ => $"The call to {provider} failed",
        };
        if (status is not null)
        {
            message += $" (HTTP {status})";
        }
        if (!string.IsNullOrWhiteSpace(providerMessage))
        {
            message += ": " + Truncate(providerMessage.Trim(), 300);
        }
        return new ModelCallException(kind, message + ".", exception, retryAfter, status);
    }

    private static ModelCallErrorKind Kind(Exception exception, int? status, string text)
    {
        if (ContextTooLongMarkers.Any(text.Contains))
        {
            return ModelCallErrorKind.ContextTooLong;
        }
        switch (status)
        {
            case 402:
                return ModelCallErrorKind.QuotaExceeded;
            case 401 or 403:
                return ModelCallErrorKind.AuthFailed;
            case 429:
                return ModelCallErrorKind.RateLimited;
            case 408 or 409 or >= 500:
                return ModelCallErrorKind.Unavailable;
            case 413:
                return ModelCallErrorKind.ContextTooLong;
            case >= 400 when ContentFilterMarkers.Any(text.Contains):
                return ModelCallErrorKind.ContentFiltered;
            case >= 400:
                return ModelCallErrorKind.InvalidRequest;
        }
        if (ContentFilterMarkers.Any(text.Contains))
        {
            return ModelCallErrorKind.ContentFiltered;
        }
        return IsNetworkFailure(exception) ? ModelCallErrorKind.Unavailable : ModelCallErrorKind.Unknown;
    }

    /// <summary>Which budget ran out, without the raw body; the organization's billing settings decide what happens next.</summary>
    private static string QuotaMessage(string provider, string? code) => code switch
    {
        "2303" => $"The {provider} organization's monthly API allowance is used up; its billing settings decide whether usage continues",
        "2304" => $"The {provider} plan's Vibe allowance is used up; its billing settings decide whether usage continues",
        "2308" => $"The {provider} organization is out of credits",
        "2314" => $"The {provider} plan includes no API usage; enable pay-as-you-go or use another key",
        _ => $"{provider} reports that the budget or credits behind the key are used up",
    };

    /// <summary>Timeouts, connection resets and refused connections (the caller handles its own cancellation first).</summary>
    public static bool IsNetworkFailure(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is TimeoutException or TaskCanceledException or IOException or SocketException or AnthropicIOException
                || (e is HttpRequestException http && http.StatusCode is null))
            {
                return true;
            }
        }
        return false;
    }

    private static int? StatusOf(Exception exception) => exception switch
    {
        ClientResultException { Status: > 0 } openAi => openAi.Status,
        AnthropicApiException anthropic => (int)anthropic.StatusCode,
        HttpRequestException { StatusCode: { } code } => (int)code,
        _ => exception.InnerException is { } inner ? StatusOf(inner) : null,
    };

    private static IEnumerable<string> TextsOf(Exception exception, ProviderCallCapture? capture)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            yield return e.Message;
            switch (e)
            {
                case ClientResultException openAi when openAi.GetRawResponse() is { } raw:
                    yield return SafeContent(raw);
                    break;
                case AnthropicApiException anthropic:
                    yield return anthropic.ResponseBody ?? "";
                    break;
                case AnthropicServiceException service:
                    yield return service.ErrorCode ?? "";
                    yield return service.ApiMessage ?? "";
                    break;
                case ProviderHttpException http:
                    yield return http.Body ?? "";
                    break;
            }
        }
        if (capture?.ErrorBody is { } body)
        {
            yield return body;
        }
    }

    private static string? ProviderMessageOf(Exception exception) => exception switch
    {
        AnthropicServiceException service => service.ApiMessage,
        ClientResultException openAi => openAi.Message,
        _ => null,
    };

    private static string SafeContent(System.ClientModel.Primitives.PipelineResponse response)
    {
        try
        {
            return response.Content.ToString();
        }
        catch (InvalidOperationException)
        {
            return ""; // the content was streamed and not buffered
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
