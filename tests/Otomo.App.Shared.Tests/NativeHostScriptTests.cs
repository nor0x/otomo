using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class NativeHostScriptTests
{
    [Fact]
    public void The_script_carries_platform_version_and_origins_as_string_literals()
    {
        var script = NativeHostScript.Build("linux", "0.1.0+abc", ["app://0.0.0.1", "http://127.0.0.1:5391"], NativeHostScript.WebKitReplyTransport, "k3y");

        script.ShouldContain("platform: \"linux\"");
        script.ShouldContain("version: \"0.1.0\\u002Babc\"");
        script.ShouldContain("const origins = [\"app://0.0.0.1\", \"http://127.0.0.1:5391\"];");
        script.ShouldContain("const transport = (request) => window.webkit.messageHandlers.otomo.postMessage(request);");
        script.ShouldContain("'__OTOMO_NATIVE__'");
        script.ShouldContain("const key = \"k3y\";");
        script.ShouldNotContain("/*");
    }

    [Fact]
    public void Values_cannot_break_out_of_their_literal_or_the_script_element()
    {
        var script = NativeHostScript.Build("linux", "1\"</script><script>alert(1)//\u2028", ["app://0.0.0.1"], NativeHostScript.WebKitReplyTransport, "k3y");

        script.ShouldNotContain("</script>");
        script.ShouldNotContain("\"</");
        script.ShouldNotContain("\u2028");
        script.ShouldContain("\\u0022\\u003C/script\\u003E");
    }

    [Fact]
    public void ReceiveCall_passes_json_as_one_string_argument()
    {
        var call = NativeHostScript.ReceiveCall(NativeHostScript.DeepLinkMessage("/inbox"));

        call.ShouldBe("window.__otomoNativeReceive && window.__otomoNativeReceive(\"{\\u0022type\\u0022:\\u0022deepLink\\u0022,\\u0022route\\u0022:\\u0022/inbox\\u0022}\");");
    }

    [Fact]
    public void DeepLinkMessage_is_json()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(NativeHostScript.DeepLinkMessage("/agents/1?x=\"2\""));
        doc.RootElement.GetProperty("type").GetString().ShouldBe("deepLink");
        doc.RootElement.GetProperty("route").GetString().ShouldBe("/agents/1?x=\"2\"");
    }

    [Theory]
    [InlineData("<!doctype html><html><head><title>x</title></head></html>", "<!doctype html><html><head><X><title>x</title></head></html>")]
    [InlineData("<html><HEAD lang=\"en\"><meta></HEAD></html>", "<html><HEAD lang=\"en\"><X><meta></HEAD></html>")]
    [InlineData("<p>no head</p>", "<X><p>no head</p>")]
    public void InsertIntoHead_puts_elements_first_in_head(string html, string expected) =>
        NativeHostScript.InsertIntoHead(html, "<X>").ShouldBe(expected);

    [Fact]
    public void An_inserted_script_is_hashed_by_the_csp()
    {
        var script = NativeHostScript.Build("android", "1", ["https://0.0.0.1"], "(r) => window.HybridWebView.InvokeDotNet('Invoke', [r])", "k3y");
        var html = NativeHostScript.InsertIntoHead("<html><head></head><body><script>boot()</script></body></html>", $"<script>{script}</script>");

        var hashes = BundledSpaContentSecurityPolicy.InlineScriptHashes(html);

        hashes.ShouldBe(BundledSpaContentSecurityPolicy.InlineScriptHashes($"<script>{script}</script><script>boot()</script>"));
        hashes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(2);
    }
}
