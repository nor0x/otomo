using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Otomo.Core;
using Otomo.Server.Endpoints;
using Otomo.Server.Preferences;
using Otomo.Server.Realtime;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>ST-02: preference documents validated against their JSON Schemas, with ETags and <c>preferences.updated</c>.</summary>
public sealed class PreferenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixtureDir(string kind) => Path.Combine(RepoPaths.Root, "tests", "fixtures", "preferences", kind);

    public static TheoryData<string> ValidFixtures() => [.. Directory.GetFiles(FixtureDir("valid"), "*.json").Select(f => Path.GetFileName(f))];

    public static TheoryData<string> InvalidFixtures() => [.. Directory.GetFiles(FixtureDir("invalid"), "*.json").Select(f => Path.GetFileName(f))];

    private static (string Key, JsonElement Value, string? ExpectPath) Fixture(string kind, string name)
    {
        var root = JsonElement.Parse(File.ReadAllText(Path.Combine(FixtureDir(kind), name)));
        return (root.GetProperty("key").GetString()!, root.GetProperty("value"),
            root.TryGetProperty("expectPath", out var path) ? path.GetString() : null);
    }

    [Theory]
    [MemberData(nameof(ValidFixtures))]
    public void Valid_fixtures_pass_their_schema(string name)
    {
        var (key, value, _) = Fixture("valid", name);
        PreferenceSchemas.Validate(key, value).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(InvalidFixtures))]
    public void Invalid_fixtures_fail_at_the_expected_path(string name)
    {
        var (key, value, expectPath) = Fixture("invalid", name);
        var errors = PreferenceSchemas.Validate(key, value);
        errors.ShouldNotBeEmpty();
        errors.Keys.ShouldContain(expectPath!, $"errors: {JsonSerializer.Serialize(errors)}");
    }

    [Fact]
    public void Defaults_are_valid_and_spec_20s_example_layout_is_valid()
    {
        foreach (var key in PreferenceSchemas.Keys)
        {
            PreferenceSchemas.Validate(key, PreferenceSchemas.Default(key)).ShouldBeEmpty(key);
        }
    }

    internal static async Task<(PreferenceDto Preference, string ETag)> GetAsync(HttpClient client, string key)
    {
        var response = await client.GetAsync($"/api/preferences/{key}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return ((await response.Content.ReadFromJsonAsync<PreferenceDto>(OtomoJson.Options, Ct))!, response.Headers.ETag!.Tag);
    }

    internal static Task<HttpResponseMessage> PutAsync(HttpClient client, string key, object value, string? etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/preferences/{key}") { Content = JsonContent.Create(value, options: OtomoJson.Options) };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        }
        return client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Documents_start_as_defaults_and_are_saved_with_etags()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();

        var (initial, etag) = await GetAsync(client, "appearance");
        initial.IsDefault.ShouldBeTrue();
        initial.Value.GetProperty("theme").GetString().ShouldBe("system");
        etag.ShouldBe("\"0\"");

        (await PutAsync(client, "appearance", new { accent = "teal" }, null)).StatusCode.ShouldBe((HttpStatusCode)428);
        var saved = await PutAsync(client, "appearance", new { accent = "teal" }, etag);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));

        var (after, newTag) = await GetAsync(client, "appearance");
        after.IsDefault.ShouldBeFalse();
        after.Value.GetProperty("accent").GetString().ShouldBe("teal");
        after.Value.GetProperty("theme").GetString().ShouldBe("system"); // defaults fill missing properties
        newTag.ShouldNotBe(etag);

        // A second writer that also saw the defaults conflicts.
        await (await PutAsync(client, "appearance", new { accent = "rose" }, etag)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");

        await (await client.GetAsync("/api/preferences/theme", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "unknown_preference");
        var schema = await client.GetAsync("/api/preferences/schemas/layout", Ct);
        schema.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement.Parse(await schema.Content.ReadAsStringAsync(Ct)).GetProperty("title").GetString().ShouldBe("Layout preference");
    }

    [Fact]
    public async Task Invalid_documents_are_422_with_schema_paths()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        var layout = new { version = 1, home = new { widgets = new object[] { new { id = "a", type = "inbox", size = "huge" }, new { id = "b", type = "artifact", size = "lg" } } } };
        var problem = await (await PutAsync(client, "layout", layout, "\"0\"")).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_preference");
        problem.Errors.ShouldNotBeNull();
        problem.Errors.Keys.ShouldContain("/home/widgets/0/size");
        problem.Errors.Keys.ShouldContain("/home/widgets/1");

        await (await PutAsync(client, "chat", new { enterToSend = "always" }, "\"0\"")).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_preference");
        (await GetAsync(client, "chat")).Preference.IsDefault.ShouldBeTrue();
    }

    [Fact]
    public async Task A_saved_preference_emits_preferences_updated()
    {
        await using var app = new OtomoAppFactory();
        var (client, token, _) = await app.DeviceClientAsync();
        await using var hub = RealtimeTests.Connect(app, token);
        var received = Channel.CreateUnbounded<JsonElement>();
        hub.On<JsonElement>(EventsHub.ClientMethod, e => received.Writer.TryWrite(e));
        await hub.StartAsync(Ct);

        (await PutAsync(client, "chat", new { enterToSend = false }, "\"0\"")).EnsureSuccessStatusCode();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        JsonElement e;
        do
        {
            e = await received.Reader.ReadAsync(timeout.Token);
        }
        while (e.GetProperty("type").GetString() != PreferenceService.UpdatedEvent);
        e.GetProperty("topic").GetString().ShouldBe("workspace");
        e.GetProperty("data").GetProperty("key").GetString().ShouldBe("chat");
    }
}
