using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Runtime.SessionSecrets;
using Otomo.Runtime.Tools;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>SS-04: replacing session secret values and their encodings with <c>[secret:NAME]</c> (spec 30 §6.6).</summary>
public sealed class SecretRedactionTests
{
    // Bytes chosen so base64 contains "+" and "/" (base64url differs) and URL-encoding changes the text.
    private const string Value = "sample/value+for?redaction&tests~ok";
    private const string Marker = "[secret:API_TOKEN]";

    private static readonly Guid Thread = Guid.CreateVersion7();
    private static readonly Guid OtherThread = Guid.CreateVersion7();
    private static readonly Guid Agent = Guid.CreateVersion7();

    private static SecretPattern[] Patterns(string value = Value, int min = 8) =>
        [.. SecretRedaction.PatternsOf(value, min).Select(p => new SecretPattern(p, "API_TOKEN"))];

    private static string Redact(string text, string value = Value) => SecretRedaction.Apply(text, Patterns(value));

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void The_raw_value_is_replaced_everywhere()
    {
        Redact($"a {Value} b {Value}").ShouldBe($"a {Marker} b {Marker}");
    }

    [Fact]
    public void Text_without_the_value_is_returned_unchanged()
    {
        var text = "nothing secret here";
        SecretRedaction.Apply(text, Patterns()).ShouldBeSameAs(text);
    }

    [Fact]
    public void Json_escaped_forms_are_replaced()
    {
        var value = "quote\"and\\slash<tag>";
        Redact(JsonSerializer.Serialize(new { v = value }), value).ShouldNotContain("quote");
        Redact(JsonEncodedTextValue(value), value).ShouldBe(Marker);
    }

    private static string JsonEncodedTextValue(string value) =>
        JsonEncodedText.Encode(value, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value;

    [Fact]
    public void Base64_with_and_without_padding_and_base64url_are_replaced()
    {
        var b64 = B64(Value);
        Redact($"x {b64} y").ShouldBe($"x {Marker} y");
        Redact(b64.TrimEnd('=')).ShouldBe(Marker);
        var url = b64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
        url.ShouldNotBe(b64.TrimEnd('='));
        Redact(url).ShouldBe(Marker);
    }

    [Theory]
    [InlineData("", "\n")]
    [InlineData("Authorization: ", "")]
    [InlineData("u:", "")]
    [InlineData("ab", "\n")]
    public void The_value_inside_a_longer_base64_text_is_found(string before, string after)
    {
        // `echo $TOKEN | base64` and `user:token` basic auth: the value is part of a longer encoded text.
        var encoded = B64(before + Value + after);
        var redacted = Redact(encoded);
        redacted.ShouldContain(Marker);
        // What is left can't be decoded back to the value.
        redacted.Length.ShouldBeLessThan(encoded.Length);
    }

    [Fact]
    public void Url_encoded_and_hex_forms_are_replaced()
    {
        Redact($"?q={Uri.EscapeDataString(Value)}&x=1").ShouldBe($"?q={Marker}&x=1");
        Redact(WebUtility.UrlEncode(Value)).ShouldBe(Marker);
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(Value));
        Redact(hex).ShouldBe(Marker);
        Redact(hex.ToLowerInvariant()).ShouldBe(Marker);
    }

    [Fact]
    public void Each_line_of_a_multi_line_value_is_replaced()
    {
        var pem = "-----BEGIN SAMPLE KEY-----\r\nMIIBsampleLineOneForTests\nsampleLineTwoForTests==\n-----END SAMPLE KEY-----";
        var output = "printed: MIIBsampleLineOneForTests\nand later sampleLineTwoForTests==";
        var redacted = Redact(output, pem);
        redacted.ShouldNotContain("sampleLine");
        Redact(pem, pem).ShouldBe(Marker);
    }

