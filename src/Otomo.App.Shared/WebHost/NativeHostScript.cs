using System.Text.Json;
using System.Text.RegularExpressions;

namespace Otomo.App.Shared.WebHost;

/// <summary>
/// The script that defines <c>window.__OTOMO_NATIVE__ = { platform, version, invoke, onDeepLink, onResume }</c> before the SPA
/// starts (spec 21 §5.3, §9.1), the shape <c>web/src/lib/native/maui-bridge.ts</c> uses. Platform-neutral: each host
/// passes the JavaScript that sends a request to .NET and returns a Promise of the reply (its transport).
/// </summary>
/// <remarks>
/// Requests are <c>{"key": …, "method": "getConnection", "args": …}</c>, with the dispatcher's bridge key; replies are <see cref="Bridge.NativeBridgeDispatcher"/>'s
/// <c>{"result": …}</c> or <c>{"error": {"code", "message"}}</c>, which <c>invoke</c> turns into a resolved or rejected
/// Promise (the error carries <c>code</c>). Native → JS messages go through <see cref="ReceiveCall"/>:
/// <c>{"type": "deepLink", "route": "/…"}</c> (a <see cref="SpaRoute"/>), kept until the SPA registers its first deep-link
/// handler, and <c>{"type": "resumed", "backgroundMs": n}</c> for <c>onResume</c> handlers (NA-09).
/// </remarks>
public static partial class NativeHostScript
{
    /// <summary>The function the script defines for native → JS messages; hosts call it through <see cref="ReceiveCall"/>.</summary>
    public const string ReceiverName = "__otomoNativeReceive";

    /// <summary>
    /// Transport over a WebKit script-message handler named <c>otomo</c> that replies (WebKitGTK's
    /// <c>RegisterScriptMessageHandlerWithReply</c>, WKWebView's <c>WKScriptMessageHandlerWithReply</c>):
    /// <c>postMessage</c> returns a Promise of the reply.
    /// </summary>
    public const string WebKitReplyTransport = "(request) => window.webkit.messageHandlers.otomo.postMessage(request)";

