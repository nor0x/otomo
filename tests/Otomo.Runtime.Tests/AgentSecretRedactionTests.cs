using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Runtime.SessionSecrets;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>AE-04: the redaction registrations of agent secret variables (spec 32 §6.5).</summary>
public sealed class AgentSecretRedactionTests
{
    private const string Value = "agent-variable-sample-value";
    private const string Marker = "[secret:GITHUB_TOKEN]";

    private static readonly Guid Thread = Guid.CreateVersion7();
    private static readonly Guid OtherThread = Guid.CreateVersion7();
    private static readonly Guid Agent = Guid.CreateVersion7();
    private static readonly Guid SecretId = Guid.CreateVersion7();

    private static (SessionSecretStore Store, Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock) Create()
    {
        var clock = TestClock.Create();
        var services = new ServiceCollection().BuildServiceProvider();
        return (new SessionSecretStore(clock, Options.Create(new SessionSecretOptions()), services.GetRequiredService<IServiceScopeFactory>()), clock);
    }

    private static AgentSecretRegistration[] Token(string value = Value, Guid? secretId = null) =>
        [new("GITHUB_TOKEN", secretId ?? SecretId, value)];

    [Fact]
    public void A_registered_value_and_its_encodings_are_redacted_in_its_thread_only()
    {
        var (store, _) = Create();
        store.Redact(Thread, Value).ShouldBe(Value);

        store.Register(Thread, Agent, Token());

        store.Redact(Thread, $"token={Value}").ShouldBe($"token={Marker}");
        store.Redact(Thread, Convert.ToBase64String(Encoding.UTF8.GetBytes(Value))).ShouldBe(Marker);
        store.Redact(Thread, Convert.ToHexString(Encoding.UTF8.GetBytes(Value))).ShouldBe(Marker);
        store.RedactAll(Value).ShouldBe(Marker);
        store.Redact(OtherThread, Value).ShouldBe(Value);
    }

    [Fact]
    public void Registrations_end_24_hours_after_the_last_use()
    {
        var (store, clock) = Create();
        store.Register(Thread, Agent, Token());
        clock.Advance(TimeSpan.FromHours(20));
        store.Register(Thread, Agent, Token());
        clock.Advance(TimeSpan.FromHours(20));
        store.Redact(Thread, Value).ShouldBe(Marker);

        clock.Advance(TimeSpan.FromHours(4));

        store.Redact(Thread, Value).ShouldBe(Value);
    }

    [Fact]
    public void Registrations_end_when_the_secret_or_the_variables_change()
    {
        var (store, _) = Create();
        store.Register(Thread, Agent, Token());
        store.Register(OtherThread, Agent, Token());

        // The next resolve sees another value: the old one ends in that thread.
        store.Register(Thread, Agent, Token("rotated-sample-value"));
        store.Redact(Thread, Value).ShouldBe(Value);
        store.Redact(Thread, "rotated-sample-value").ShouldBe(Marker);
        store.Redact(OtherThread, Value).ShouldBe(Marker);

        // The secret was rotated or deleted: every thread.
        store.SecretChanged(SecretId);
        store.Redact(OtherThread, Value).ShouldBe(Value);
        store.Redact(Thread, "rotated-sample-value").ShouldBe("rotated-sample-value");

        // The variables were saved: every thread of the agent.
        store.Register(Thread, Agent, Token());
        store.ForgetAgent(Agent);
        store.Redact(Thread, Value).ShouldBe(Value);

        // A variable that was removed.
        store.Register(Thread, Agent, Token());
        store.Register(Thread, Agent, []);
        store.Redact(Thread, Value).ShouldBe(Value);

        // The thread was deleted or archived.
        store.Register(Thread, Agent, Token());
        store.RemoveThread(Thread);
        store.Redact(Thread, Value).ShouldBe(Value);
    }

    [Fact]
    public void Session_secrets_and_agent_variables_are_redacted_together()
    {
        var (store, clock) = Create();
        var now = clock.GetUtcNow();
        store.Set(new SessionSecretInfo("NPM_TOKEN", Thread, Agent, Guid.CreateVersion7(), now, now.AddHours(1), []), Encoding.UTF8.GetBytes("npm-session-sample-value"));
        store.Register(Thread, Agent, Token());

        store.Redact(Thread, $"{Value} npm-session-sample-value").ShouldBe($"{Marker} [secret:NPM_TOKEN]");
    }
}
