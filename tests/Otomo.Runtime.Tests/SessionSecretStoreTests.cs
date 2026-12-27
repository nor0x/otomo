using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Inputs;
using Otomo.Runtime.SessionSecrets;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>SS-02: the in-memory session secret store (spec 30 §5, §6.8).</summary>
public sealed class SessionSecretStoreTests
{
    private const string Sample = "sample-session-value-for-store-tests";

    private static readonly Guid Thread = Guid.CreateVersion7();
    private static readonly Guid OtherThread = Guid.CreateVersion7();
    private static readonly Guid Agent = Guid.CreateVersion7();
    private static readonly Guid Guest = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();

    private sealed record Setup(SessionSecretStore Store, BrowserLeaseTests.RecordingEvents Events, FakeTimeProvider Clock);

    private static Setup Create(SessionSecretOptions? options = null)
    {
        var events = new BrowserLeaseTests.RecordingEvents();
        var services = new ServiceCollection().AddSingleton<IEventPublisher>(events).BuildServiceProvider();
        var clock = TestClock.Create();
        var store = new SessionSecretStore(clock, Options.Create(options ?? new SessionSecretOptions()),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SessionSecretStore>.Instance);
        return new Setup(store, events, clock);
    }

    private static SessionSecretInfo Info(FakeTimeProvider clock, string name = "GITHUB_TOKEN", Guid? thread = null, Guid? agent = null, int minutes = 60) =>
        new(name, thread ?? Thread, agent ?? Agent, User, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(minutes), ["api.github.com"]);

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private static async Task<List<(string Type, SessionSecretInfo Info)>> EventsAsync(BrowserLeaseTests.RecordingEvents events, int count)
    {
        await RuntimeFixture.WaitUntilAsync(() => events.Events.Count >= count, $"{count} events");
        return [.. events.Events.Select(e => (e.Type, (SessionSecretInfo)e.Data))];
    }

