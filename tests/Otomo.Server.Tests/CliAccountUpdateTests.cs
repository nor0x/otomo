using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Otomo.Core;
using Otomo.Durable;
using Otomo.ExternalHarness;
using Otomo.Server.CliAccounts;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 28 CA-13–CA-15: the CLIs' newest versions from the npm registry, the tested ranges, side-by-side installs with a
/// smoke test, and the rollback (fake sandbox and fake CLIs; the helper script itself with a fake npm).
/// </summary>
public sealed class CliAccountUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- versions and tested ranges ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("2.1.346 (Claude Code)", "2.1.346", "2.1.346", CliCompatibility.Tested)]
    [InlineData("2.1.400 (Claude Code)", "2.1.346", "2.1.346", CliCompatibility.NewerThanTested)]
    [InlineData("2.0.9 (Claude Code)", "2.1.0", "2.1.346", CliCompatibility.OlderThanSupported)]
    [InlineData("codex-cli 0.177.4", "0.170.0", "0.177.4", CliCompatibility.Tested)]
    [InlineData("codex-cli 0.178.0-alpha.2", "0.170.0", "0.177.4", CliCompatibility.NewerThanTested)]
    [InlineData("not a version", "0.170.0", "0.177.4", CliCompatibility.Unknown)]
    [InlineData(null, "0.170.0", "0.177.4", CliCompatibility.Unknown)]
    public void The_installed_version_is_placed_against_the_tested_range(string? installed, string min, string max, CliCompatibility expected) =>
        CliVersions.Compatibility(installed, new CliVersionRange(min, max)).ShouldBe(expected);

    [Theory]
    [InlineData("2.1.346 (Claude Code)", "2.1.360", true)]
    [InlineData("2.1.346 (Claude Code)", "2.1.346", false)]
    [InlineData("2.1.400 (Claude Code)", "2.1.360", false)]
    [InlineData("codex-cli 0.177.4", "0.177.5", true)]
    [InlineData(null, "0.177.5", false)]
    [InlineData("codex-cli 0.177.4", null, false)]
    public void An_update_is_available_only_for_a_newer_latest_version(string? installed, string? latest, bool expected) =>
        CliVersions.UpdateAvailable(installed, latest).ShouldBe(expected);

    [Fact]
    public void The_adapters_name_their_tested_versions()
    {
        new ClaudeCodeAdapter().TestedVersions.ShouldBe(new CliVersionRange("2.1.346", "2.1.346"));
        new CodexAdapter().TestedVersions.ShouldBe(new CliVersionRange("0.177.4", "0.177.4"));
    }

    // ---- the npm registry -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_dist_tags_answer_is_read_strictly()
    {
        CliReleaseFeed.DistTagsUrl("https://registry.npmjs.org/", "@anthropic-ai/claude-code").ToString()
            .ShouldBe("https://registry.npmjs.org/-/package/@anthropic-ai%2Fclaude-code/dist-tags");
        CliReleaseFeed.DistTagsUrl("http://127.0.0.1:5291/npm", "@openai/codex").ToString()
            .ShouldBe("http://127.0.0.1:5291/npm/-/package/@openai%2Fcodex/dist-tags");
        CliReleaseFeed.ParseLatest("""{"latest":"2.1.360","next":"2.2.0-beta.1"}"""u8).ShouldBe("2.1.360");
        Should.Throw<JsonException>(() => CliReleaseFeed.ParseLatest("""{"latest":"2.1.360; rm -rf /"}"""u8));
        Should.Throw<JsonException>(() => CliReleaseFeed.ParseLatest("""{"next":"2.2.0"}"""u8));
        Should.Throw<JsonException>(() => CliReleaseFeed.ParseLatest("""["2.1.360"]"""u8));
    }

    [Fact]
    public async Task The_release_check_asks_npm_for_each_cli_and_keeps_the_last_answer_when_offline()
    {
        var registry = new FakeRegistry { ["@anthropic-ai/claude-code"] = "2.1.360", ["@openai/codex"] = "0.180.0" };
        var feed = Feed(registry, new CliAccountOptions());
        await feed.CheckAsync(Ct);
        feed.Latest(ExternalCliKind.ClaudeCode)!.Version.ShouldBe("2.1.360");
        feed.Latest(ExternalCliKind.Codex)!.Version.ShouldBe("0.180.0");
        registry.Requests.ShouldAllBe(r => r.Headers.UserAgent.ToString().StartsWith("otomo-server/", StringComparison.Ordinal));
        feed.Tested(ExternalCliKind.Codex)!.Max.ShouldBe("0.177.4");

        registry.Offline = true;
        await feed.CheckAsync(Ct);
        feed.Latest(ExternalCliKind.ClaudeCode)!.Version.ShouldBe("2.1.360");

        var disabled = Feed(registry, new CliAccountOptions { CheckReleases = false });
        disabled.Enabled.ShouldBeFalse();
        var before = registry.Requests.Count;
        await disabled.CheckAsync(Ct);
        registry.Requests.Count.ShouldBe(before);
        disabled.Latest(ExternalCliKind.ClaudeCode).ShouldBeNull();
    }

    // ---- PyPI (spec 33 §6.5) --------------------------------------------------------------------------------------------

    [Fact]
    public void The_pypi_answer_gives_the_newest_final_release_that_is_not_yanked()
    {
        CliReleaseFeed.PyPIUrl("https://pypi.org/pypi/", "mistral-vibe").ToString().ShouldBe("https://pypi.org/pypi/mistral-vibe/json");
        CliReleaseFeed.PyPIUrl("http://127.0.0.1:5291/pypi", "mistral-vibe").ToString().ShouldBe("http://127.0.0.1:5291/pypi/mistral-vibe/json");

        // 1.10.0 is yanked, 1.11.0 has no files, the rest are pre-releases or not plain versions: 1.9.0 beats 1.2.0.
        CliReleaseFeed.ParsePyPILatest("""
            {"info":{"version":"1.10.0"},"releases":{
              "1.2.0":[{"filename":"a.whl","yanked":false}],
              "1.9.0":[{"filename":"b.whl","yanked":true},{"filename":"b.tar.gz","yanked":false}],
              "1.10.0":[{"filename":"c.whl","yanked":true}],
              "1.11.0":[],
              "2.0.0rc1":[{"filename":"d.whl"}],
              "2.0.0a3":[{"filename":"e.whl"}],
              "2.0.0.dev4":[{"filename":"f.whl"}],
              "2.0.0.post1":[{"filename":"g.whl"}],
              "3.0.0; rm -rf /":[{"filename":"h.whl"}]}}
            """u8).ShouldBe("1.9.0");
        Should.Throw<JsonException>(() => CliReleaseFeed.ParsePyPILatest("""{"releases":{"1.0.0":[{"yanked":true}]}}"""u8));
        Should.Throw<JsonException>(() => CliReleaseFeed.ParsePyPILatest("""{"info":{"version":"1.0.0"}}"""u8));
        Should.Throw<JsonException>(() => CliReleaseFeed.ParsePyPILatest("""["1.0.0"]"""u8));
    }

    [Fact]
    public async Task The_release_check_asks_pypi_for_clis_published_there()
    {
        var requests = new List<Uri>();
        var handler = new RoutingHandler(request =>
        {
            requests.Add(request.RequestUri!);
            return request.RequestUri!.Host == "pypi.test"
                ? """{"releases":{"2.1.0":[{"yanked":false}],"2.2.0":[{"yanked":true}]}}"""
                : """{"latest":"2.1.360"}""";
        });
        var vibe = Substitute.For<IExternalCliAdapter>();
        vibe.Kind.Returns(PyPICli);
        vibe.Install.Returns(new CliInstallSpec("mistral-vibe", "vibe", [], ["MISTRAL_API_KEY"], [], "~/.vibe/skills")
        {
            Manager = CliInstallManager.Uv,
            PackageIndex = CliPackageIndex.PyPI,
        });
        var options = new CliAccountOptions { RegistryUrl = "https://npm.test/", PyPIUrl = "https://pypi.test/pypi/" };
        var feed = new CliReleaseFeed(new SingleClientFactory(handler), [new ClaudeCodeAdapter(), vibe], Options.Create(options), TimeProvider.System,
            NullLogger<CliReleaseFeed>.Instance);

        await feed.CheckAsync(Ct);

        feed.Latest(PyPICli)!.Version.ShouldBe("2.1.0");
        feed.Latest(ExternalCliKind.ClaudeCode)!.Version.ShouldBe("2.1.360");
        requests.Select(u => u.ToString()).ShouldBe(["https://npm.test/-/package/@anthropic-ai%2Fclaude-code/dist-tags", "https://pypi.test/pypi/mistral-vibe/json"]);

        // Without a PyPI URL only npm is asked.
        requests.Clear();
        options.PyPIUrl = "";
        await feed.CheckAsync(Ct);
        requests.ShouldHaveSingleItem().Host.ShouldBe("npm.test");
    }

    /// <summary>A CLI kind the enum does not have yet; the feed only needs the adapter's install spec.</summary>
    private const ExternalCliKind PyPICli = (ExternalCliKind)99;

    private static CliReleaseFeed Feed(FakeRegistry registry, CliAccountOptions options) =>
    new(new SingleClientFactory(registry), [new ClaudeCodeAdapter(), new CodexAdapter()], Options.Create(options), TimeProvider.System,
        NullLogger<CliReleaseFeed>.Instance);

    // ---- endpoints with the fake sandbox --------------------------------------------------------------------------------

    [Fact]
    public async Task Updates_install_side_by_side_show_their_versions_and_roll_back()
    {
        var registry = new FakeRegistry { ["@anthropic-ai/claude-code"] = "2.1.360", ["@openai/codex"] = "0.177.4" };
        await using var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        app.ExtraServices = services => services.AddHttpClient(CliReleaseFeed.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => registry);
        var client = await app.AuthenticatedClientAsync();
        await app.Services.GetRequiredService<CliReleaseFeed>().CheckAsync(Ct);
        var account = await CreateAsync(client, "Claude Max");
        account.LatestCliVersion.ShouldBe("2.1.360");
        account.TestedCliVersion.ShouldBe("2.1.346");
        account.Compatibility.ShouldBe(CliCompatibility.Unknown);
        account.UpdateAvailable.ShouldBeFalse();

        // Nothing to roll back to yet.
        (await ErrorCodeAsync(await client.PostAsync($"/api/cli-accounts/{account.Id}/rollback", null, Ct), HttpStatusCode.Conflict))
            .ShouldBe("cli_account_no_previous_version");

        var first = await InstallAsync(client, account.Id, "2.1.346");
        first.CliVersion.ShouldBe("2.1.346 (Claude Code)");
        first.PreviousCliVersion.ShouldBeNull();
        first.Compatibility.ShouldBe(CliCompatibility.Tested);
        first.UpdateAvailable.ShouldBeTrue();

        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var updated = await InstallAsync(client, account.Id, null);
        updated.CliVersion.ShouldBe("2.1.360 (Claude Code)");
        updated.PreviousCliVersion.ShouldBe("2.1.346");
        updated.UpdateAvailable.ShouldBeFalse();
        updated.Compatibility.ShouldBe(CliCompatibility.NewerThanTested);
        updated.CliUpdatedAt.ShouldBe(app.Clock.GetUtcNow());

        // A version that fails the smoke test leaves the active one as it was.
        var broken = await client.PostAsJsonAsync($"/api/cli-accounts/{account.Id}/install", new { version = "2.1.361-broken" }, OtomoJson.Options, Ct);
        (await FinishAsync(client, account.Id, broken)).ExitCode.ShouldNotBe(0);
        (await CheckAsync(client, account.Id)).CliVersion.ShouldBe("2.1.360 (Claude Code)");

        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var rolledBack = await ReadAsync(await client.PostAsync($"/api/cli-accounts/{account.Id}/rollback", null, Ct), HttpStatusCode.OK);
        rolledBack.CliVersion.ShouldBe("2.1.346 (Claude Code)");
        rolledBack.PreviousCliVersion.ShouldBe("2.1.360");
        rolledBack.Compatibility.ShouldBe(CliCompatibility.Tested);
        rolledBack.CliUpdatedAt.ShouldBe(app.Clock.GetUtcNow());
        var sandbox = app.Provider().Session((await SandboxOfAsync(app, account.Id))!.Value);
        sandbox.ExecCalls.ShouldContain(c => c.Command == "otomo-cli-account activate claude-code '2.1.346'");

        // A second rollback goes forward again.
        (await ReadAsync(await client.PostAsync($"/api/cli-accounts/{account.Id}/rollback", null, Ct), HttpStatusCode.OK)).CliVersion.ShouldBe("2.1.360 (Claude Code)");

        // An API-key account has no install of its own to roll back.
        var keyed = await ReadAsync(await CliAccountEndpointTests.CreateAccountAsync(client, "Claude Key", auth: CliAccountAuth.ApiKey, apiKey: "sk-ant-api-123456"), HttpStatusCode.Created);
        (await ErrorCodeAsync(await client.PostAsync($"/api/cli-accounts/{keyed.Id}/rollback", null, Ct), HttpStatusCode.Conflict)).ShouldBe("cli_account_immutable");
    }

    [Fact]
    public async Task An_agent_pin_installs_side_by_side_in_the_agent_sandbox_and_shows_its_version_and_source()
    {
        var registry = new FakeRegistry { ["@anthropic-ai/claude-code"] = "2.1.360", ["@openai/codex"] = "0.177.4" };
        await using var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        app.ExtraServices = services => services.AddHttpClient(CliReleaseFeed.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => registry);
        var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        await app.Services.GetRequiredService<CliReleaseFeed>().CheckAsync(Ct);
        var config = ExternalCliEndpointTests.ExternalConfig();
        config = config with { Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { CliVersion = "2.1.346" } } };
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, config, "Pinned");

        var unchecked_ = await StatusAsync(client, agentId);
        unchecked_.PinnedVersion.ShouldBe("2.1.346");
        unchecked_.PinInstalled.ShouldBeFalse();
        unchecked_.PinUpdate.ShouldBe("2.1.360");
        unchecked_.LatestVersion.ShouldBe("2.1.360");
        unchecked_.TestedVersion.ShouldBe("2.1.346");
        unchecked_.InstallCommand.ShouldContain("otomo-cli-account install claude-code 2.1.346");

        (await AgentInstallAsync(client, agentId)).ExitCode.ShouldBe(0);
        var installed = await AgentCheckAsync(client, agentId);
        installed.Version.ShouldBe("2.1.346");
        installed.VersionSource.ShouldBe(CliVersionSource.Agent);
        installed.PinInstalled.ShouldBeTrue();
        installed.Compatibility.ShouldBe(CliCompatibility.Tested);
        installed.UpdateAvailable.ShouldBeTrue();

        // Update pin: the agent's settings move the pin to the newest release, then the install switches to it.
        await SaveAgentConfigAsync(client, agentId, config with { Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { CliVersion = "2.1.360" } } });
        var moved = await AgentCheckAsync(client, agentId);
        moved.PinnedVersion.ShouldBe("2.1.360");
        moved.PinInstalled.ShouldBeFalse();
        moved.PinUpdate.ShouldBeNull();
        (await AgentInstallAsync(client, agentId)).ExitCode.ShouldBe(0);
        var updated = await AgentCheckAsync(client, agentId);
        updated.Version.ShouldBe("2.1.360");
        updated.PinInstalled.ShouldBeTrue();
        updated.Compatibility.ShouldBe(CliCompatibility.NewerThanTested);

        // A pin that fails the smoke test keeps the version that was there.
        await SaveAgentConfigAsync(client, agentId, config with { Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { CliVersion = "2.1.361-broken" } } });
        (await AgentInstallAsync(client, agentId)).ExitCode.ShouldNotBe(0);
        var kept = await AgentCheckAsync(client, agentId);
        kept.Version.ShouldBe("2.1.360");
        kept.PinInstalled.ShouldBeFalse();
    }

    [Fact]
    public async Task An_agent_without_its_own_install_reports_the_account_cli_as_its_source()
    {
        await using var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, ExternalCliEndpointTests.ExternalConfig(), "Plain");
        await using (var db = app.CreateDbContext())
        {
            var sandboxId = db.Agents.Single(a => a.Id == agentId).SandboxId!.Value;
            await app.Manager().GetSessionAsync(agentId, Ct);
            app.Provider().Session(sandboxId).OnExec("command -v claude", "otomo-cli-path:/otomo/accounts/claude-code/cli/bin/claude\n2.1.400 (Claude Code)\n");
        }

        var status = await AgentCheckAsync(client, agentId);

        status.VersionSource.ShouldBe(CliVersionSource.Account);
        status.Version.ShouldBe("2.1.400");
        status.PinnedVersion.ShouldBeNull();
        status.PinInstalled.ShouldBeTrue();
        status.Compatibility.ShouldBe(CliCompatibility.NewerThanTested);
        status.LatestVersion.ShouldBeNull(); // the registry is not reachable in tests
    }

    private static async Task<ExternalCliStatusDto> StatusAsync(HttpClient client, Guid agentId) =>
        (await client.GetFromJsonAsync<ExternalCliStatusDto>($"/api/agents/{agentId}/external-cli", OtomoJson.Options, Ct))!;

    private static async Task<ExternalCliStatusDto> AgentCheckAsync(HttpClient client, Guid agentId)
    {
        var response = await client.PostAsync($"/api/agents/{agentId}/external-cli/check", null, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        return JsonSerializer.Deserialize<ExternalCliStatusDto>(text, OtomoJson.Options)!;
    }

    private static async Task<CliProcessOutputDto> AgentInstallAsync(HttpClient client, Guid agentId)
    {
        var started = await client.PostAsync($"/api/agents/{agentId}/external-cli/install", null, Ct);
        var text = await started.Content.ReadAsStringAsync(Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, text);
        var processId = JsonSerializer.Deserialize<CliProcessStartedDto>(text, OtomoJson.Options)!.ProcessId;
        for (var i = 0; i < 100; i++)
        {
            var output = (await client.GetFromJsonAsync<CliProcessOutputDto>($"/api/agents/{agentId}/external-cli/install/{processId}", OtomoJson.Options, Ct))!;
            if (output.Status != "running")
            {
                return output;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("The install did not end.");
    }

    private static async Task SaveAgentConfigAsync(HttpClient client, Guid agentId, Otomo.Core.Agents.AgentConfig config)
    {
        using var current = await client.GetAsync($"/api/agents/{agentId}", Ct);
        current.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/agents/{agentId}/config")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { config }, options: OtomoJson.Options),
        };
        request.Headers.IfMatch.Add(current.Headers.ETag!);
        var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<Guid?> SandboxOfAsync(OtomoAppFactory app, Guid accountId)
    {
        await using var db = app.CreateDbContext();
        return db.CliAccounts.Single(a => a.Id == accountId).SandboxId;
    }

    private static async Task<CliAccountDto> CreateAsync(HttpClient client, string name) =>
        await ReadAsync(await CliAccountEndpointTests.CreateAccountAsync(client, name), HttpStatusCode.Created);

    private static async Task<CliAccountDto> InstallAsync(HttpClient client, Guid id, string? version)
    {
        var started = await client.PostAsJsonAsync($"/api/cli-accounts/{id}/install", new { version }, OtomoJson.Options, Ct);
        (await FinishAsync(client, id, started)).ExitCode.ShouldBe(0);
        return await CheckAsync(client, id);
    }

    /// <summary>The UI checks the account once its install has ended (spec 28 §6.12).</summary>
    private static async Task<CliAccountDto> CheckAsync(HttpClient client, Guid id) =>
        await ReadAsync(await client.PostAsJsonAsync($"/api/cli-accounts/{id}/check", new { limits = false }, OtomoJson.Options, Ct), HttpStatusCode.OK);

    private static async Task<CliProcessOutputDto> FinishAsync(HttpClient client, Guid id, HttpResponseMessage started)
    {
        var text = await started.Content.ReadAsStringAsync(Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, text);
        var processId = JsonSerializer.Deserialize<CliProcessStartedDto>(text, OtomoJson.Options)!.ProcessId;
        for (var i = 0; i < 100; i++)
        {
            var output = (await client.GetFromJsonAsync<CliProcessOutputDto>($"/api/cli-accounts/{id}/install/{processId}", OtomoJson.Options, Ct))!;
            if (output.Status != "running")
            {
                return output;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("The install did not end.");
    }

    private static async Task<CliAccountDto> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, text);
        return JsonSerializer.Deserialize<CliAccountDto>(text, OtomoJson.Options)!;
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, text);
        using var problem = JsonDocument.Parse(text);
        return problem.RootElement.GetProperty("errorCode").GetString()!;
    }

    // ---- automatic updates (spec 28 §6.13) ------------------------------------------------------------------------------

    private static readonly CliVersionRange Tested = new("2.1.300", "2.1.346");

    [Theory]
    [InlineData(CliUpdatePolicy.AutomaticTested, null, "2.1.340", "2.1.360", null, "2.1.346")] // capped at the tested maximum
    [InlineData(CliUpdatePolicy.AutomaticTested, null, "2.1.340", "2.1.345", null, "2.1.345")]
    [InlineData(CliUpdatePolicy.AutomaticTested, null, "2.1.350", "2.1.360", null, null)] // never back to the tested one
    [InlineData(CliUpdatePolicy.Automatic, null, "2.1.340", "2.1.360", null, "2.1.360")]
    [InlineData(CliUpdatePolicy.Automatic, null, "2.1.360", "2.1.360", null, null)]
    [InlineData(CliUpdatePolicy.Automatic, null, "2.1.340", "2.1.360", "2.1.360", null)] // failed before: wait for a newer one
    [InlineData(CliUpdatePolicy.Automatic, null, "2.1.340", "2.1.361", "2.1.360", "2.1.361")]
    [InlineData(CliUpdatePolicy.Automatic, null, "2.1.340", null, null, null)] // no release known
    [InlineData(CliUpdatePolicy.Automatic, null, null, "2.1.360", null, null)] // not installed: the sign-in installs
    [InlineData(CliUpdatePolicy.Manual, null, "2.1.340", "2.1.360", null, null)]
    [InlineData(CliUpdatePolicy.Pinned, "2.1.320", "2.1.340", "2.1.360", null, "2.1.320")] // a pin goes back too
    [InlineData(CliUpdatePolicy.Pinned, "2.1.340", "2.1.340", "2.1.360", null, null)]
    [InlineData(CliUpdatePolicy.Pinned, "2.1.320", "2.1.340", null, "2.1.320", "2.1.320")] // a pin is retried
    public void The_policy_picks_the_target_version(CliUpdatePolicy policy, string? pinned, string? installed, string? latest, string? failed, string? expected) =>
        CliUpdatePlanner.Target(policy, pinned, installed is null ? null : installed + " (Claude Code)", latest, Tested, failed).ShouldBe(expected);

    [Fact]
    public void The_update_window_is_daily_in_the_workspace_zone()
    {
        var window = new CliUpdateWindow { Start = "03:00", Hours = 4 };
        var utc = TimeZoneInfo.Utc;
        var at = (string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

        CliUpdatePlanner.Current(window, utc, at("2026-12-29T01:00:00Z")).ShouldBe(new CliUpdateWindowSpan(at("2026-12-29T03:00:00Z"), at("2026-12-29T07:00:00Z")));
        var open = CliUpdatePlanner.Current(window, utc, at("2026-12-29T05:00:00Z"));
        open.Contains(at("2026-12-29T05:00:00Z")).ShouldBeTrue();
        CliUpdatePlanner.Current(window, utc, at("2026-12-29T07:00:00Z")).Start.ShouldBe(at("2026-12-30T03:00:00Z"));

        // A window that runs past midnight is still open the next morning.
        var late = new CliUpdateWindow { Start = "23:00", Hours = 3 };
        CliUpdatePlanner.Current(late, utc, at("2026-12-29T01:30:00Z")).Start.ShouldBe(at("2026-12-28T23:00:00Z"));

        // In the workspace's zone: 03:00 in Vienna is 02:00 UTC in winter.
        var vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
        CliUpdatePlanner.Current(window, vienna, at("2026-12-29T00:00:00Z")).Start.ShouldBe(at("2026-12-29T02:00:00Z"));

        CliUpdatePlanner.IsValid(window).ShouldBeTrue();
        CliUpdatePlanner.IsValid(new CliUpdateWindow { Start = "3am", Hours = 4 }).ShouldBeFalse();
        CliUpdatePlanner.IsValid(new CliUpdateWindow { Start = "03:00", Hours = 0 }).ShouldBeFalse();
        CliUpdatePlanner.IsValid(new CliUpdateWindow { Start = "03:00", Hours = 25 }).ShouldBeFalse();
    }

    [Fact]
    public async Task The_update_task_updates_in_the_window_waits_while_the_account_is_busy_and_reports_a_failure()
    {
        var registry = new FakeRegistry { ["@anthropic-ai/claude-code"] = "2.1.360", ["@openai/codex"] = "0.177.4" };
        await using var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        app.ExtraServices = services => services.AddHttpClient(CliReleaseFeed.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => registry);
        var client = await app.AuthenticatedClientAsync();
        await app.Services.GetRequiredService<CliReleaseFeed>().CheckAsync(Ct);
        var harness = app.Services.GetRequiredService<DurableHarness>();

        // The window opens at the next full hour, UTC, for two hours.
        var now = app.Clock.GetUtcNow();
        var windowStart = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(1);
        await using (var db = app.CreateDbContext())
        {
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Settings = workspace.Settings with { TimeZone = "UTC", CliUpdates = new CliUpdateWindow { Start = windowStart.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), Hours = 2 } };
            await db.SaveChangesAsync(Ct);
        }

        var account = await CreateAsync(client, "Claude Max");
        account.UpdatePolicy.ShouldBe(CliUpdatePolicy.AutomaticTested);
        var firstTask = (await AccountRowAsync(app, account.Id)).UpdateTaskId;
        firstTask.ShouldNotBeNull();
        (await harness.GetTaskAsync(firstTask.Value, Ct))!.Kind.ShouldBe(CliUpdateTaskDefinition.Kind);
        await InstallAsync(client, account.Id, "2.1.346");

        // Automatic follows the newest release; the policy change starts a new task and ends the old one.
        var automatic = await ChangeAsync(client, account.Id, new { updatePolicy = "Automatic" });
        automatic.UpdatePolicy.ShouldBe(CliUpdatePolicy.Automatic);
        var task = (await AccountRowAsync(app, account.Id)).UpdateTaskId!.Value;
        task.ShouldNotBe(firstTask.Value);
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(firstTask.Value, Ct))!.Status.IsTerminal(), "the old update task to end");
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(task, Ct))!.Status == DurableTaskStatus.Sleeping, "the update task to sleep");

        // Inside the window, but the account's sandbox has a terminal attached: the update waits.
        var sandboxId = (await AccountRowAsync(app, account.Id)).SandboxId!.Value;
        var attached = app.Services.GetRequiredService<SandboxManager>().Attach(sandboxId);
        app.Clock.SetUtcNow(windowStart.AddMinutes(1));
        await RuntimeTestApp.WaitUntilAsync(async () => (await AccountRowAsync(app, account.Id)).LastUpdateCheckAt is not null, "the update check");
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(task, Ct))!.Status == DurableTaskStatus.Sleeping, "the busy wait");
        (await AccountRowAsync(app, account.Id)).CliVersion.ShouldBe("2.1.346 (Claude Code)");

        // Free again: the next look installs the newest release side by side.
        attached.Dispose();
        app.Clock.Advance(CliUpdateTaskDefinition.BusyRetry);
        await RuntimeTestApp.WaitUntilAsync(async () => (await AccountRowAsync(app, account.Id)).CliVersion == "2.1.360 (Claude Code)", "the automatic update");
        var updated = (await client.GetFromJsonAsync<CliAccountDto>($"/api/cli-accounts/{account.Id}", OtomoJson.Options, Ct))!;
        updated.PreviousCliVersion.ShouldBe("2.1.346");
        updated.LastUpdateError.ShouldBeNull();
        updated.CliUpdatedAt.ShouldNotBeNull();

        // A pin to a version that fails its smoke test: the active version stays, the owner gets a notification.
        await ChangeAsync(client, account.Id, new { updatePolicy = "Pinned", pinnedCliVersion = "2.1.361-broken" });
        await RuntimeTestApp.WaitUntilAsync(async () => (await AccountRowAsync(app, account.Id)).LastUpdateError is not null, "the failed update");
        var failed = await AccountRowAsync(app, account.Id);
        failed.CliVersion.ShouldBe("2.1.360 (Claude Code)");
        failed.FailedCliVersion.ShouldBe("2.1.361-broken");
        failed.LastUpdateError!.ShouldContain("2.1.361-broken");
        List<Otomo.Core.Entities.Notification> notes = [];
        await RuntimeTestApp.WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            notes = await db.Notifications.AsNoTracking().Where(n => n.Kind == NotificationKind.CliUpdate).ToListAsync(Ct);
            return notes.Count > 0;
        }, "the failure notification");
        notes.ShouldHaveSingleItem().Title.ShouldContain("2.1.361-broken");

        // A pin needs a version; Manual ends the task.
        (await ErrorCodeAsync(await PutAsync(client, account.Id, new { updatePolicy = "Pinned", pinnedCliVersion = "latest" }), HttpStatusCode.BadRequest))
            .ShouldBe("invalid_pinned_version");
        var pinnedTask = (await AccountRowAsync(app, account.Id)).UpdateTaskId!.Value;
        await ChangeAsync(client, account.Id, new { updatePolicy = "Manual" });
        (await AccountRowAsync(app, account.Id)).UpdateTaskId.ShouldBeNull();
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(pinnedTask, Ct))!.Status.IsTerminal(), "the task to end");
    }

    [Fact]
    public async Task Missing_update_tasks_are_started_again_and_api_key_accounts_have_none()
    {
        await using var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        var client = await app.AuthenticatedClientAsync();
        var account = await CreateAsync(client, "Claude Max");
        var keyed = await ReadAsync(await CliAccountEndpointTests.CreateAccountAsync(client, "Claude Key", auth: CliAccountAuth.ApiKey, apiKey: "sk-ant-api-123456"), HttpStatusCode.Created);
        (await AccountRowAsync(app, keyed.Id)).UpdateTaskId.ShouldBeNull();
        (await ErrorCodeAsync(await PutAsync(client, keyed.Id, new { updatePolicy = "Automatic" }), HttpStatusCode.Conflict)).ShouldBe("cli_account_immutable");

        var scheduler = app.Services.GetRequiredService<CliUpdateScheduler>();
        (await scheduler.EnsureAllAsync(Ct)).ShouldBe(0);
        await using (var db = app.CreateDbContext())
        {
            await db.CliAccounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.UpdateTaskId, (Guid?)null), Ct);
        }
        (await scheduler.EnsureAllAsync(Ct)).ShouldBe(1);
        (await AccountRowAsync(app, account.Id)).UpdateTaskId.ShouldNotBeNull();

        // An invalid update window is refused with the workspace settings.
        var workspace = await client.GetAsync("/api/workspace", Ct);
        var etag = workspace.Headers.ETag!.Tag;
        var body = System.Text.Json.Nodes.JsonNode.Parse(await workspace.Content.ReadAsStringAsync(Ct))!.AsObject();
        body["settings"]!["cliUpdates"] = new System.Text.Json.Nodes.JsonObject { ["start"] = "25:00", ["hours"] = 4 };
        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/workspace") { Content = JsonContent.Create(new { name = body["name"]!.GetValue<string>(), settings = body["settings"] }) };
        put.Headers.TryAddWithoutValidation("If-Match", etag);
        (await ErrorCodeAsync(await client.SendAsync(put, Ct), HttpStatusCode.BadRequest)).ShouldBe("invalid_cli_update_window");
    }

    private static async Task<Otomo.Core.Entities.CliAccount> AccountRowAsync(OtomoAppFactory app, Guid id)
    {
        await using var db = app.CreateDbContext();
        return await db.CliAccounts.AsNoTracking().SingleAsync(a => a.Id == id, Ct);
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, object body)
    {
        var current = await client.GetAsync($"/api/cli-accounts/{id}", Ct);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/cli-accounts/{id}") { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<CliAccountDto> ChangeAsync(HttpClient client, Guid id, object body) => await ReadAsync(await PutAsync(client, id, body), HttpStatusCode.OK);

    // ---- the helper script with a fake npm ------------------------------------------------------------------------------

    [Fact]
    public async Task The_helper_installs_side_by_side_smoke_tests_switches_and_rolls_back()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "The helper script runs in Linux sandboxes.");
        Assert.SkipUnless(OnPath("python3") && OnPath("bash"), "The helper script test needs python3 and bash.");
        var work = Directory.CreateTempSubdirectory("otomo-cli-helper-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(work.FullName, "bin")).FullName;
            var npm = Path.Combine(bin, "npm");
            await File.WriteAllTextAsync(npm, FakeNpm, Ct);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(npm, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var root = Path.Combine(work.FullName, "accounts");
            var cli = Path.Combine(root, "claude-code", "cli");

            // An install from before side-by-side versions: npm's own layout directly in cli/.
            Directory.CreateDirectory(cli);
            (await Helper(work.FullName, root, "2.1.300", ["install", "claude-code"], npmOnly: true)).ShouldBe(0);
            File.Exists(Path.Combine(cli, "bin", "claude")).ShouldBeTrue();

            var (exit, answer) = await Run(work.FullName, root, "2.1.346", ["install", "claude-code"]);
            exit.ShouldBe(0);
            answer.GetProperty("cliVersion").GetString().ShouldBe("2.1.346 (Claude Code)");
            answer.GetProperty("previousVersion").GetString().ShouldBe("2.1.300");
            new FileInfo(Path.Combine(cli, "bin")).LinkTarget.ShouldBe("current/bin");
            new FileInfo(Path.Combine(cli, "current")).LinkTarget.ShouldBe("versions/2.1.346");
            new FileInfo(Path.Combine(cli, "previous")).LinkTarget.ShouldBe("versions/2.1.300");

            (exit, answer) = await Run(work.FullName, root, "2.1.361-broken", ["install", "claude-code"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("smoke_test_failed");
            new FileInfo(Path.Combine(cli, "current")).LinkTarget.ShouldBe("versions/2.1.346");
            Directory.Exists(Path.Combine(cli, "versions", "2.1.361-broken")).ShouldBeFalse();

            (exit, answer) = await Run(work.FullName, root, "2.1.360", ["install", "claude-code"]);
            exit.ShouldBe(0);
            answer.GetProperty("previousVersion").GetString().ShouldBe("2.1.346");
            // Only the active and the previous version stay.
            Directory.GetDirectories(Path.Combine(cli, "versions")).Select(Path.GetFileName).Order().ShouldBe(["2.1.346", "2.1.360"]);

            (exit, answer) = await Run(work.FullName, root, "2.1.360", ["activate", "claude-code", "2.1.346"]);
            exit.ShouldBe(0);
            answer.GetProperty("cliVersion").GetString().ShouldBe("2.1.346 (Claude Code)");
            answer.GetProperty("previousVersion").GetString().ShouldBe("2.1.360");

            (exit, answer) = await Run(work.FullName, root, "2.1.360", ["status", "claude-code"]);
            answer.GetProperty("activeVersion").GetString().ShouldBe("2.1.346");
            answer.GetProperty("versions").EnumerateArray().Select(v => v.GetString()).ShouldBe(["2.1.346", "2.1.360"]);

            (exit, answer) = await Run(work.FullName, root, "2.1.360", ["activate", "claude-code", "2.1.300"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("version_not_installed");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_helper_installs_vibe_with_uv_from_pypi_side_by_side_and_keeps_the_active_version_on_failure()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "The helper script runs in Linux sandboxes.");
        Assert.SkipUnless(OnPath("python3") && OnPath("bash"), "The helper script test needs python3 and bash.");
        var work = Directory.CreateTempSubdirectory("otomo-cli-helper-uv-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(work.FullName, "bin")).FullName;
            var uv = Path.Combine(bin, "uv");
            await File.WriteAllTextAsync(uv, FakeUv, Ct);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(uv, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            // PyPI: 2.1.0 is the newest final release with a file that is not yanked.
            var pypi = Directory.CreateDirectory(Path.Combine(work.FullName, "pypi", "mistral-vibe")).FullName;
            await File.WriteAllTextAsync(Path.Combine(pypi, "json"), """
                {"releases":{"2.0.9":[{"yanked":false}],"2.1.0":[{"yanked":false}],"2.2.0":[{"yanked":true}],"2.3.0rc1":[{"yanked":false}]}}
                """, Ct);
            var root = Path.Combine(work.FullName, "accounts");
            var cli = Path.Combine(root, "vibe", "cli");

            var (exit, answer) = await RunUv(work.FullName, root, ["install", "vibe"]);
            exit.ShouldBe(0, answer.ToString());
            answer.GetProperty("cliVersion").GetString().ShouldBe("vibe 2.1.0");
            answer.GetProperty("activeVersion").GetString().ShouldBe("2.1.0");
            new FileInfo(Path.Combine(cli, "current")).LinkTarget.ShouldBe("versions/2.1.0");
            new FileInfo(Path.Combine(cli, "bin")).LinkTarget.ShouldBe("current/bin");
            // uv put the tool, its Python and its binary into the version's folder, and its cache into the account.
            Directory.Exists(Path.Combine(cli, "versions", "2.1.0", "python", "cpython-3.12")).ShouldBeTrue();
            File.Exists(Path.Combine(cli, "versions", "2.1.0", "bin", "vibe")).ShouldBeTrue();
            Directory.Exists(Path.Combine(root, "vibe", ".uv-cache")).ShouldBeTrue();

            (exit, answer) = await RunUv(work.FullName, root, ["install", "vibe", "2.1.1-broken"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("smoke_test_failed");
            answer.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("--output");
            new FileInfo(Path.Combine(cli, "current")).LinkTarget.ShouldBe("versions/2.1.0");
            Directory.Exists(Path.Combine(cli, "versions", "2.1.1-broken")).ShouldBeFalse();

            (exit, answer) = await RunUv(work.FullName, root, ["install", "vibe", "2.1.2-fail"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("install_failed");
            new FileInfo(Path.Combine(cli, "current")).LinkTarget.ShouldBe("versions/2.1.0");

            (exit, answer) = await RunUv(work.FullName, root, ["install", "vibe", "nightly"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("install_failed");

            (exit, answer) = await RunUv(work.FullName, root, ["install", "vibe", "2.2.1"]);
            exit.ShouldBe(0, answer.ToString());
            answer.GetProperty("previousVersion").GetString().ShouldBe("2.1.0");

            (exit, answer) = await RunUv(work.FullName, root, ["activate", "vibe", "2.1.0"]);
            exit.ShouldBe(0, answer.ToString());
            answer.GetProperty("cliVersion").GetString().ShouldBe("vibe 2.1.0");
            answer.GetProperty("previousVersion").GetString().ShouldBe("2.2.1");

            (exit, answer) = await RunUv(work.FullName, root, ["status", "vibe"]);
            answer.GetProperty("signedIn").GetBoolean().ShouldBeFalse(); // a key account: the volume holds no credential
            answer.GetProperty("versions").EnumerateArray().Select(v => v.GetString()).ShouldBe(["2.1.0", "2.2.1"]);

            (exit, answer) = await RunUv(work.FullName, root, ["login", "vibe"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("subscription_not_supported");
            (exit, answer) = await RunUv(work.FullName, root, ["limits", "vibe"]);
            exit.ShouldBe(1);
            answer.GetProperty("error").GetProperty("code").GetString().ShouldBe("limits_unavailable");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    /// <summary>
    /// uv for the helper test: <c>tool install --python 3.12 &lt;package&gt;==&lt;version&gt;</c> lays out a fake vibe in
    /// <c>UV_TOOL_DIR</c>, links it from <c>UV_TOOL_BIN_DIR</c> and puts a Python into <c>UV_PYTHON_INSTALL_DIR</c>. A version
    /// naming "broken" has a help without <c>--output</c>; one naming "fail" does not resolve. It refuses to run with
    /// <c>MISTRAL_API_KEY</c> set: the helper must not pass a key to the installer.
    /// </summary>
    private const string FakeUv = """
        #!/usr/bin/env bash
        set -euo pipefail
        [[ -z "${MISTRAL_API_KEY:-}" ]] || { echo "MISTRAL_API_KEY reached uv" >&2; exit 3; }
        [[ "$1 $2 $3 $4" == "tool install --python 3.12" ]] || { echo "unexpected: $*" >&2; exit 2; }
        spec="$5"; pkg="${spec%%==*}"; ver="${spec##*==}"
        [[ "$ver" == *fail* ]] && { echo "No solution found for $spec" >&2; exit 1; }
        : "${UV_TOOL_DIR:?}" "${UV_TOOL_BIN_DIR:?}" "${UV_PYTHON_INSTALL_DIR:?}" "${UV_CACHE_DIR:?}"
        mkdir -p "$UV_TOOL_DIR/$pkg/bin" "$UV_TOOL_BIN_DIR" "$UV_PYTHON_INSTALL_DIR/cpython-3.12" "$UV_CACHE_DIR"
        help='--prompt TEXT --output [text|json|streaming]'; [[ "$ver" == *broken* ]] && help='--prompt TEXT'
        printf '#!/bin/sh\ncase "$1" in --version) echo "vibe %s";; --help) echo "%s";; esac\n' "$ver" "$help" > "$UV_TOOL_DIR/$pkg/bin/vibe"
        chmod +x "$UV_TOOL_DIR/$pkg/bin/vibe"
        ln -sfn "$UV_TOOL_DIR/$pkg/bin/vibe" "$UV_TOOL_BIN_DIR/vibe"
        echo "Installed 1 executable: vibe"
        """;

    private static async Task<(int Exit, JsonElement Answer)> RunUv(string work, string root, string[] args)
    {
        var start = new ProcessStartInfo("python3") { ArgumentList = { "-I", Path.Combine(RepoPaths.Root, "sandbox", "images", "base", "otomo-cli-account") } };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.Environment["PATH"] = Path.Combine(work, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["OTOMO_CLI_ACCOUNTS_ROOT"] = root;
        start.Environment["OTOMO_PYPI_URL"] = new Uri(Path.Combine(work, "pypi") + "/").AbsoluteUri;
        start.Environment["MISTRAL_API_KEY"] = "must-not-reach-the-installer";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var errors = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        var stdout = await output;
        await errors;
        return (process.ExitCode, CliAccountHelper.LastJson(stdout) ?? throw new InvalidOperationException("No answer: " + stdout));
    }

    /// <summary>
    /// npm for the helper test: <c>view</c> answers the latest version from <c>FAKE_NPM_LATEST</c>; <c>install -g --prefix</c>
    /// lays out a package whose bin runs the fake CLI script at that version (a version naming "broken" has a broken help).
    /// </summary>
    private const string FakeNpm = """
        #!/usr/bin/env bash
        set -euo pipefail
        if [[ "$1" == "view" ]]; then
          ver="${2##*@}"; [[ "$ver" == "latest" ]] && ver="$FAKE_NPM_LATEST"
          printf '"%s"\n' "$ver"; exit 0
        fi
        folder="$4"; spec="$5"; ver="${spec##*@}"; pkg="${spec%@*}"
        [[ "$ver" == "$pkg" ]] && ver="$FAKE_NPM_LATEST"
        case "$pkg" in *claude-code) bin=claude; script=fake-claude.sh;; *) bin=codex; script=fake-codex.sh;; esac
        mkdir -p "$folder/lib/node_modules/$pkg" "$folder/bin"
        help=""; [[ "$ver" == *broken* ]] && help="FAKE_CLI_HELP=broken "
        printf '#!/bin/sh\n%sFAKE_CLI_VERSION=%s exec bash %s "$@"\n' "$help" "$ver" "$FAKE_CLI_SCRIPTS/$script" > "$folder/lib/node_modules/$pkg/cli.sh"
        chmod +x "$folder/lib/node_modules/$pkg/cli.sh"
        ln -sfn "../lib/node_modules/$pkg/cli.sh" "$folder/bin/$bin"
        echo "added 1 package"
        """;

    private static async Task<(int Exit, JsonElement Answer)> Run(string work, string root, string latest, string[] args)
    {
        var stdout = new StringBuilder();
        var exit = await Helper(work, root, latest, args, npmOnly: false, stdout);
        return (exit, CliAccountHelper.LastJson(stdout.ToString()) ?? throw new InvalidOperationException("No answer: " + stdout));
    }

    private static async Task<int> Helper(string work, string root, string latest, string[] args, bool npmOnly, StringBuilder? stdout = null)
    {
        var start = npmOnly
            ? new ProcessStartInfo(Path.Combine(work, "bin", "npm")) { ArgumentList = { "install", "-g", "--prefix", Path.Combine(root, "claude-code", "cli"), "@anthropic-ai/claude-code@" + latest } }
            : new ProcessStartInfo("python3") { ArgumentList = { "-I", Path.Combine(RepoPaths.Root, "sandbox", "images", "base", "otomo-cli-account") } };
        if (!npmOnly)
        {
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }
        }
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.Environment["PATH"] = Path.Combine(work, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["OTOMO_CLI_ACCOUNTS_ROOT"] = root;
        start.Environment["FAKE_NPM_LATEST"] = latest;
        start.Environment["FAKE_CLI_SCRIPTS"] = Path.Combine(RepoPaths.Root, "tests", "fixtures", "fake-cli");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var errors = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        stdout?.Append(await output);
        await errors;
        return process.ExitCode;
    }

    private static bool OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, name)));

    // ---- fakes ----------------------------------------------------------------------------------------------------------

    /// <summary>Answers every request with the JSON the function returns for it.</summary>
    private sealed class RoutingHandler(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(request), Encoding.UTF8, "application/json") });
    }

    /// <summary>npm's dist-tags endpoint: the <c>latest</c> tag per package, or offline.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _latest = [];

        public List<HttpRequestMessage> Requests { get; } = [];

        public bool Offline { get; set; }

        public string this[string package]
        {
            set => _latest[package] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Offline)
            {
                throw new HttpRequestException("offline");
            }
            var package = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath.Split("/-/package/")[1].Replace("/dist-tags", "", StringComparison.Ordinal));
            return Task.FromResult(_latest.TryGetValue(package, out var version)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"latest":"{{version}}"}""", Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
