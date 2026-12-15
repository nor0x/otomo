using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared.Tests;

/// <summary>A web host that records native → JS messages and whose page state the test sets.</summary>
internal sealed class FakeWebHost : IOtomoWebHost
{
    private readonly System.Threading.Channels.Channel<string> _messages = System.Threading.Channels.Channel.CreateUnbounded<string>();

    public List<string> Sent { get; } = [];
    public View View => throw new NotSupportedException();
    public WebPageState PageState { get; private set; }

    public event EventHandler<WebPageState>? PageStateChanged;

    public event EventHandler<string>? MessageFromJs
    {
        add { }
        remove { }
    }

    public void SetState(WebPageState state)
    {
        PageState = state;
        PageStateChanged?.Invoke(this, state);
    }

    public async Task<string> NextMessage() =>
        await _messages.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    public Task LoadAsync(WebHostSource source, CancellationToken ct) => Task.CompletedTask;

    public Task SendToJsAsync(string json, CancellationToken ct)
    {
        lock (Sent)
        {
            Sent.Add(json);
        }
        _messages.Writer.TryWrite(json);
        return Task.CompletedTask;
    }
}

/// <summary>A device authenticator whose availability and prompt answers the test sets; it counts prompts and their reasons.</summary>
internal sealed class FakeAuthenticator : IDeviceAuthenticator
{
    public bool Available { get; set; } = true;
    public Queue<DeviceAuthenticationResult> Answers { get; } = new();
    public List<string> Prompts { get; } = [];

    /// <summary>When set, <see cref="IsAvailableAsync"/> waits for it (to interleave lifecycle events).</summary>
    public TaskCompletionSource? AvailabilityGate { get; set; }

    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        if (AvailabilityGate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }
        return Available;
    }

    public Task<DeviceAuthenticationResult> AuthenticateAsync(string reason, CancellationToken ct)
    {
        Prompts.Add(reason);
        if (!Available)
        {
            return Task.FromResult(DeviceAuthenticationResult.Unavailable);
        }
        return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : DeviceAuthenticationResult.Succeeded);
    }
}

/// <summary>A time provider whose wall clock and monotonic clock move separately (a sleeping Android device, a clock set back).</summary>
internal sealed class SplitTime : TimeProvider
{
    public DateTimeOffset Wall { get; set; } = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    public long Ticks { get; set; }

    public override DateTimeOffset GetUtcNow() => Wall;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Ticks;

    /// <summary>Both clocks move by <paramref name="by"/>.</summary>
    public void Advance(TimeSpan by)
    {
        Wall += by;
        Ticks += by.Ticks;
    }
}
