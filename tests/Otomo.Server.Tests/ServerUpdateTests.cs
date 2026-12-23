using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Server.Hosting;
using Otomo.Server.Updates;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 25 §6.1 (SU-02): the release check of the server update notice and its endpoints.</summary>
public sealed class ServerUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SemanticVersion Current = ServerUpdateChecker.CurrentVersion;

    [Theory]
    [InlineData("1.2.3", "1.2.4", -1)]
    [InlineData("1.2.3", "1.10.0", -1)]
    [InlineData("1.2.3-rc.1", "1.2.3", -1)]
    [InlineData("1.2.3-alpha", "1.2.3-alpha.1", -1)]
    [InlineData("1.2.3-alpha.1", "1.2.3-alpha.beta", -1)]
    [InlineData("1.2.3-rc.2", "1.2.3-rc.10", -1)]
    [InlineData("1.2.3-beta", "1.2.3-alpha", 1)]
    [InlineData("1.2.3+abc", "1.2.3", 0)]
    public void Versions_follow_semver_precedence(string a, string b, int expected)
    {
        Math.Sign(SemanticVersion.TryParse(a)!.CompareTo(SemanticVersion.TryParse(b))).ShouldBe(expected);
    }

    [Theory]
    [InlineData("1.2")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-01")]
    [InlineData("v1.2.3")]
    [InlineData("latest")]
    public void Odd_versions_are_refused(string text)
    {
        SemanticVersion.TryParse(text).ShouldBeNull();
    }

    [Fact]
    public void A_release_build_takes_releases_only_and_skips_drafts_and_odd_tags()
    {
        var releases = ServerUpdateChecker.Parse(Encoding.UTF8.GetBytes("""
            [
              { "tag_name": "v9.1.0-rc.1", "draft": false, "prerelease": true },
              { "tag_name": "v9.2.0", "draft": true, "prerelease": false },
              { "tag_name": "9.3.0", "draft": false, "prerelease": false },
              { "tag_name": "nightly", "draft": false, "prerelease": false },
              { "tag_name": "v9.0.1", "draft": false, "prerelease": false, "published_at": "2026-12-01T10:00:00Z" },
              { "tag_name": "v9.0.0", "draft": false, "prerelease": false }
            ]
            """));

        releases.Select(r => r.Version.ToString()).ShouldBe(["9.1.0-rc.1", "9.2.0", "9.0.1", "9.0.0"]);
        var release = ServerUpdateChecker.Choose(releases, SemanticVersion.TryParse("9.0.0")!)!;
        release.Version.ToString().ShouldBe("9.0.1");
        release.PublishedAt.ShouldBe(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        ServerUpdateChecker.Choose(releases, SemanticVersion.TryParse("9.0.0-rc.3")!)!.Version.ToString().ShouldBe("9.1.0-rc.1");
    }

    [Fact]
    public void Release_notes_are_the_marked_changes_of_the_body()
    {
        ServerUpdateChecker.Notes("## Install\r\n\r\n- x\r\n\r\n## Changes since v1.0.0\r\n\r\n<!-- otomo:changes -->\r\n### Fixes\r\n\r\n- A fix (abc1234)\r\n<!-- /otomo:changes -->\r\n")
            .ShouldBe("### Fixes\n\n- A fix (abc1234)");
        ServerUpdateChecker.Notes("<!-- otomo:changes -->\n- To the end\n").ShouldBe("- To the end");
        ServerUpdateChecker.Notes("## Changes\n\n- A release before the markers").ShouldBeNull();
        ServerUpdateChecker.Notes("<!-- otomo:changes -->\n \n<!-- /otomo:changes -->").ShouldBeNull();
        ServerUpdateChecker.Notes(null).ShouldBeNull();

        var lines = string.Join('\n', Enumerable.Repeat("- " + new string('x', 98), 300));
        var cut = ServerUpdateChecker.Notes(ServerUpdateChecker.NotesStart + "\n" + lines)!;
        cut.Length.ShouldBeLessThanOrEqualTo(ServerUpdateChecker.MaxNotesChars + 3);
        cut.ShouldEndWith("x\n\n…");
    }

    [Fact]
    public async Task The_state_has_the_notes_of_the_newest_release()
    {
        using var f = new CheckerFakes("""
            [
              { "tag_name": "v99.0.0", "draft": false, "prerelease": false, "body": "## Changes\n\n<!-- otomo:changes -->\n- New (abc1234)\n<!-- /otomo:changes -->" },
              { "tag_name": "v98.0.0", "draft": false, "prerelease": false, "body": "<!-- otomo:changes -->\n- Older" }
            ]
            """);
        await f.Checker.CheckAsync(Ct);

        f.Checker.Current.LatestVersion.ShouldBe("99.0.0");
        f.Checker.Current.ReleaseNotes.ShouldBe("- New (abc1234)");
    }

    [Fact]
    public async Task Checks_a_minute_after_start_then_every_six_hours()
    {
        using var f = new CheckerFakes(Release("v99.0.0"));
        await f.Checker.StartAsync(Ct);
        f.Checker.Current.Status.ShouldBe("notChecked");

        // The clock moves only once the loop waits on it; a busy machine may start the loop late.
        await f.WaitForTimersAsync(1);
        f.Time.Advance(ServerUpdateChecker.FirstCheckDelay - TimeSpan.FromSeconds(1));
        await f.SettledAsync();
        f.Handler.Requests.ShouldBe(0);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await f.WaitForRequestsAsync(1);

        var state = f.Checker.Current;
        state.Status.ShouldBe("available");
        state.LatestVersion.ShouldBe("99.0.0");
        state.ReleaseUrl.ShouldBe("https://github.com/nor0x/otomo/releases/tag/v99.0.0");
        state.CheckedAt.ShouldBe(f.Time.GetUtcNow());
        state.CurrentVersion.ShouldBe(Current.ToString());
        state.ReleaseNotes.ShouldBeNull();

        await f.WaitForTimersAsync(2);
        f.Time.Advance(ServerUpdateChecker.CheckInterval);
        await f.WaitForRequestsAsync(2);
        await f.Checker.StopAsync(Ct);
    }

    [Fact]
    public async Task The_request_is_anonymous_with_a_user_agent()
    {
        using var f = new CheckerFakes(Release("v0.0.1"));
        await f.Checker.CheckAsync(Ct);

        var request = f.Handler.Seen.Single();
        request.Url.ShouldBe("https://api.github.com/repos/nor0x/otomo/releases?per_page=30");
        request.UserAgent.ShouldBe($"otomo-server/{Current}");
        request.Authorization.ShouldBeNull();
        request.HasCookie.ShouldBeFalse();
        f.Checker.Current.Status.ShouldBe("upToDate");
        f.Checker.Current.LatestVersion.ShouldBe("0.0.1");
    }

    [Fact]
    public async Task A_failed_check_is_a_state_and_the_next_one_tries_again()
    {
        using var f = new CheckerFakes(null);
        f.Handler.Status = HttpStatusCode.Forbidden;
        await f.Checker.CheckAsync(Ct);
        f.Checker.Current.Status.ShouldBe("failed");

        f.Handler.Status = HttpStatusCode.OK;
        f.Handler.Body = Release("v99.0.0");
        await f.Checker.CheckAsync(Ct);
        f.Checker.Current.Status.ShouldBe("available");
    }

    [Fact]
    public async Task A_refused_request_while_the_server_stops_is_logged_not_thrown()
    {
        // The rate limit answer arrives after the host began to stop.
        using var stopping = new CancellationTokenSource();
        var logger = new ListLogger();
        using var f = new CheckerFakes(null, logger: logger);
        f.Handler.Status = HttpStatusCode.Forbidden;
        f.Handler.OnSend = () =>
        {
            stopping.Cancel();
            return Task.CompletedTask;
        };

        await f.Checker.CheckAsync(stopping.Token);

        f.Checker.Current.Status.ShouldBe("failed");
        logger.Messages.ShouldContain(m => m.Contains("HTTP 403", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_scheduled_check_refused_while_the_server_stops_does_not_fail_the_stop()
    {
        using var f = new CheckerFakes(null);
        f.Handler.Status = HttpStatusCode.Forbidden;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Handler.OnSend = () => answer.Task;
        await f.Checker.StartAsync(Ct);
        await f.WaitForTimersAsync(1);
        f.Time.Advance(ServerUpdateChecker.FirstCheckDelay);
        for (var i = 0; i < 400 && f.Handler.Requests == 0; i++)
        {
            await Task.Delay(5, Ct);
        }
        f.Handler.Requests.ShouldBe(1);

        var stop = f.Checker.StopAsync(Ct);
        answer.SetResult();
        await stop;

        f.Checker.Current.Status.ShouldBe("failed");
        f.Checker.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"message\":\"rate limited\"}")]
    public async Task An_unreadable_list_fails_the_check(string body)
    {
        using var f = new CheckerFakes(body);
        await f.Checker.CheckAsync(Ct);
        f.Checker.Current.Status.ShouldBe("failed");
    }

    [Fact]
    public async Task A_list_over_a_megabyte_is_refused()
    {
        var huge = "[" + string.Join(",", Enumerable.Repeat("{\"tag_name\":\"v0.0.1\",\"body\":\"" + new string('x', 1000) + "\"}", 1100)) + "]";
        using var f = new CheckerFakes(huge);
        await f.Checker.CheckAsync(Ct);
        f.Checker.Current.Status.ShouldBe("failed");
    }

    [Theory]
    [InlineData(OtomoHostMode.Embedded, true, null, "managedByApp")]
    [InlineData(OtomoHostMode.Server, false, null, "disabled")]
    [InlineData(OtomoHostMode.Server, true, "none", "disabled")]
    [InlineData(OtomoHostMode.Server, true, "https://gitlab.com/nor0x/otomo", "disabled")]
    public async Task Disabled_and_embedded_servers_never_ask(OtomoHostMode mode, bool check, string? repository, string status)
    {
        using var f = new CheckerFakes(Release("v99.0.0"), o =>
        {
            o.Mode = mode;
            o.Updates.Check = check;
            o.Updates.Repository = repository;
        });
        await f.Checker.StartAsync(Ct);
        f.Time.Advance(ServerUpdateChecker.CheckInterval * 2);
        await f.SettledAsync();
        await f.Checker.CheckAsync(Ct);

        f.Handler.Requests.ShouldBe(0);
        f.Checker.Current.Status.ShouldBe(status);
        var refused = await Should.ThrowAsync<OtomoException>(() => f.Checker.CheckNowAsync(Ct));
        refused.ErrorCode.ShouldBe("updates_disabled");
        await f.Checker.StopAsync(Ct);
    }

    [Fact]
    public async Task Check_now_within_a_minute_answers_with_the_last_check()
    {
        using var f = new CheckerFakes(Release("v99.0.0"));
        await f.Checker.CheckNowAsync(Ct);
        await f.Checker.CheckNowAsync(Ct);
        f.Handler.Requests.ShouldBe(1);

        f.Time.Advance(ServerUpdateChecker.MinimumSpacing);
        await f.Checker.CheckNowAsync(Ct);
        f.Handler.Requests.ShouldBe(2);
    }

    [Theory]
    [InlineData("https://github.com/nor0x/otomo/", "https://github.com/nor0x/otomo")]
    [InlineData("https://github.com/nor0x/otomo", "https://github.com/nor0x/otomo")]
    [InlineData("http://github.com/nor0x/otomo", null)]
    [InlineData("https://github.com/nor0x", null)]
    [InlineData("https://github.com/nor0x/otomo/releases", null)]
    [InlineData("none", null)]
    public void Only_a_github_repository_url_counts(string value, string? expected)
    {
        ServerUpdateChecker.CheckRepository(value).ShouldBe(expected);
    }

    [Fact]
    public async Task The_endpoints_give_the_owner_the_state_and_check_now()
    {
        var handler = new FakeReleases(Release("v99.0.0"));
        await using var app = new OtomoAppFactory(new() { ["Otomo:Updates:ReleasesUrl"] = "https://mirror.example.com/releases" })
        {
            ExtraServices = services => services.AddHttpClient(ServerUpdateChecker.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler),
        };
        var client = await app.AuthenticatedClientAsync();
        using (var anonymous = app.CreateWebClient())
        {
            (await anonymous.GetAsync("/api/server-update", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await anonymous.PostAsync("/api/server-update/check", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var before = (await client.GetFromJsonAsync<ServerUpdateDto>("/api/server-update", OtomoJson.Options, Ct))!;
        before.Status.ShouldBe("notChecked");
        before.ReleaseUrl.ShouldBe("https://github.com/nor0x/otomo/releases");
        before.Deployment.ShouldBeOneOf("binary", "container");

        var response = await client.PostAsync("/api/server-update/check", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var after = (await response.Content.ReadFromJsonAsync<ServerUpdateDto>(OtomoJson.Options, Ct))!;
        after.Status.ShouldBe("available");
        after.LatestVersion.ShouldBe("99.0.0");
        handler.Seen.Single().Url.ShouldBe("https://mirror.example.com/releases");
    }

    [Fact]
    public async Task Check_now_is_refused_when_updates_are_off()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Updates:Check"] = "false" });
        var client = await app.AuthenticatedClientAsync();

        var state = (await client.GetFromJsonAsync<ServerUpdateDto>("/api/server-update", OtomoJson.Options, Ct))!;
        state.Status.ShouldBe("disabled");
        var refused = await client.PostAsync("/api/server-update/check", null, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(Ct)).ShouldContain("updates_disabled");
    }

    private static string Release(string tag) => $$"""[{ "tag_name": "{{tag}}", "draft": false, "prerelease": false }]""";

    /// <summary>A fake clock that counts the timers created on it, so a test advances it only once the code waits.</summary>
    private sealed class CountingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed class CheckerFakes : IDisposable
    {
        public CheckerFakes(string? body, Action<OtomoServerOptions>? configure = null, ILogger<ServerUpdateChecker>? logger = null)
        {
            Handler = new FakeReleases(body);
            var options = new OtomoServerOptions();
            configure?.Invoke(options);
            Checker = new ServerUpdateChecker(new Factory(Handler), Options.Create(options), Time, logger ?? NullLogger<ServerUpdateChecker>.Instance);
        }

        public CountingTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        public FakeReleases Handler { get; }
        public ServerUpdateChecker Checker { get; }

        /// <summary>Waits until the checker has created this many timers (each wait of its loop is one).</summary>
        public async Task WaitForTimersAsync(int count)
        {
            for (var i = 0; i < 1000 && Time.Timers < count; i++)
            {
                await Task.Delay(5, Ct);
            }
            Time.Timers.ShouldBeGreaterThanOrEqualTo(count);
        }

        public async Task SettledAsync()
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(5, Ct);
            }
        }

        public async Task WaitForRequestsAsync(int count)
        {
            for (var i = 0; i < 400 && (Handler.Requests < count || Checker.Current.CheckedAt != Time.GetUtcNow()); i++)
            {
                await Task.Delay(5, Ct);
            }
            Handler.Requests.ShouldBe(count);
        }

        public void Dispose() => Checker.Dispose();
    }

    private sealed class ListLogger : ILogger<ServerUpdateChecker>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _messages.Enqueue(formatter(state, exception));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record SeenRequest(string Url, string? UserAgent, string? Authorization, bool HasCookie);

    private sealed class FakeReleases(string? body) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<SeenRequest> _seen = new();

        public string? Body { get; set; } = body;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Requests => _seen.Count;

        /// <summary>Awaited before the answer is sent.</summary>
        public Func<Task>? OnSend { get; set; }
        public IReadOnlyList<SeenRequest> Seen => [.. _seen];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _seen.Enqueue(new SeenRequest(
                request.RequestUri!.ToString(),
                request.Headers.UserAgent.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Headers.Contains("Cookie")));
            if (OnSend is not null)
            {
                await OnSend().ConfigureAwait(false);
            }
            return new HttpResponseMessage(Status) { Content = new StringContent(Body ?? "[]", Encoding.UTF8, "application/json") };
        }
    }
}