    /// <summary>
    /// The script. It does nothing unless it runs in the top frame of a page on one of <paramref name="allowedOrigins"/>,
    /// outside the frame route <c>/_frame/</c>: WebKit's allow lists cannot name a port (D37), and the bridge must never
    /// reach other pages.
    /// </summary>
    /// <param name="platform">The platform as <c>NativeBridge.platform</c> names it (spec 19 §5.6).</param>
    /// <param name="version">The app's version (<see cref="OtomoAppVersion.Informational"/>).</param>
    /// <param name="allowedOrigins">The bundled origin and, when the SPA comes from a server, that server's origin.</param>
    /// <param name="transport">A JavaScript function expression <c>(request: string) =&gt; Promise&lt;string&gt;</c>.</param>
    /// <param name="bridgeKey">The dispatcher's bridge key; kept inside the script's closure.</param>
    public static string Build(string platform, string version, IReadOnlyList<string> allowedOrigins, string transport, string bridgeKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(platform);
        ArgumentException.ThrowIfNullOrEmpty(bridgeKey);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentException.ThrowIfNullOrEmpty(transport);
        return Template
            .Replace("/*ORIGINS*/", "[" + string.Join(", ", allowedOrigins.Select(JsString)) + "]", StringComparison.Ordinal)
            .Replace("/*PLATFORM*/", JsString(platform), StringComparison.Ordinal)
            .Replace("/*VERSION*/", JsString(version), StringComparison.Ordinal)
            .Replace("/*RECEIVER*/", JsString(ReceiverName), StringComparison.Ordinal)
            .Replace("/*KEY*/", JsString(bridgeKey), StringComparison.Ordinal)
            .Replace("/*MAXBACKGROUND*/", MaxBackgroundMs.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("/*TRANSPORT*/", transport, StringComparison.Ordinal);
    }

    /// <summary>The JavaScript statement that hands <paramref name="json"/> to the page's receiver, if the script ran there.</summary>
    public static string ReceiveCall(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return $"window.{ReceiverName} && window.{ReceiverName}({JsString(json)});";
    }

    /// <summary>A native → JS message that opens <paramref name="route"/> in the SPA (deep links, clicked notifications).</summary>
    public static string DeepLinkMessage(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return $$"""{"type":"deepLink","route":{{JsString(route)}}}""";
    }

    /// <summary>
    /// A native → JS message that the app came back from the background after <paramref name="away"/> (NA-09, D44): the
    /// SPA's <c>onResume</c> handlers get <c>{ backgroundMs }</c>. Not kept for later handlers: a page that registers
    /// one after the message started fresh anyway.
    /// </summary>
    public static string ResumedMessage(TimeSpan away)
    {
        var ms = away <= TimeSpan.Zero ? 0 : (long)Math.Min(away.TotalMilliseconds, MaxBackgroundMs);
        return $$"""{"type":"resumed","backgroundMs":{{ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";
    }

    /// <summary>The largest <c>backgroundMs</c> a resumed message carries (30 days); the script refuses larger values.</summary>
    public const long MaxBackgroundMs = 30L * 24 * 60 * 60 * 1000;

    /// <summary>
    /// <paramref name="html"/> with <paramref name="elements"/> inserted at the start of its <c>&lt;head&gt;</c> (or of
    /// the document without one), so they run before the SPA's own scripts. For hosts that cannot inject a user script
    /// and serve a rewritten <c>index.html</c> instead; the CSP then hashes the inserted inline script too (D38).
    /// </summary>
    public static string InsertIntoHead(string html, string elements)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(elements);
        var head = HeadStart().Match(html);
        var at = head.Success ? head.Index + head.Length : 0;
        return html.Insert(at, elements);
    }

    /// <summary>
    /// A JSON string literal, which is also a JavaScript string literal. The default encoder escapes quotes, <c>&lt;</c>,
    /// <c>&gt;</c>, <c>&amp;</c> and everything outside ASCII (U+2028 and U+2029 included). No reflection, so trimmed
    /// mobile builds can use it.
    /// </summary>
    public static string JsString(string value) => "\"" + JsonEncodedText.Encode(value).Value + "\"";

    [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadStart();

    private const string Template = """
        (() => {
          'use strict';
          const origins = /*ORIGINS*/;
          // Never in a frame, and never on the frame route (D73), whose pages are untrusted content.
          if (window.top !== window || !origins.includes(location.origin) || location.pathname.startsWith('/_frame/') || '__OTOMO_NATIVE__' in window) return;
          const key = /*KEY*/;
          const transport = /*TRANSPORT*/;
          const handlers = new Set();
          const resumeHandlers = new Set();
          const queued = [];
          // The rule of SpaRoute.IsValid: a single leading '/', no backslash, whitespace or control character.
          const isRoute = (route) =>
            typeof route === 'string' && route.length <= 2048 && /^\/(?![\/\\])[^\s\\\u0000-\u001f\u007f-\u009f]*$/.test(route);
          const deliver = (route) => {
            if (handlers.size === 0) {
              if (queued.length < 16) queued.push(route);
              return;
            }
            for (const handler of [...handlers]) {
              try { handler(route); } catch (error) { console.error(error); }
            }
          };
          const receive = (json) => {
            let message;
            try { message = JSON.parse(json); } catch { return; }
            if (message && message.type === 'deepLink' && isRoute(message.route)) deliver(message.route);
            if (message && message.type === 'resumed' && Number.isSafeInteger(message.backgroundMs)
              && message.backgroundMs >= 0 && message.backgroundMs <= /*MAXBACKGROUND*/) {
              for (const handler of [...resumeHandlers]) {
                try { handler({ backgroundMs: message.backgroundMs }); } catch (error) { console.error(error); }
              }
            }
          };
          const invoke = (method, args) =>
            Promise.resolve()
              .then(() => transport(JSON.stringify({ key, method: String(method), args: args === undefined ? null : args })))
              .then((reply) => {
                const response = typeof reply === 'string' ? JSON.parse(reply) : reply;
                if (response && response.error) {
                  const error = new Error(String(response.error.message || 'The native call failed.'));
                  error.name = 'NativeBridgeError';
                  error.code = String(response.error.code || 'internal_error');
                  throw error;
                }
                return response ? response.result : undefined;
              });
          const onDeepLink = (handler) => {
            if (typeof handler !== 'function') throw new TypeError('onDeepLink needs a function.');
            handlers.add(handler);
            if (queued.length > 0) {
              const routes = queued.splice(0);
              setTimeout(() => routes.forEach(deliver), 0);
            }
            return () => { handlers.delete(handler); };
          };
          const onResume = (handler) => {
            if (typeof handler !== 'function') throw new TypeError('onResume needs a function.');
            resumeHandlers.add(handler);
            return () => { resumeHandlers.delete(handler); };
          };
          const fixed = (value) => ({ value, writable: false, configurable: false, enumerable: false });
          Object.defineProperty(window, /*RECEIVER*/, fixed(receive));
          Object.defineProperty(window, '__OTOMO_NATIVE__', fixed(Object.freeze({
            platform: /*PLATFORM*/,
            version: /*VERSION*/,
            invoke,
            onDeepLink,
            onResume
          })));
        })();
        """;
}
