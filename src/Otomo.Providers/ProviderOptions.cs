namespace Otomo.Providers;

/// <summary><c>Otomo:Providers</c> (spec 04 §8).</summary>
public sealed class ProviderOptions
{
    public const string Section = "Otomo:Providers";

    /// <summary>Per model call; long reasoning needs a generous limit.</summary>
    public int RequestTimeoutSeconds { get; set; } = 600;

    /// <summary>Retries after the first attempt for rate limits, outages, timeouts and connection resets.</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Inputs per embedding call, by provider kind name; the default is 96.</summary>
    public Dictionary<string, int> EmbeddingBatchSize { get; set; } = [];

    /// <summary>Copied from <c>Otomo:PublicBaseUrl</c>; sent to OpenRouter as <c>HTTP-Referer</c>.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Copied from <c>Otomo:Telemetry:CaptureContent</c>: include prompts and completions in spans.</summary>
    public bool CaptureContent { get; set; }

    /// <summary>Copied from <c>Otomo:Testing:EnableFakeProvider</c> (spec 04 §10). Never on in production.</summary>
    public bool EnableFakeProvider { get; set; }

    /// <summary>Copied from <c>Otomo:Testing:FakeScriptsDir</c>: folder with the fake provider's scripts.</summary>
    public string? FakeScriptsDir { get; set; }

    /// <summary>Copied from <c>Otomo:Testing:FakeTranscript</c>: what the fake provider's transcription answers (spec 29 §5.3).</summary>
    public string? FakeTranscript { get; set; }

    public TimeSpan RequestTimeout => TimeSpan.FromSeconds(RequestTimeoutSeconds);
}
