using Otomo.Speech;

namespace Otomo.TestKit;

/// <summary>
/// A local speech engine for tests (spec 29 §10): answers <see cref="Transcript"/>, records each call, and can be held
/// open with <see cref="Gate"/> to test the queue.
/// </summary>
public sealed class FakeLocalSpeechEngine : ILocalSpeechEngine
{
    public const string DefaultTranscript = "Hello from the local engine.";

    public bool IsAvailable { get; set; } = true;

    public string Transcript { get; set; } = DefaultTranscript;

    /// <summary>When set, transcriptions wait for it.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public System.Collections.Concurrent.ConcurrentQueue<(string ModelPath, long Bytes, string? Language)> Calls { get; } = new();

    public System.Collections.Concurrent.ConcurrentQueue<string> Unloaded { get; } = new();

    public async Task<string> TranscribeAsync(string modelPath, Stream wav, string? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wav);
        using var buffer = new MemoryStream();
        await wav.CopyToAsync(buffer, ct);
        Calls.Enqueue((modelPath, buffer.Length, language));
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }
        return Transcript;
    }

    public void Unload(string modelPath) => Unloaded.Enqueue(modelPath);
}
