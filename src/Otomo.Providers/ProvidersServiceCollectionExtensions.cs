using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Providers.Adapters;
using Otomo.Providers.Catalog;
using Otomo.Providers.Fake;
using Otomo.Providers.Http;
using Otomo.Providers.Pipeline;

namespace Otomo.Providers;

public static class ProvidersServiceCollectionExtensions
{
    /// <summary>
    /// Registers adapters, the client factory and the catalog. The host registers <see cref="IProviderStore"/> and
    /// <see cref="Core.Abstractions.ISecretStore"/>. The <c>Fake</c> kind is added only when
    /// <c>Otomo:Testing:EnableFakeProvider</c> is true (spec 04 §10).
    /// </summary>
    public static IServiceCollection AddOtomoProviders(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ProviderOptions>()
            .Bind(configuration.GetSection(ProviderOptions.Section))
            .Configure(o =>
            {
                o.PublicBaseUrl = configuration["Otomo:PublicBaseUrl"];
                o.CaptureContent = configuration.GetValue("Otomo:Telemetry:CaptureContent", false);
                o.EnableFakeProvider = configuration.GetValue("Otomo:Testing:EnableFakeProvider", false);
                o.FakeScriptsDir = configuration["Otomo:Testing:FakeScriptsDir"];
                o.FakeTranscript = configuration["Otomo:Testing:FakeTranscript"];
            })
            .Validate(o => o.RequestTimeoutSeconds > 0 && o.MaxRetries is >= 0 and <= 10, "Otomo:Providers needs RequestTimeoutSeconds > 0 and MaxRetries between 0 and 10.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddTransient<ResponseCaptureHandler>();
        services.AddHttpClient(ProviderHttpClients.ClientName).AddHttpMessageHandler<ResponseCaptureHandler>();
        services.TryAddSingleton<ProviderHttpClients>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, OpenAIAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, AnthropicAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, OpenRouterAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, OpenAICompatibleAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, OllamaAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, MistralAdapter>());
        if (configuration.GetValue("Otomo:Testing:EnableFakeProvider", false))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAdapter, FakeProviderAdapter>());
        }
        services.TryAddSingleton<ProviderAdapters>();
        services.TryAddSingleton(KnownModels.Embedded);

        services.TryAddSingleton<RetryDelay>();
        services.TryAddSingleton<UsageRecorder>();
        services.TryAddSingleton<ModelClientFactory>();
        services.TryAddSingleton<IModelClientFactory>(sp => sp.GetRequiredService<ModelClientFactory>());
        services.TryAddScoped<ProviderSecrets>();
        services.TryAddScoped<IModelCatalog, ModelCatalog>();
        return services;
    }
}
