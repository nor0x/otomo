namespace Otomo.App.Shared.WebHost;

/// <summary>Where a web host loads the SPA from (spec 21 §5.2): the app's bundle, or a server (the fallback D37 keeps).</summary>
public abstract record WebHostSource
{
    private WebHostSource()
    {
    }

    /// <summary>The SPA bundled with the app, served from the platform's bundled origin.</summary>
    public static WebHostSource BundledSpa { get; } = new Bundled();

    /// <summary>The SPA as the server at <paramref name="baseUrl"/> serves it; only its origin is used.</summary>
    public static WebHostSource ServerUrl(Uri baseUrl) => new Server(WebOrigin.Of(baseUrl)
        ?? throw new ArgumentException("The server URL must be an absolute http or https URL.", nameof(baseUrl)));

    public sealed record Bundled : WebHostSource;

    /// <param name="Origin">The server's origin, <c>scheme://host[:port]</c> without a trailing slash.</param>
    public sealed record Server(string Origin) : WebHostSource;
}
