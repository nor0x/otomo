using System.Net;
using System.Text.Json;
using Otomo.Server.Preferences;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 23 AF-05: layout version 1 (spec 20) upgrades to version 2, and v1 saves of older clients merge.</summary>
public sealed class LayoutUpgraderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ada = "0190d1c2-e3f4-7a5b-8c7d-8e9f0a1b2c3d";
    private const string Bo = "0190d1c2-e3f4-7a5b-8c7d-8e9f0a1b2c3e";

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    [Fact]
    public void Pinned_agents_custom_items_and_the_agent_grid_upgrade_as_spec_23_says()
    {
        var v1 = JsonElement.Parse($$"""
        {
          "version": 1,
          "sidebar": { "items": ["agents", "jobs", "overview", "logs", "inbox", "custom-thing"], "pinnedAgentIds": ["{{Ada}}", "{{Bo}}"], "collapsed": true },
          "home": { "widgets": [
            { "id": "agents", "type": "agentGrid", "size": "lg" },
            { "id": "notes", "type": "markdown", "size": "md", "options": { "content": "Hi" } },
            { "id": "running", "type": "runningNow", "size": "md" }
          ] }
        }
        """);

        var v2 = LayoutUpgrader.Upgrade(v1);

        v2.GetProperty("version").GetInt32().ShouldBe(2);
        var rail = v2.GetProperty("rail");
        Strings(rail.GetProperty("agentIds")).ShouldBe([Ada, Bo]);
        rail.GetProperty("expanded").GetBoolean().ShouldBeFalse();
        // inbox and library first, then the v1 items that are shortcuts, in their order, without duplicates.
        Strings(rail.GetProperty("shortcuts")).ShouldBe(["inbox", "library", "jobs", "logs"]);
        v2.GetProperty("room").GetProperty("showResting").GetBoolean().ShouldBeFalse();
        v2.GetProperty("room").GetProperty("board").GetBoolean().ShouldBeTrue();
        v2.GetProperty("home").GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ShouldBe(["notes", "running"]);
        v2.TryGetProperty("sidebar", out _).ShouldBeFalse();
        PreferenceSchemas.Validate(PreferenceSchemas.Layout, v2).ShouldBeEmpty();
    }

    [Fact]
    public void The_v1_default_layout_upgrades_to_a_valid_v2_with_every_shortcut()
    {
        var v1 = JsonElement.Parse("""
        {
          "version": 1,
          "sidebar": { "items": ["overview", "inbox", "agents", "artifacts", "jobs", "knowledge", "skills", "usage", "logs"], "pinnedAgentIds": [], "collapsed": false },
          "home": { "widgets": [
            { "id": "agents", "type": "agentGrid", "size": "lg" },
            { "id": "inbox", "type": "inbox", "size": "sm" },
            { "id": "running", "type": "runningNow", "size": "md" },
            { "id": "jobs", "type": "upcomingJobs", "size": "md" }
          ] }
        }
        """);

        var v2 = LayoutUpgrader.Upgrade(v1);

        Strings(v2.GetProperty("rail").GetProperty("shortcuts")).ShouldBe(["inbox", "library", "artifacts", "jobs", "knowledge", "skills", "usage", "logs"]);
        v2.GetProperty("home").GetProperty("widgets").GetArrayLength().ShouldBe(3);
        PreferenceSchemas.Validate(PreferenceSchemas.Layout, v2).ShouldBeEmpty();
    }

    [Fact]
    public void A_minimal_v1_gets_the_v2_default_board_and_the_default_shortcuts()
    {
        var v2 = LayoutUpgrader.Upgrade(JsonElement.Parse("""{ "version": 1 }"""));

        Strings(v2.GetProperty("rail").GetProperty("shortcuts")).ShouldBe(["inbox", "library"]);
        Strings(v2.GetProperty("rail").GetProperty("agentIds")).ShouldBeEmpty();
        v2.GetProperty("home").GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("type").GetString())
            .ShouldBe(["upcomingJobs", "pinnedArtifacts", "usage"]);
        PreferenceSchemas.Validate(PreferenceSchemas.Layout, v2).ShouldBeEmpty();
    }

    [Fact]
    public void A_v1_merge_replaces_only_the_widgets()
    {
        var stored = JsonElement.Parse($$"""
        { "version": 2, "rail": { "agentIds": ["{{Bo}}", "{{Ada}}"], "expanded": true, "shortcuts": ["jobs"] }, "room": { "showResting": true, "board": false },
          "home": { "widgets": [{ "id": "u", "type": "usage", "size": "sm" }] } }
        """);

        var merged = LayoutUpgrader.MergeV1(stored, JsonElement.Parse("""
            { "version": 1, "sidebar": { "pinnedAgentIds": [] }, "home": { "widgets": [{ "id": "agents", "type": "agentGrid", "size": "lg" }, { "id": "i", "type": "inbox", "size": "sm" }] } }
            """));

        Strings(merged.GetProperty("rail").GetProperty("agentIds")).ShouldBe([Bo, Ada]);
        merged.GetProperty("rail").GetProperty("expanded").GetBoolean().ShouldBeTrue();
        merged.GetProperty("room").GetProperty("board").GetBoolean().ShouldBeFalse();
        merged.GetProperty("home").GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ShouldBe(["i"]);
        // Without widgets the v1 document changes nothing.
        var unchanged = LayoutUpgrader.MergeV1(stored, JsonElement.Parse("""{ "version": 1 }"""));
        unchanged.GetProperty("home").GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ShouldBe(["u"]);
        Strings(unchanged.GetProperty("rail").GetProperty("agentIds")).ShouldBe([Bo, Ada]);
    }

    [Fact]
    public async Task Get_upgrades_a_stored_v1_and_a_v1_put_of_defaults_keeps_the_rail_order_and_the_room_options()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();

        // An older client saves a v1 layout first: GET returns it upgraded.
        var (initial, etag) = await PreferenceTests.GetAsync(client, "layout");
        initial.Value.GetProperty("version").GetInt32().ShouldBe(2);
        var v1 = new
        {
            version = 1,
            sidebar = new { items = new[] { "overview", "jobs" }, pinnedAgentIds = new[] { Ada }, collapsed = false },
            home = new { widgets = new object[] { new { id = "agents", type = "agentGrid", size = "lg" }, new { id = "running", type = "runningNow", size = "md" } } },
        };
        var first = await PreferenceTests.PutAsync(client, "layout", v1, etag);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(Ct));
        (var upgraded, etag) = await PreferenceTests.GetAsync(client, "layout");
        upgraded.Value.GetProperty("version").GetInt32().ShouldBe(2);
        // Merged into the defaults (the user had no document): the defaults' rail, the v1 widgets without agentGrid.
        Strings(upgraded.Value.GetProperty("rail").GetProperty("shortcuts")).ShouldBe(["inbox", "library"]);
        upgraded.Value.GetProperty("home").GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ShouldBe(["running"]);

        // The new client saves v2 with a rail order and room options.
        var v2 = new
        {
            version = 2,
            rail = new { agentIds = new[] { Bo, Ada }, expanded = true, shortcuts = new[] { "inbox", "jobs" } },
            room = new { showResting = true, board = false },
            home = new { widgets = new object[] { new { id = "u", type = "usage", size = "sm" } } },
        };
        var second = await PreferenceTests.PutAsync(client, "layout", v2, etag);
        second.StatusCode.ShouldBe(HttpStatusCode.OK, await second.Content.ReadAsStringAsync(Ct));
        (_, etag) = await PreferenceTests.GetAsync(client, "layout");

        // An old app saves its v1 defaults: only the widgets change.
        var defaults = new
        {
            version = 1,
            sidebar = new { items = new[] { "overview", "inbox", "agents", "artifacts", "jobs", "knowledge", "skills", "usage", "logs" }, pinnedAgentIds = Array.Empty<string>(), collapsed = false },
            home = new { widgets = new object[] { new { id = "agents", type = "agentGrid", size = "lg" }, new { id = "inbox", type = "inbox", size = "sm" } } },
        };
        var third = await PreferenceTests.PutAsync(client, "layout", defaults, etag);
        third.StatusCode.ShouldBe(HttpStatusCode.OK, await third.Content.ReadAsStringAsync(Ct));
        var (after, _) = await PreferenceTests.GetAsync(client, "layout");
        Strings(after.Value.GetProperty("rail").GetProperty("agentIds")).ShouldBe([Bo, Ada]);
        after.Value.GetProperty("rail").GetProperty("expanded").GetBoolean().ShouldBeTrue();
        Strings(after.Value.GetProperty("rail").GetProperty("shortcuts")).ShouldBe(["inbox", "jobs"]);
        after.Value.GetProperty("room").GetProperty("showResting").GetBoolean().ShouldBeTrue();
        after.Value.GetProperty("room").GetProperty("board").GetBoolean().ShouldBeFalse();
        after.Value.GetProperty("home").GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ShouldBe(["inbox"]);

        // A v1 document is still checked against the v1 schema.
        var bad = await PreferenceTests.PutAsync(client, "layout", new { version = 1, sidebar = new { items = new[] { "casino" } } }, (await PreferenceTests.GetAsync(client, "layout")).ETag);
        bad.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }
}