    [Fact]
    public void Short_values_are_replaced_raw_only_and_tiny_ones_not_at_all()
    {
        SecretRedaction.PatternsOf("abcdef", 8).ShouldBe(["abcdef"]);
        SecretRedaction.PatternsOf("abc", 8).ShouldBeEmpty();
        SecretRedaction.PatternsOf("abcdefgh", 8).Count.ShouldBeGreaterThan(1);
    }

    [Fact]
    public void Patterns_are_longest_first()
    {
        var patterns = SecretRedaction.PatternsOf(Value, 8);
        patterns.Select(p => p.Length).ShouldBe(patterns.Select(p => p.Length).OrderByDescending(l => l));
        patterns.ShouldAllBe(p => p.Length >= SecretRedaction.MinRawLength);
    }

    [Fact]
    public void Json_strings_and_property_names_are_walked()
    {
        var json = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["plain"] = 1,
            [Value] = "name is the secret",
            ["nested"] = new object[] { $"Bearer {Value}", new { token = B64(Value) }, true },
        });
        var redacted = SecretRedaction.Apply(json, Patterns());
        var text = redacted.GetRawText();
        text.ShouldNotContain("sample");
        text.ShouldNotContain(B64(Value).TrimEnd('='));
        redacted.GetProperty(Marker).GetString().ShouldBe("name is the secret");
        redacted.GetProperty("nested")[0].GetString().ShouldBe($"Bearer {Marker}");
        redacted.GetProperty("nested")[1].GetProperty("token").GetString().ShouldBe(Marker);
        redacted.GetProperty("plain").GetInt32().ShouldBe(1);
        redacted.GetProperty("nested")[2].GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void Json_without_the_value_is_returned_unchanged()
    {
        var json = JsonSerializer.SerializeToElement(new { a = "b", n = 2 });
        SecretRedaction.Apply(json, Patterns()).GetRawText().ShouldBe(json.GetRawText());
    }

    private static readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock = TestClock.Create();

    private static SessionSecretStore Store()
    {
        var services = new ServiceCollection().AddSingleton<IEventPublisher>(new BrowserLeaseTests.RecordingEvents()).BuildServiceProvider();
        return new SessionSecretStore(Clock, Options.Create(new SessionSecretOptions()), services.GetRequiredService<IServiceScopeFactory>());
    }

    private static void Set(SessionSecretStore store, Guid thread, string name, string value)
    {
        var now = Clock.GetUtcNow();
        store.Set(new SessionSecretInfo(name, thread, Agent, Guid.CreateVersion7(), now, now.AddHours(1), []), Encoding.UTF8.GetBytes(value));
    }

    [Fact]
    public void The_store_redacts_per_thread_and_all_secrets_for_logs()
    {
        using var store = Store();
        Set(store, Thread, "API_TOKEN", Value);
        Set(store, OtherThread, "OTHER_TOKEN", "other-thread-sample-value");
        var text = $"{Value} and other-thread-sample-value";

        store.Redact(Thread, text).ShouldBe($"{Marker} and other-thread-sample-value");
        store.Redact(OtherThread, text).ShouldBe($"{Value} and [secret:OTHER_TOKEN]");
        store.RedactAll(text).ShouldBe($"{Marker} and [secret:OTHER_TOKEN]");

        store.Remove(Thread, Agent, "API_TOKEN").ShouldBeTrue();
        store.Redact(Thread, text).ShouldBeSameAs(text);
    }

    [Fact]
    public void Tool_results_are_redacted_in_text_and_json_contents()
    {
        using var store = Store();
        Set(store, Thread, "API_TOKEN", Value);
        var result = new ToolResult(ToolResultStatus.Ok,
        [
            ToolContent.FromText($"token={Value}"),
            ToolContent.FromJson(JsonSerializer.SerializeToElement(new { b64 = B64(Value) })),
        ]);

        var redacted = store.Redact(Thread, result);
        redacted.Content[0].Text.ShouldBe($"token={Marker}");
        redacted.Content[1].Json!.Value.GetProperty("b64").GetString().ShouldBe(Marker);

        var clean = ToolResult.Text("nothing");
        store.Redact(Thread, clean).ShouldBeSameAs(clean);
    }
}
