using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.Tests;

/// <summary>An <see cref="EmbeddedServerManager"/> over fakes of every abstraction it uses.</summary>
internal sealed class EmbeddedServerFakes : IDisposable
{
    public const string DataDir = "/fake/appdata/otomo";

    public EmbeddedServerFakes()
    {
        Client.Launcher = Launcher;
        Manager = Create();
        Manager.StateChanged += (_, state) => States.Enqueue(state);
    }

    public FakeServerLauncher Launcher { get; } = new();
    public FakeServerClient Client { get; } = new();
    public FakeServerFiles Files { get; } = new();
    public FakePorts Ports { get; } = new();
    public ActiveConnection Connection { get; } = new();
    public ManualTime Time { get; } = new();
    public ListLogger<EmbeddedServerManager> Log { get; } = new();
    public EmbeddedServerManager Manager { get; private set; }
    public ConcurrentQueue<EmbeddedServerState> States { get; } = new();

    public string TokenPath => Path.Combine(DataDir, EmbeddedServerManager.TokenFileName);
    public string InfoPath => Path.Combine(DataDir, EmbeddedServerManager.InfoFileName);
    public string SettingsPath => Path.Combine(DataDir, EmbeddedServerManager.SettingsFileName);

    /// <summary>A second manager on the same files and processes: the next app run.</summary>
    public EmbeddedServerManager NextAppRun()
    {
        Manager.Dispose();
        Manager = Create();
        return Manager;
    }

    public void Dispose() => Manager.Dispose();

    /// <summary>Waits (in real time, without moving the clock) until <paramref name="condition"/> holds.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException($"Timed out waiting for {what}.");
    }

    /// <summary>Moves the clock in steps until <paramref name="condition"/> holds.</summary>
    public async Task AdvanceUntil(Func<bool> condition, TimeSpan step, TimeSpan max, string what)
    {
        var moved = TimeSpan.Zero;
        while (!condition())
        {
            if (moved > max)
            {
                throw new TimeoutException($"{what} did not happen within {max} of fake time.");
            }
            Time.Advance(step);
            moved += step;
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }

    private EmbeddedServerManager Create() =>
        new(new FixedAppData(DataDir), Launcher, Client, Files, Ports, Connection, Time, Log);

    private sealed class FixedAppData(string path) : IAppDataFolder
    {
        public string Path => path;
    }
}

internal sealed class FakeServerLauncher : IServerProcessLauncher
{
    private int _nextId = 1000;

    public ConcurrentQueue<FakeServerProcess> Started { get; } = new();
    public ConcurrentDictionary<int, FakeServerProcess> Running { get; } = new();
    public bool NotFound { get; set; }

    /// <summary>Lines each started process writes at once.</summary>
    public List<string> OutputOnStart { get; } = [];

    public FakeServerProcess Last => Started.Last();

    public IServerProcess Start(IReadOnlyList<string> arguments, Action<string> onOutput)
    {
        if (NotFound)
        {
            throw new EmbeddedServerNotFoundException("otomo-server was not found; looked at: /fake/server/otomo-server");
        }
        var process = new FakeServerProcess(Interlocked.Increment(ref _nextId), [.. arguments], this);
        foreach (var line in OutputOnStart)
        {
            onOutput(line);
        }
        Running[process.Id] = process;
        Started.Enqueue(process);
        return process;
    }

    public IServerProcess? Attach(int processId) =>
        Running.TryGetValue(processId, out var process) && !process.Exited.IsCompleted ? process.AttachedCopy() : null;

    /// <summary>A process left running by an earlier app run.</summary>
    public FakeServerProcess AddKeptProcess(int id)
    {
        var process = new FakeServerProcess(id, [], this);
        Running[id] = process;
        return process;
    }
}

internal sealed class FakeServerProcess(int id, IReadOnlyList<string> arguments, FakeServerLauncher launcher) : IServerProcess
{
    private readonly TaskCompletionSource<int?> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Id { get; } = id;
    public IReadOnlyList<string> Arguments { get; } = arguments;
    public Task<int?> Exited => _exited.Task;
    public bool Killed { get; private set; }
    public bool IgnoresKill { get; set; }

    public string Argument(string name)
    {
        var index = Arguments.ToList().IndexOf(name);
        return index >= 0 && index + 1 < Arguments.Count ? Arguments[index + 1] : throw new InvalidOperationException($"{name} missing");
    }

    public void Exit(int? code)
    {
        launcher.Running.TryRemove(Id, out _);
        _exited.TrySetResult(code);
    }

    public void Kill()
    {
        Killed = true;
        if (!IgnoresKill)
        {
            Exit(137);
        }
    }

