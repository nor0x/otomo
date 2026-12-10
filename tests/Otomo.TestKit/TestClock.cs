using Microsoft.Extensions.Time.Testing;

namespace Otomo.TestKit;

/// <summary>Helpers for <see cref="FakeTimeProvider"/> so tests share one well-known start instant.</summary>
public static class TestClock
{
    /// <summary>2026-01-01T00:00:00Z, the start time of every <see cref="Create"/> clock.</summary>
    public static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static FakeTimeProvider Create(DateTimeOffset? start = null) => new(start ?? Start);

    /// <summary>Advances the clock by whole minutes.</summary>
    public static FakeTimeProvider AdvanceMinutes(this FakeTimeProvider clock, double minutes)
    {
        ArgumentNullException.ThrowIfNull(clock);
        clock.Advance(TimeSpan.FromMinutes(minutes));
        return clock;
    }
}
