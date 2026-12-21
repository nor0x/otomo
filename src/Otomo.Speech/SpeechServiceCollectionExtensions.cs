using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Otomo.Speech;

public static class SpeechServiceCollectionExtensions
{
    /// <summary>
    /// Registers speech to text (spec 29): options, the model catalog and store, the Whisper engine, the local queue and
    /// the transcriber. The host sets <see cref="SpeechOptions.ModelsDir"/> and registers the providers area.
    /// </summary>
    public static IServiceCollection AddOtomoSpeech(this IServiceCollection services, IConfiguration configuration, Func<IServiceProvider, string> modelsDir)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(modelsDir);
        services.AddOptions<SpeechOptions>()
            .Bind(configuration.GetSection(SpeechOptions.Section))
            .Validate(o => o.MaxAudioSeconds is >= 5 and <= 3600 && o.LocalConcurrency is >= 1 and <= 16 && Uri.TryCreate(o.ModelBaseUrl, UriKind.Absolute, out _),
                "Otomo:Speech needs MaxAudioSeconds between 5 and 3600, LocalConcurrency between 1 and 16 and an absolute ModelBaseUrl.")
            .ValidateOnStart();
        services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<SpeechOptions>>(sp =>
            new Microsoft.Extensions.Options.PostConfigureOptions<SpeechOptions>(null, o =>
            {
                if (string.IsNullOrWhiteSpace(o.ModelsDir))
                {
                    o.ModelsDir = modelsDir(sp);
                }
            }));
        // No overall timeout: models are hundreds of MB; a stalled read ends the download instead (spec 29 §6.3).
        services.AddHttpClient(LocalSpeechModels.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.TryAddSingleton(LocalSpeechModelCatalog.BuiltIn);
        services.TryAddSingleton<ILocalSpeechModels, LocalSpeechModels>();
        services.TryAddSingleton<ILocalSpeechEngine, WhisperLocalSpeechEngine>();
        services.TryAddSingleton<LocalSpeechQueue>();
        services.TryAddScoped<ISpeechTranscriber, SpeechTranscriber>();
        return services;
    }
}
