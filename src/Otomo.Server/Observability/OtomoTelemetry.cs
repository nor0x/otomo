using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Providers.Pipeline;
using Otomo.Runtime;
using Otomo.Server.Endpoints;

namespace Otomo.Server.Observability;

/// <summary>
/// OpenTelemetry (spec 18 §5.2): otomo's activity sources and meters plus ASP.NET Core and HttpClient instrumentation
/// are always collected (so <c>Run.TraceId</c> names a real trace); they are exported over OTLP only when
/// <c>Otomo:Telemetry:OtlpEndpoint</c> is set. Logs then go to OTLP too.
/// </summary>
public static class OtomoTelemetry
{
    public const string Section = "Otomo:Telemetry";
    public const string ServiceName = "otomo-server";

    public static readonly string[] ActivitySources =
        [RuntimeTelemetry.Name, DurableTelemetry.Name, ModelClientFactory.ActivitySourceName, "Otomo.Sandbox", "Otomo.Knowledge"];

    public static readonly string[] Meters =
        [RuntimeTelemetry.Name, DurableTelemetry.Name, ModelTelemetry.Name, OtomoServerTelemetry.Name, "Otomo.Sandbox", "Otomo.Knowledge"];

    /// <summary>The OTLP endpoint, or null when telemetry stays in the process.</summary>
    public static string? OtlpEndpoint(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[Section + ":OtlpEndpoint"] is { Length: > 0 } endpoint ? endpoint : null;
    }

    public static void AddOtomoTelemetry(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var endpoint = OtlpEndpoint(builder.Configuration);
        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(ServiceName, serviceVersion: ServerInfo.Version))
            .WithTracing(t => t
                .AddSource(ActivitySources)
                .AddAspNetCoreInstrumentation(o =>
                {
                    o.Filter = context => !context.Request.Path.StartsWithSegments("/health");
                    // A webhook URL carries its token (spec 16 §8): the span keeps the path without it.
                    o.EnrichWithHttpRequest = (activity, request) =>
                    {
                        if (request.Path.StartsWithSegments("/api/hooks"))
                        {
                            activity.SetTag("url.path", Endpoints.WebhookEndpoints.Redact(request.Path.ToString()));
                            activity.DisplayName = Endpoints.WebhookEndpoints.Redact(activity.DisplayName);
                        }
                    };
                })
                .AddHttpClientInstrumentation())
            .WithMetrics(m => m
                .AddMeter(Meters)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation());
        if (endpoint is not null)
        {
            // The exporter reads the standard OTEL_* keys from configuration; this one fills in the endpoint (and the
            // per-signal paths of http/protobuf) unless OTEL_EXPORTER_OTLP_ENDPOINT is set explicitly.
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] ??= endpoint;
            otel.WithLogging(_ => { }, o => o.IncludeScopes = true).UseOtlpExporter();
        }
    }
}
