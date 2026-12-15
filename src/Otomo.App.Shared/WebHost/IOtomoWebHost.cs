namespace Otomo.App.Shared.WebHost;

/// <summary>
/// The web host (glossary): owns the platform web view, loads the SPA and carries the native bridge (spec 21 §5.2).
/// Each platform uses the implementation D37 assigns; JS → .NET calls go to <see cref="Bridge.NativeBridgeDispatcher"/>.
/// </summary>
public interface IOtomoWebHost
{
    /// <summary>The control <see cref="MainPage"/> shows. Created on the UI thread.</summary>
    View View { get; }

    /// <summary>Loads the SPA from <paramref name="source"/>, with <c>window.__OTOMO_NATIVE__</c> injected before it starts.</summary>
    Task LoadAsync(WebHostSource source, CancellationToken ct);

    /// <summary>Native → JS events (deep links, clicked notifications): delivers <paramref name="json"/> to the injected receiver.</summary>
    Task SendToJsAsync(string json, CancellationToken ct);

    /// <summary>
    /// Whether the page that <see cref="SendToJsAsync"/> reaches has loaded, so its injected receiver exists (deep links
    /// wait for it, <see cref="DeepLinkRouter"/>).
    /// </summary>
    WebPageState PageState { get; }

    /// <summary>Raised on any thread when <see cref="PageState"/> changes.</summary>
    event EventHandler<WebPageState>? PageStateChanged;

    /// <summary>Fallback channel for hosts without a JS → .NET call that returns a value; hosts that have one never raise it.</summary>
    event EventHandler<string>? MessageFromJs;
}

/// <summary>How far the web host's page has loaded (<see cref="IOtomoWebHost.PageState"/>).</summary>
public enum WebPageState
{
    /// <summary>Nothing loaded yet.</summary>
    None,

    /// <summary>A page is loading; native → JS messages would reach no receiver.</summary>
    Loading,

    /// <summary>The page has loaded and its injected script runs.</summary>
    Loaded,
}