    [Fact]
    public async Task Set_get_list_and_env_are_scoped_to_thread_and_agent()
    {
        var (store, events, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock), Bytes(Sample));
        store.Set(Info(clock, "DB_PASSWORD"), Bytes("hunter2-but-longer"));
        store.Set(Info(clock, "OTHER", thread: OtherThread), Bytes("other-thread-value"));
        store.Set(Info(clock, "GUEST_KEY", agent: Guest), Bytes("guest-agent-value"));

        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var value).ShouldBeTrue();
        value.Reveal().ShouldBe(Sample);
        value.Bytes.ToArray().ShouldBe(Bytes(Sample));
        store.TryGet(Thread, Guest, "GITHUB_TOKEN", out _).ShouldBeFalse();
        store.TryGet(OtherThread, Agent, "GITHUB_TOKEN", out _).ShouldBeFalse();

        store.List(Thread, Agent).Select(i => i.Name).ShouldBe(["DB_PASSWORD", "GITHUB_TOKEN"]);
        store.List(Thread).Count.ShouldBe(3);
        store.List(Thread, Agent)[1].AllowedHosts.ShouldBe(["api.github.com"]);
        store.EnvFor(Thread, Agent).OrderBy(e => e.Key, StringComparer.Ordinal).ShouldBe(
            [new("DB_PASSWORD", "hunter2-but-longer"), new("GITHUB_TOKEN", Sample)]);
        store.EnvFor(Thread, Guest).Keys.ShouldBe(["GUEST_KEY"]);

        var provided = await EventsAsync(events, 4);
        provided.ShouldAllBe(e => e.Type == SessionSecretEvents.Provided);
        events.Events.Select(e => e.Topic).ShouldContain(RuntimeTopics.Thread(Thread));
    }

    [Fact]
    public void Replacing_zeroes_the_old_value()
    {
        var (store, _, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock), Bytes(Sample));
        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var old).ShouldBeTrue();

        store.Set(Info(clock, minutes: 120), Bytes("ghp_the_new_token_value"));

        old.IsCleared.ShouldBeTrue();
        old.Bytes.ToArray().ShouldAllBe(b => b == 0);
        Should.Throw<ObjectDisposedException>(() => old.Reveal());
        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var current).ShouldBeTrue();
        current.Reveal().ShouldBe("ghp_the_new_token_value");
        store.List(Thread).ShouldHaveSingleItem().ExpiresAt.ShouldBe(clock.GetUtcNow().AddMinutes(120));
    }

    [Fact]
    public async Task Forgetting_zeroes_the_value_and_emits_forgotten()
    {
        var (store, events, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock), Bytes(Sample));
        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var value).ShouldBeTrue();

        store.Remove(Thread, Agent, "GITHUB_TOKEN").ShouldBeTrue();
        store.Remove(Thread, Agent, "GITHUB_TOKEN").ShouldBeFalse();

        value.Bytes.ToArray().ShouldAllBe(b => b == 0);
        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out _).ShouldBeFalse();
        store.EnvFor(Thread, Agent).ShouldBeEmpty();
        (await EventsAsync(events, 2)).Select(e => e.Type).ShouldBe([SessionSecretEvents.Provided, SessionSecretEvents.Forgotten]);
    }

    [Fact]
    public async Task Removing_a_thread_forgets_only_its_secrets()
    {
        var (store, events, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock), Bytes(Sample));
        store.Set(Info(clock, agent: Guest), Bytes("guest-agent-value"));
        store.Set(Info(clock, thread: OtherThread), Bytes("other-thread-value"));
        store.TryGet(Thread, Guest, "GITHUB_TOKEN", out var guestValue).ShouldBeTrue();

        store.RemoveThread(Thread);

        store.List(Thread).ShouldBeEmpty();
        guestValue.IsCleared.ShouldBeTrue();
        store.List(OtherThread).ShouldHaveSingleItem();
        (await EventsAsync(events, 5)).Count(e => e.Type == SessionSecretEvents.Forgotten).ShouldBe(2);
    }

    [Fact]
    public async Task Secrets_expire_on_the_clock_are_zeroed_and_emit_expired()
    {
        var (store, events, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock, "SHORT", minutes: 10), Bytes("short-lived-value"));
        store.Set(Info(clock, "LONG", minutes: 30), Bytes("long-lived-value"));
        store.TryGet(Thread, Agent, "SHORT", out var shortValue).ShouldBeTrue();
        store.TryGet(Thread, Agent, "LONG", out var longValue).ShouldBeTrue();

        clock.AdvanceMinutes(9);
        store.List(Thread).Count.ShouldBe(2);

        clock.AdvanceMinutes(1);
        shortValue.IsCleared.ShouldBeTrue();
        longValue.IsCleared.ShouldBeFalse();
        store.List(Thread).ShouldHaveSingleItem().Name.ShouldBe("LONG");
        store.TryGet(Thread, Agent, "SHORT", out _).ShouldBeFalse();

        clock.AdvanceMinutes(20);
        longValue.Bytes.ToArray().ShouldAllBe(b => b == 0);
        store.List(Thread).ShouldBeEmpty();
        store.EnvFor(Thread, Agent).ShouldBeEmpty();

        var expired = (await EventsAsync(events, 4)).Where(e => e.Type == SessionSecretEvents.Expired).Select(e => e.Info.Name);
        expired.ShouldBe(["SHORT", "LONG"]);
    }

    [Fact]
    public void A_replacement_with_a_later_expiry_moves_the_timer()
    {
        var (store, _, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock, minutes: 10), Bytes(Sample));
        store.Set(Info(clock, minutes: 60), Bytes(Sample + "2"));

        clock.AdvanceMinutes(30);

        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var value).ShouldBeTrue();
        value.Reveal().ShouldBe(Sample + "2");
    }

    [Fact]
    public void A_thread_holds_at_most_MaxPerThread_secrets()
    {
        var (store, _, clock) = Create(new SessionSecretOptions { MaxPerThread = 2 });
        using var disposable = store;
        store.Set(Info(clock, "A"), Bytes("value-a"));
        store.Set(Info(clock, "B", agent: Guest, minutes: 5), Bytes("value-b"));

        var ex = Should.Throw<OtomoException>(() => store.Set(Info(clock, "C"), Bytes("value-c")));
        ex.ErrorCode.ShouldBe("too_many_secrets");
        ex.StatusCode.ShouldBe(409);

        // Replacing doesn't add one, and other threads have their own limit.
        store.Set(Info(clock, "A"), Bytes("value-a2"));
        store.Set(Info(clock, "C", thread: OtherThread), Bytes("value-c"));

        // Expired secrets don't count.
        clock.AdvanceMinutes(5);
        store.Set(Info(clock, "C"), Bytes("value-c"));
        store.List(Thread).Select(i => i.Name).ShouldBe(["A", "C"]);
    }

    [Fact]
    public void Empty_too_long_and_already_expired_values_are_refused()
    {
        var (store, _, clock) = Create(new SessionSecretOptions { MaxValueBytes = 16 });
        using var disposable = store;

        Should.Throw<OtomoException>(() => store.Set(Info(clock), [])).ErrorCode.ShouldBe("invalid_secret_value");
        Should.Throw<OtomoException>(() => store.Set(Info(clock), new byte[17])).ErrorCode.ShouldBe("invalid_secret_value");
        Should.Throw<OtomoException>(() => store.Set(Info(clock, minutes: 0), Bytes("x"))).ErrorCode.ShouldBe("invalid_ttl");
        store.Set(Info(clock), new byte[16]);
        store.List(Thread).ShouldHaveSingleItem();
    }

    [Fact]
    public void The_caller_buffer_is_copied()
    {
        var (store, _, clock) = Create();
        using var disposable = store;
        var buffer = Bytes(Sample);
        store.Set(Info(clock), buffer);

        Array.Clear(buffer);

        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var value).ShouldBeTrue();
        value.Reveal().ShouldBe(Sample);
    }

    [Fact]
    public void Values_never_show_up_in_text_or_json()
    {
        var (store, _, clock) = Create();
        using var disposable = store;
        store.Set(Info(clock), Bytes(Sample));
        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var value).ShouldBeTrue();

        value.ToString().ShouldBe("[secret:GITHUB_TOKEN]");
        $"token={value}".ShouldBe("token=[secret:GITHUB_TOKEN]");
        Should.Throw<InvalidOperationException>(() => JsonSerializer.Serialize(value, OtomoJson.Options));
        Should.Throw<InvalidOperationException>(() => JsonSerializer.Serialize(new { secret = value }, OtomoJson.Options));
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<SessionSecretValue>("\"x\"", OtomoJson.Options));

        // What the API, events and context see.
        JsonSerializer.Serialize(store.List(Thread), OtomoJson.Options).ShouldNotContain(Sample);
        JsonSerializer.Serialize(store.List(Thread)[0], OtomoJson.Options).ShouldContain("\"name\":\"GITHUB_TOKEN\"");
    }

    [Fact]
    public void Disposing_zeroes_every_value()
    {
        var (store, _, clock) = Create();
        store.Set(Info(clock), Bytes(Sample));
        store.TryGet(Thread, Agent, "GITHUB_TOKEN", out var value).ShouldBeTrue();

        store.Dispose();

        value.IsCleared.ShouldBeTrue();
        Should.Throw<ObjectDisposedException>(() => store.Set(Info(clock), Bytes(Sample)));
    }

    [Fact]
    public void Secret_responses_carry_no_value()
    {
        var expires = new DateTimeOffset(2026, 12, 27, 18, 0, 0, TimeSpan.Zero);

        JsonSerializer.Serialize(new SecretResponse(true, expires), OtomoJson.Options).ShouldBe("""{"provided":true,"expiresAt":"2026-12-27T18:00:00+00:00"}""");
        JsonSerializer.Serialize(SecretResponse.Declined, OtomoJson.Options).ShouldBe("""{"provided":false}""");
        JsonSerializer.Serialize(new SecretPayload { Name = "GITHUB_TOKEN", Reason = "push", AllowedHosts = ["api.github.com"], TtlMinutes = 120 }, OtomoJson.Options)
            .ShouldBe("""{"kind":"Secret","name":"GITHUB_TOKEN","reason":"push","allowedHosts":["api.github.com"],"ttlMinutes":120,"replaces":false,"source":"request_secret"}""");
    }
}