    public FakeServerProcess AttachedCopy() => this;

    public void Dispose()
    {
    }
}

internal sealed class FakeServerClient : IEmbeddedServerClient
{
    public FakeServerLauncher? Launcher { get; set; }

    /// <summary>Whether <c>/health/ready</c> answers (by default yes, at once).</summary>
    public Func<Uri, bool> Ready { get; set; } = _ => true;

    public Func<Uri, string, bool> AcceptsToken { get; set; } = (_, _) => true;

    /// <summary>Whether the server accepts the shutdown request; by default it does, and the process then exits.</summary>
    public bool AcceptsShutdown { get; set; } = true;

    public bool ExitsOnShutdown { get; set; } = true;

    public ConcurrentQueue<(Uri Url, string Token)> ShutdownRequests { get; } = new();

    public int ReadyProbes;

    public Task<bool> IsReadyAsync(Uri baseUrl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref ReadyProbes);
        return Task.FromResult(Ready(baseUrl));
    }

    public Task<bool> AcceptsTokenAsync(Uri baseUrl, string token, CancellationToken ct) =>
        Task.FromResult(AcceptsToken(baseUrl, token));

    /// <summary>What <c>GET /api/me</c> says about the owner's password; null when it does not answer.</summary>
    public bool? OwnerHasPassword { get; set; }

    public Task<bool?> OwnerHasPasswordAsync(Uri baseUrl, string token, CancellationToken ct) =>
        Task.FromResult(AcceptsToken(baseUrl, token) ? OwnerHasPassword : null);

    public Task<bool> RequestShutdownAsync(Uri baseUrl, string token, CancellationToken ct)
    {
        ShutdownRequests.Enqueue((baseUrl, token));
        if (AcceptsShutdown && ExitsOnShutdown)
        {
            foreach (var process in Launcher!.Running.Values.ToList())
            {
                process.Exit(0);
            }
        }
        return Task.FromResult(AcceptsShutdown);
    }
}

internal sealed class FakeServerFiles : IEmbeddedServerFiles
{
    public ConcurrentDictionary<string, (string Content, bool Secret)> Files { get; } = new();
    public ConcurrentBag<string> Directories { get; } = [];
    public ConcurrentQueue<string> SecretWrites { get; } = new();

    public string? Text(string path) => Files.TryGetValue(path, out var file) ? file.Content : null;

    public Task CreateDirectoryAsync(string path, CancellationToken ct)
    {
        Directories.Add(path);
        return Task.CompletedTask;
    }

    public Task WriteSecretAsync(string path, string content, CancellationToken ct)
    {
        Files[path] = (content, true);
        SecretWrites.Enqueue(path);
        return Task.CompletedTask;
    }

    public Task WriteTextAsync(string path, string content, CancellationToken ct)
    {
        Files[path] = (content, false);
        return Task.CompletedTask;
    }

    public Task<string?> ReadTextAsync(string path, CancellationToken ct) => Task.FromResult(Text(path));

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        Files.TryRemove(path, out _);
        return Task.CompletedTask;
    }
}

internal sealed class FakePorts : ILoopbackPorts
{
    private int _next = 41000;

    public ConcurrentDictionary<int, bool> Taken { get; } = new();

    /// <summary>Ports another program holds on some interface: free on loopback (as far as the fake knows), not on 0.0.0.0.</summary>
    public ConcurrentDictionary<int, bool> TakenElsewhere { get; } = new();

    public int Allocate() => Interlocked.Increment(ref _next);

    public bool IsFree(int port) => !Taken.ContainsKey(port);

    public bool IsFreeOnAllInterfaces(int port) => !Taken.ContainsKey(port) && !TakenElsewhere.ContainsKey(port);
}

/// <summary>A clock that moves only when told to; timers (Task.Delay, WaitAsync) fire as it passes their time.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    private readonly DateTimeOffset _start = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => (GetUtcNow() - _start).Ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_lock)
        {
            target = _now + by;
        }
        while (true)
        {
            Timer? due;
            lock (_lock)
            {
                due = _timers.Where(t => t.DueAt is { } at && at <= target).MinBy(t => t.DueAt);
                if (due is null)
                {
                    _now = target;
                    return;
                }
                _now = due.DueAt!.Value;
                due.DueAt = due.Period is { } period ? _now + period : null;
            }
            due.Fire();
        }
    }

    private sealed class Timer(ManualTime time, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; set; }
        public TimeSpan? Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (time._lock)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : time._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
                if (!time._timers.Contains(this))
                {
                    time._timers.Add(this);
                }
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (time._lock)
            {
                time._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Keeps every log line (message and exception) so tests can check that no token is in them.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
}
