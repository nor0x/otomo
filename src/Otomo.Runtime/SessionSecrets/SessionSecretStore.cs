using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;

namespace Otomo.Runtime.SessionSecrets;

/// <summary>
/// The in-memory <see cref="ISessionSecretStore"/> (spec 30 §5, §6.8). One timer fires at the next expiry, removes and
/// zeroes what expired and emits <see cref="SessionSecretEvents.Expired"/>; reads ignore expired secrets in between.
/// It also is the <see cref="ISecretRedactor"/>. It takes no logger: logging redacts through it, and a logger here would
/// make the logger factory depend on itself.
/// </summary>
public sealed partial class SessionSecretStore(
    TimeProvider time,
    IOptions<SessionSecretOptions> options,
    IServiceScopeFactory scopes) : ISessionSecretStore, ISecretRedactor, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private ITimer? _timer;
    private DateTimeOffset? _timerDue;
    private bool _disposed;

    public void Set(SessionSecretInfo info, ReadOnlySpan<byte> value)
    {
        ArgumentNullException.ThrowIfNull(info);
        var limits = options.Value;
        if (value.IsEmpty || value.Length > limits.MaxValueBytes)
        {
            throw OtomoException.Validation("invalid_secret_value", $"A secret must have between 1 and {limits.MaxValueBytes:N0} bytes.");
        }
        if (info.ExpiresAt <= time.GetUtcNow())
        {
            throw OtomoException.Validation("invalid_ttl", "The secret would expire immediately.");
        }
        var key = new Key(info.ThreadId, info.AgentId, info.Name);
        var stored = info with { AllowedHosts = [.. info.AllowedHosts] };
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = time.GetUtcNow();
            if (_entries.TryGetValue(key, out var old))
            {
                old.Value.Clear();
            }
            else if (_entries.Count(e => e.Key.ThreadId == info.ThreadId && e.Value.Info.ExpiresAt > now) >= limits.MaxPerThread)
            {
                throw OtomoException.Conflict("too_many_secrets", $"A conversation can have at most {limits.MaxPerThread} session secrets.");
            }
            var secret = new SessionSecretValue(info.Name, value);
            var patterns = SecretRedaction.PatternsOf(secret.Reveal(), limits.MinRedactableLength).Select(p => new SecretPattern(p, info.Name)).ToArray();
            _entries[key] = new Entry(stored, secret, patterns);
            ScheduleLocked();
        }
        Publish(SessionSecretEvents.Provided, stored);
    }

    public bool TryGet(Guid threadId, Guid agentId, string name, out SessionSecretValue value)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(new Key(threadId, agentId, name), out var entry) && entry.Info.ExpiresAt > time.GetUtcNow())
            {
                value = entry.Value;
                return true;
            }
        }
        value = null!;
        return false;
    }

    public IReadOnlyList<SessionSecretInfo> List(Guid threadId, Guid? agentId = null)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            return [.. _entries.Values
                .Where(e => e.Info.ThreadId == threadId && (agentId is null || e.Info.AgentId == agentId) && e.Info.ExpiresAt > now)
                .Select(e => e.Info)
                .OrderBy(i => i.AgentId)
                .ThenBy(i => i.Name, StringComparer.Ordinal)];
        }
    }

    public bool Remove(Guid threadId, Guid agentId, string name)
    {
        Entry? removed;
        lock (_lock)
        {
            if (!_entries.Remove(new Key(threadId, agentId, name), out var entry))
            {
                return false;
            }
            entry.Value.Clear();
            removed = entry;
            ScheduleLocked();
        }
        Publish(SessionSecretEvents.Forgotten, removed.Info);
        return true;
    }

    public void RemoveThread(Guid threadId)
    {
        List<Entry> removed;
        lock (_lock)
        {
            removed = [.. _entries.Where(e => e.Key.ThreadId == threadId).Select(e => e.Value)];
            foreach (var entry in removed)
            {
                _entries.Remove(new Key(threadId, entry.Info.AgentId, entry.Info.Name));
                entry.Value.Clear();
            }
            ScheduleLocked();
        }
        foreach (var entry in removed)
        {
            Publish(SessionSecretEvents.Forgotten, entry.Info);
        }
    }

    public IReadOnlyDictionary<string, string> EnvFor(Guid threadId, Guid agentId)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            return _entries.Values
                .Where(e => e.Info.ThreadId == threadId && e.Info.AgentId == agentId && e.Info.ExpiresAt > now)
                .ToDictionary(e => e.Info.Name, e => e.Value.Reveal(), StringComparer.Ordinal);
        }
    }

    public string Redact(Guid threadId, string text) => SecretRedaction.Apply(text, PatternsFor(threadId));

    public System.Text.Json.JsonElement Redact(Guid threadId, System.Text.Json.JsonElement json) => SecretRedaction.Apply(json, PatternsFor(threadId));

    public string RedactAll(string text) => SecretRedaction.Apply(text, PatternsFor(null));

    /// <summary>
    /// The patterns of a thread's secrets (or all), longest first across secrets. Expired secrets are included until the
    /// timer removes them: a value leaked just before its expiry is still hidden.
    /// </summary>
    private SecretPattern[] PatternsFor(Guid? threadId)
    {
        lock (_lock)
        {
            if (_entries.Count == 0)
            {
                return [];
            }
            return [.. _entries.Values
                .Where(e => threadId is null || e.Info.ThreadId == threadId)
                .SelectMany(e => e.Patterns)
                .OrderByDescending(p => p.Text.Length)
                .ThenBy(p => p.Text, StringComparer.Ordinal)];
        }
    }

    /// <summary>Removes and zeroes what expired; runs on the timer.</summary>
    private void Sweep()
    {
        List<Entry> expired;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            var now = time.GetUtcNow();
            expired = [.. _entries.Values.Where(e => e.Info.ExpiresAt <= now)];
            foreach (var entry in expired)
            {
                _entries.Remove(new Key(entry.Info.ThreadId, entry.Info.AgentId, entry.Info.Name));
                entry.Value.Clear();
            }
            _timerDue = null;
            ScheduleLocked();
        }
        foreach (var entry in expired)
        {
            Publish(SessionSecretEvents.Expired, entry.Info);
        }
    }

    /// <summary>Points the timer at the earliest expiry.</summary>
    private void ScheduleLocked()
    {
        if (_entries.Count == 0)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timerDue = null;
            return;
        }
        var next = _entries.Values.Min(e => e.Info.ExpiresAt);
        if (_timerDue == next)
        {
            return;
        }
        _timerDue = next;
        var delay = next - time.GetUtcNow();
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }
        if (_timer is null)
        {
            _timer = time.CreateTimer(_ => Sweep(), null, delay, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    public event EventHandler<SessionSecretChange>? Changed;

    private void Publish(string type, SessionSecretInfo info)
    {
        try
        {
            Changed?.Invoke(this, new SessionSecretChange(type, info));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A listener's failure doesn't undo the change.
        }
        _ = PublishAsync(type, info);
    }

    private async Task PublishAsync(string type, SessionSecretInfo info)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IEventPublisher>() is { } events)
            {
                await events.PublishAsync(RuntimeTopics.Thread(info.ThreadId), type, info, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Events only refresh open chats; the store has changed already.
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<ILogger<SessionSecretStore>>() is { } log)
                {
                    LogPublishFailed(log, ex, type, info.ThreadId);
                }
            }
            catch (Exception logEx) when (logEx is not OutOfMemoryException)
            {
                // Nothing more to do.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            foreach (var entry in _entries.Values)
            {
                entry.Value.Clear();
            }
            _entries.Clear();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing {EventType} for thread {ThreadId} failed")]
    private static partial void LogPublishFailed(ILogger logger, Exception ex, string eventType, Guid threadId);

    private readonly record struct Key(Guid ThreadId, Guid AgentId, string Name);

    private sealed record Entry(SessionSecretInfo Info, SessionSecretValue Value, SecretPattern[] Patterns);
}
