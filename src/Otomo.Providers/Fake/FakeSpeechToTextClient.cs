using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Otomo.Providers.Fake;

/// <summary>The fake provider's transcription (spec 29 §5.3): reads the audio and answers a fixed text with usage.</summary>
public sealed class FakeSpeechToTextClient(string modelId, string transcript) : ISpeechToTextClient
{
    public const string DefaultTranscript = "This is a fake transcript.";

    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audioSpeechStream);
        await audioSpeechStream.CopyToAsync(Stream.Null, cancellationToken);
        return new SpeechToTextResponse(transcript)
        {
            ModelId = modelId,
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 },
        };
    }

    public async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
        Stream audioSpeechStream, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetTextAsync(audioSpeechStream, options, cancellationToken);
        foreach (var update in response.ToSpeechToTextResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose() { }
}
