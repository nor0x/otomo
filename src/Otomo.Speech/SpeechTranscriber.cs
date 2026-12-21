using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Providers;
using Otomo.Providers.Catalog;

namespace Otomo.Speech;

/// <summary>Whether speech settings can transcribe now (spec 28 §6.1); <see cref="Reason"/> is an error code.</summary>
public sealed record SpeechReadiness(bool Ready, string? Reason, string? Message)
{
    public static SpeechReadiness Yes { get; } = new(true, null, null);

    public static SpeechReadiness No(string reason, string message) => new(false, reason, message);

    /// <summary>The <c>409</c> a transcription answers when not ready.</summary>
    public OtomoException ToException() => OtomoException.Conflict(Reason ?? "speech_off", Message ?? "Voice input is off.");
}

/// <summary>One transcription's result (spec 28 §5.2 <c>TranscriptionDto</c>).</summary>
public sealed record Transcript(string Text, TimeSpan Duration, string Engine);

/// <summary>The server's entry point for speech to text (spec 28 §5.4, §6.4). Scoped.</summary>
public interface ISpeechTranscriber
{
    Task<SpeechReadiness> CheckAsync(SpeechSettings settings, CancellationToken ct);

    Task<Transcript> TranscribeAsync(SpeechSettings settings, SpeechAudio audio, string? language, CancellationToken ct);
}

/// <summary>
/// Picks the engine of the mode, checks readiness first and never stores or logs audio or text (spec 28 §6.4): logs carry
/// engine, model, duration and elapsed time only.
/// </summary>
public sealed class SpeechTranscriber(
    IProviderStore providers,
    IModelClientFactory clients,
    ProviderAdapters adapters,
    ILocalSpeechModels models,
    ILocalSpeechEngine engine,
    LocalSpeechQueue queue,
    IOptions<SpeechOptions> options,
    ILogger<SpeechTranscriber> logger) : ISpeechTranscriber
{
    public const string LocalEngine = "local";
    public const string HostedEngine = "hosted";

    public async Task<SpeechReadiness> CheckAsync(SpeechSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        switch (settings.Mode)
        {
            case SpeechMode.Local:
                if (!engine.IsAvailable)
                {
                    return SpeechReadiness.No("speech_local_unavailable", "The local speech engine cannot run on this server.");
                }
                return models.PathOf(settings.LocalModel) is null
                    ? SpeechReadiness.No("speech_model_missing", $"The local speech model '{settings.LocalModel}' is not downloaded yet.")
                    : SpeechReadiness.Yes;
            case SpeechMode.Hosted:
                if (settings.HostedModel is not { } model || string.IsNullOrWhiteSpace(model.ModelId))
                {
                    return SpeechReadiness.No("speech_model_missing", "Choose a transcription model in Settings → Speech.");
                }
                var connection = await providers.GetConnectionAsync(model.ConnectionId, ct);
                if (connection is null)
                {
                    return SpeechReadiness.No("speech_model_missing", "The transcription model's provider connection no longer exists.");
                }
                if (!connection.Enabled)
                {
                    return SpeechReadiness.No("provider_disabled", $"The provider connection {connection.Name} is disabled.");
                }
                return SpeechSupport.Offers(connection.Kind) && adapters.IsAvailable(connection.Kind)
                    ? SpeechReadiness.Yes
                    : SpeechReadiness.No("speech_not_supported", $"{connection.Name} does not offer speech to text.");
            default:
                return SpeechReadiness.No("speech_off", "Voice input is off. Turn it on in Settings → Speech.");
        }
    }

    public async Task<Transcript> TranscribeAsync(SpeechSettings settings, SpeechAudio audio, string? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(audio);
        var readiness = await CheckAsync(settings, ct);
        if (!readiness.Ready)
        {
            throw readiness.ToException();
        }
        audio.CheckDuration(options.Value.MaxAudioSeconds);
        language ??= settings.Language;
        var watch = Stopwatch.StartNew();
        string text;
        string engineName;
        string modelName;
        if (settings.Mode == SpeechMode.Local)
        {
            engineName = LocalEngine;
            modelName = settings.LocalModel;
            var path = models.PathOf(settings.LocalModel)!;
            text = await queue.RunAsync(async token =>
            {
                await using var wav = audio.OpenRead();
                try
                {
                    return await engine.TranscribeAsync(path, wav, language, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OtomoException)
                {
                    logger.LogWarning(ex, "The local speech engine failed with model {SpeechModel}", settings.LocalModel);
                    throw new OtomoException("speech_failed", "The local speech engine could not transcribe the recording.", 502, ex);
                }
            }, ct);
        }
        else
        {
            engineName = HostedEngine;
            var model = settings.HostedModel!;
            modelName = model.ModelId;
            var client = await clients.GetSpeechToTextClientAsync(model, new ModelCallContext(ModelPurpose.Transcription), ct);
            await using var wav = audio.OpenRead();
            var response = await client.GetTextAsync(wav, new SpeechToTextOptions { SpeechLanguage = language, ModelId = model.ModelId }, ct);
            text = TranscriptText.Clean([response.Text ?? ""]);
        }
        logger.LogInformation("Transcribed {Seconds:0.0} s of audio with the {SpeechEngine} engine ({SpeechModel}) in {ElapsedMs} ms",
            audio.Duration.TotalSeconds, engineName, modelName, watch.ElapsedMilliseconds);
        return new Transcript(text, audio.Duration, engineName);
    }
}
