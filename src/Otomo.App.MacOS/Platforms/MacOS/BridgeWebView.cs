using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platforms.MacOS.Handlers;
using WebKit;

namespace Otomo.App.MacOS;

/// <summary>
/// The control <see cref="WebViewBridgeHost"/> shows. Its handler takes the <see cref="WKWebView"/> from the host, because a
/// WKWebView's URL scheme handlers and script-message handlers must be in its configuration before it is created, which
/// MAUI's <c>WebView</c> handler does not allow.
/// </summary>
internal sealed class BridgeWebView(Func<WKWebView> createWebView) : View
{
    public WKWebView CreateWebView() => createWebView();
}

/// <summary>Shows a <see cref="BridgeWebView"/>; registered in <see cref="MauiProgram"/>.</summary>
internal sealed class BridgeWebViewHandler() : MacOSViewHandler<BridgeWebView, WKWebView>(Mapper)
{
    public static readonly IPropertyMapper<BridgeWebView, BridgeWebViewHandler> Mapper =
        new PropertyMapper<BridgeWebView, BridgeWebViewHandler>(ViewHandler.ViewMapper);

    protected override WKWebView CreatePlatformView() => VirtualView.CreateWebView();

    /// <summary>The space offered, like the backend's own WebView (400 points where it is unbounded).</summary>
    public override Size GetDesiredSize(double widthConstraint, double heightConstraint) =>
        new(double.IsFinite(widthConstraint) ? widthConstraint : 400, double.IsFinite(heightConstraint) ? heightConstraint : 400);
}
