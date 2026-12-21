using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Providers.Pipeline;

/// <summary>
/// One call's view of a cached transcription pipeline (spec 29 §5.3): records a usage record with
/// <see cref="ModelPurpose.Transcription"/> after each answer (tokens when the provider reports them) and turns
/// provider failures into <see cref="ModelCallException"/>. Disposing it leaves the shared pipeline alone.
/// </summary>
public sealed class MeteredSpeechToTextClient(
    ISpeechToTextClient inner, UsageRecorder recorder, ProviderConnection connection, string modelId, ModelCallContext context,
    Func<Exception, ModelCallException> classify) : ISpeechToTextClient
{
    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        SpeechToTextResponse response;
        try
        {
            response = await inner.GetTextAsync(audioSpeechStream, options, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OtomoException)
        {
            throw classify(ex);
        }
        await recorder.RecordAsync(connection, modelId, context, response.Usage ?? new UsageDetails(), cancellationToken);
        return response;
    }

    public async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
        Stream audioSpeechStream, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // otomo transcribes whole recordings (spec 29 §6.4); a stream is the whole answer as updates.
        var response = await GetTextAsync(audioSpeechStream, options, cancellationToken);
        foreach (var update in response.ToSpeechToTextResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : inner.GetService(serviceType!, serviceKey);

    public void Dispose() { }
}
