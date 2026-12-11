namespace Otomo.Runtime;

/// <summary><c>Otomo:Runtime:*</c> (spec 06 §8).</summary>
public sealed class RuntimeOptions
{
    public const string Section = "Otomo:Runtime";

    public int DefaultToolTimeoutMinutes { get; set; } = 10;

    public WebFetchOptions WebFetch { get; set; } = new();

    public TimeSpan DefaultToolTimeout => TimeSpan.FromMinutes(Math.Max(1, DefaultToolTimeoutMinutes));
}

public sealed class WebFetchOptions
{
    public long MaxBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Allows private, loopback and link-local destinations (only for trusted networks and tests).</summary>
    public bool AllowPrivateNetworks { get; set; }

    public int TimeoutSeconds { get; set; } = 30;
}
