using System.Security.Cryptography;
using System.Text;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class BundledSpaContentSecurityPolicyTests
{
    private const string Index = """
        <!doctype html><html><head>
        <link rel="modulepreload" href="/_app/immutable/entry/start.js">
        <script src="/_app/immutable/x.js"></script>
        </head><body><div style="display: contents">
        <script>
        	{ __sveltekit_1 = { base: "" }; import("/_app/immutable/entry/start.js"); }
        </script></div></body></html>
        """;

    private static string Sha(string body) => $"'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body)))}'";

    private static Dictionary<string, string> Directives(string policy) => policy.Split("; ")
        .Select(d => d.Split(' ', 2))
        .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "");

    [Fact]
    public void Is_the_spas_policy_with_self_as_the_bundled_origin_and_no_server()
    {
        var body = "\n\t{ __sveltekit_1 = { base: \"\" }; import(\"/_app/immutable/entry/start.js\"); }\n";
        BundledSpaContentSecurityPolicy.Build(Index, null).ShouldBe(string.Join("; ",
            "default-src 'self'",
            $"script-src 'self' {Sha(body)}",
            "style-src 'self' 'unsafe-inline'",
            "img-src 'self' data: blob:",
            "font-src 'self' data:",
            "connect-src 'self'",
            "media-src 'self' blob:",
            "worker-src 'self'",
            "frame-src 'self'",
            "object-src 'none'",
            "base-uri 'self'",
            "form-action 'self'",
            "frame-ancestors 'none'",
            "manifest-src 'self'"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5391", "'self' http://127.0.0.1:5391 ws://127.0.0.1:5391")]
    [InlineData("https://otomo.example.com", "'self' https://otomo.example.com wss://otomo.example.com")]
    [InlineData("https://otomo.example.com:8443", "'self' https://otomo.example.com:8443 wss://otomo.example.com:8443")]
    [InlineData("http://192.168.1.20:8080", "'self' http://192.168.1.20:8080 ws://192.168.1.20:8080")]
    public void Connect_src_adds_the_active_server_and_its_websockets(string server, string connect) =>
        Directives(BundledSpaContentSecurityPolicy.Build(Index, server))["connect-src"].ShouldBe(connect);

    [Theory]
    [InlineData("app://0.0.0.1")]
    [InlineData("not a url")]
    public void Connect_src_ignores_origins_that_are_not_http(string server) =>
        Directives(BundledSpaContentSecurityPolicy.Build(Index, server))["connect-src"].ShouldBe("'self'");

    [Fact]
    public void Scripts_are_never_allowed_inline_or_evaluated()
    {
        var policy = BundledSpaContentSecurityPolicy.Build(Index, "https://otomo.example.com");
        Directives(policy)["script-src"].ShouldNotContain("unsafe");
        policy.ShouldNotContain("unsafe-eval");
    }

    [Fact]
    public void Every_inline_script_is_hashed_and_script_files_are_not()
    {
        var html = "<script>a()</script><SCRIPT type=\"module\">b()</SCRIPT><script src=\"c.js\">ignored()</script>";
        BundledSpaContentSecurityPolicy.InlineScriptHashes(html).ShouldBe($" {Sha("a()")} {Sha("b()")}");
        BundledSpaContentSecurityPolicy.InlineScriptHashes("<p>no scripts</p>").ShouldBe("");
    }
}
