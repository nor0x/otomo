using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whisper.net;

namespace Otomo.Speech;

/// <summary>Runs a local speech model (spec 29 §5.4); Whisper.net in production, a fake in tests. Singleton.</summary>
public interface ILocalSpeechEngine
{
    /// <summary>Whether the native runtime loads on this machine; never throws.</summary>
    bool IsAvailable { get; }

    /// <summary>The transcript of a WAV file of spec 29 §5.1, without whisper's non-speech markers.</summary>
    Task<string> TranscribeAsync(string modelPath, Stream wav, string? language, CancellationToken ct);

    /// <summary>Releases a model (before its file is deleted); transcriptions that use it finish first.</summary>
    void Unload(string modelPath);
}

/// <summary>
/// whisper.cpp through Whisper.net with the CPU runtime (spec 29 §6.2). One factory per model path, created on first
/// use and kept until the model is unloaded or the server stops; a processor per transcription.
/// </summary>
public sealed class WhisperLocalSpeechEngine(IOptions<SpeechOptions> options, ILogger<WhisperLocalSpeechEngine> logger) : ILocalSpeechEngine, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Lease> _factories = new(StringComparer.Ordinal);
    private bool? _available;

    public bool IsAvailable
    {
        get
        {
            lock (_lock)
            {
                if (_available is null)
                {
                    try
                    {
                        var info = WhisperFactory.GetRuntimeInfo();
                        logger.LogDebug("whisper.cpp runtime: {RuntimeInfo}", info);
                        _available = true;
                    }
#pragma warning disable CA1031 // Any failure to load the native library means "not available" (spec 29 §6.2).
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        logger.LogWarning(ex, "The local speech engine (whisper.cpp) cannot load on this machine");
                        _available = false;
                    }
                }
                return _available.Value;
            }
        }
    }

    public async Task<string> TranscribeAsync(string modelPath, Stream wav, string? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(modelPath);
        var lease = Acquire(modelPath);
        try
        {
            await using var processor = lease.Factory.CreateBuilder()
                .WithLanguage(language ?? "auto")
                .WithThreads(options.Value.EffectiveThreads)
                .Build();
            var segments = new List<string>();
            await foreach (var segment in processor.ProcessAsync(wav, ct))
            {
                segments.Add(segment.Text);
            }
            return TranscriptText.Clean(segments);
        }
        finally
        {
            Release(lease);
        }
    }

    public void Unload(string modelPath)
    {
        lock (_lock)
        {
            if (_factories.Remove(modelPath, out var lease))
            {
                lease.Retired = true;
                if (lease.Users == 0)
                {
                    lease.Factory.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var lease in _factories.Values)
            {
                lease.Retired = true;
                if (lease.Users == 0)
                {
                    lease.Factory.Dispose();
                }
            }
            _factories.Clear();
        }
    }

    private Lease Acquire(string modelPath)
    {
        lock (_lock)
        {
            if (!_factories.TryGetValue(modelPath, out var lease))
            {
                // CPU only (spec 29 §1): GPU runtimes are not shipped, and Metal is never initialized.
                lease = new Lease(WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false }));
                _factories[modelPath] = lease;
            }
            lease.Users++;
            return lease;
        }
    }

    private void Release(Lease lease)
    {
        lock (_lock)
        {
            lease.Users--;
            if (lease.Retired && lease.Users == 0)
            {
                lease.Factory.Dispose();
            }
        }
    }

    private sealed class Lease(WhisperFactory factory)
    {
        public WhisperFactory Factory { get; } = factory;
        public int Users { get; set; }
        public bool Retired { get; set; }
    }
}

/// <summary>Joins segments and drops whisper's non-speech markers (spec 29 §6.2).</summary>
public static partial class TranscriptText
{
    public static string Clean(IEnumerable<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var kept = segments
            .Select(s => Marker().Replace(s, " ").Trim())
            .Where(s => s.Length > 0);
        return Spaces().Replace(string.Join(' ', kept), " ").Trim();
    }

    /// <summary>A bracketed or parenthesized phrase such as <c>[BLANK_AUDIO]</c>, <c>(music)</c> or <c>[ Silence ]</c>.</summary>
    [GeneratedRegex(@"\[[^\[\]]{1,40}\]|\((?:[^()]{0,20}\b(?:music|silence|noise|applause|laughs?|laughter|inaudible|blank[_ ]audio|sighs?|coughs?)\b[^()]{0,20})\)|\*[^*]{1,30}\*", RegexOptions.IgnoreCase)]
    private static partial Regex Marker();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}

/// <summary>
/// At most <see cref="SpeechOptions.LocalConcurrency"/> local transcriptions at once and
/// <see cref="SpeechOptions.MaxWaiting"/> waiting; more get <c>503 speech_busy</c> (spec 29 §6.2). Singleton.
/// </summary>
public sealed class LocalSpeechQueue(IOptions<SpeechOptions> options) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.LocalConcurrency));
    private int _waiting;

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (!_slots.Wait(0, CancellationToken.None))
        {
            if (Interlocked.Increment(ref _waiting) > SpeechOptions.MaxWaiting)
            {
                Interlocked.Decrement(ref _waiting);
                throw Core.OtomoException.Unavailable("speech_busy", "The server is transcribing other recordings. Try again in a moment.");
            }
            try
            {
                await _slots.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
            }
        }
        try
        {
            return await work(ct);
        }
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose() => _slots.Dispose();
}
