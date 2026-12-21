namespace Otomo.Speech;

/// <summary><c>Otomo:Speech</c> (spec 29 §8).</summary>
public sealed class SpeechOptions
{
    public const string Section = "Otomo:Speech";

    /// <summary>Longest recording; also the SPA's auto-stop.</summary>
    public int MaxAudioSeconds { get; set; } = 300;

    /// <summary>Where local models are downloaded from; the catalog's file name is appended.</summary>
    public string ModelBaseUrl { get; set; } = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";

    /// <summary>whisper.cpp threads per transcription; null means half the processors, at least one.</summary>
    public int? Threads { get; set; }

    /// <summary>Local transcriptions at once.</summary>
    public int LocalConcurrency { get; set; } = 1;

    /// <summary>The folder of downloaded models, <c>&lt;DataDir&gt;/speech/models</c>; set by the host.</summary>
    public string ModelsDir { get; set; } = "";

    /// <summary>Requests that may wait for a local transcription slot before <c>speech_busy</c>.</summary>
    public const int MaxWaiting = 4;

    public int EffectiveThreads => Threads is > 0 ? Threads.Value : Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>The request body limit of the transcription endpoint (spec 29 §5.1).</summary>
    public long MaxRequestBytes => ((long)MaxAudioSeconds * SpeechAudio.BytesPerSecond) + (64 * 1024);
}
