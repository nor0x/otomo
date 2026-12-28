using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Persistence;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace Otomo.Server.Observability;

/// <summary>
/// Serilog setup (spec 18 §5.1): console (pretty in Development, compact JSON otherwise), a rolling file in
/// <c>DataDir/logs</c>, every <see cref="ILogEventSink"/> registered in the services (the database sink), log scopes as
/// properties and the redaction of secret-like properties.
/// </summary>
public static class OtomoLogging
{
    /// <summary>Categories whose events of every level reach the database sink when they belong to an agent.</summary>
    public static readonly string[] AgentCategories = ["Otomo.Runtime", "Otomo.Sandbox", "Otomo.Knowledge"];

    public const string FileName = "otomo-.log";
    public const int RetainedFiles = 14;

    private const string PrettyTemplate =
        "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    public static void AddOtomoLogging(this WebApplicationBuilder builder, bool writeFiles)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var configuration = builder.Configuration;
        var development = builder.Environment.IsDevelopment();
        // Serilog replaces the logger factory. The only other logger provider is OpenTelemetry's, when OTLP is on.
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog((sp, lc) => Configure(lc, configuration, development,
            writeFiles ? sp.GetRequiredService<OtomoDataPaths>().Logs : null, sp.GetServices<ILogEventSink>(),
            OtomoLoggingOptions.ParseLevel(configuration[OtomoLoggingOptions.Section + ":DatabaseMinimumLevel"]),
            sp.GetService<Otomo.Runtime.SessionSecrets.ISecretRedactor>()),
            preserveStaticLogger: true, writeToProviders: OtomoTelemetry.OtlpEndpoint(configuration) is not null);
    }

    /// <summary>
    /// Configures <paramref name="lc"/>. <paramref name="databaseLevel"/> is the database sink's minimum: the logger
    /// lets it through even when the console's level is higher.
    /// </summary>
    public static LoggerConfiguration Configure(
        LoggerConfiguration lc, IConfiguration configuration, bool development, string? logDirectory, IEnumerable<ILogEventSink> sinks,
        LogEventLevel databaseLevel, Otomo.Runtime.SessionSecrets.ISecretRedactor? secrets = null)
    {
        ArgumentNullException.ThrowIfNull(lc);
        ArgumentNullException.ThrowIfNull(sinks);
        var levels = LevelMap.From(configuration);
        foreach (var (source, level) in levels.Overrides)
        {
            lc.MinimumLevel.Override(source, level);
        }
        lc.ReadFrom.Configuration(configuration);
        lc.MinimumLevel.Is(levels.Default < databaseLevel ? levels.Default : databaseLevel);

        // The database sink sees every level of the agent categories; console and file keep the configured levels.
        foreach (var category in AgentCategories)
        {
            lc.MinimumLevel.Override(category, LogEventLevel.Verbose);
        }
        lc.Enrich.FromLogContext()
            .Enrich.With<RedactingEnricher>()
            .Enrich.With(secrets is null ? new NoEnricher() : new SessionSecretEnricher(secrets));
        // Session secret values in templates and exception texts are replaced on the way to every sink (spec 30 §6.6).
        lc.WriteTo.Sink(Serilog.Configuration.LoggerSinkConfiguration.Wrap(
            sink => secrets is null ? sink : new SessionSecretSink(sink, secrets),
            to =>
            {
                to.Logger(local =>
                {
                    local.Filter.ByIncludingOnly(e => e.Level >= levels.For(e));
                    if (development)
                    {
                        local.WriteTo.Console(outputTemplate: PrettyTemplate, formatProvider: System.Globalization.CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        local.WriteTo.Console(new CompactJsonFormatter());
                    }
                    if (logDirectory is not null)
                    {
                        local.WriteTo.File(new CompactJsonFormatter(), Path.Combine(logDirectory, FileName),
                            rollingInterval: RollingInterval.Day, retainedFileCountLimit: RetainedFiles);
                    }
                });
                foreach (var sink in sinks)
                {
                    to.Sink(sink);
                }
            }));
        return lc;
    }
}

/// <summary>
/// The levels the console and the file use: <c>Serilog:MinimumLevel</c> (a level, or <c>Default</c> plus
/// <c>Override</c>) over otomo's defaults.
/// </summary>
public sealed class LevelMap
{
    private LevelMap(LogEventLevel defaultLevel, Dictionary<string, LogEventLevel> overrides)
    {
        Default = defaultLevel;
        Overrides = overrides;
    }

    public LogEventLevel Default { get; }

    public IReadOnlyDictionary<string, LogEventLevel> Overrides { get; }

    public static LevelMap From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Serilog:MinimumLevel");
        var level = Parse(section.Value) ?? Parse(section["Default"]) ?? LogEventLevel.Information;
        var overrides = new Dictionary<string, LogEventLevel>(StringComparer.Ordinal)
        {
            ["Microsoft.AspNetCore"] = LogEventLevel.Warning,
            ["Microsoft.EntityFrameworkCore"] = LogEventLevel.Warning,
            ["Microsoft.Hosting.Lifetime"] = LogEventLevel.Information,
            ["System.Net.Http.HttpClient"] = LogEventLevel.Warning,
        };
        foreach (var child in section.GetSection("Override").GetChildren())
        {
            if (Parse(child.Value) is { } value)
            {
                overrides[child.Key] = value;
            }
        }
        return new LevelMap(level, overrides);
    }

    /// <summary>The level of the event's category: the longest matching override, else the default.</summary>
    public LogEventLevel For(LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var source = e.Properties.TryGetValue(Constants.SourceContextPropertyName, out var value) && value is ScalarValue { Value: string s } ? s : null;
        return For(source);
    }

    public LogEventLevel For(string? source)
    {
        if (source is null)
        {
            return Default;
        }
        var best = -1;
        var level = Default;
        foreach (var (prefix, value) in Overrides)
        {
            if (prefix.Length > best && (source == prefix || (source.StartsWith(prefix, StringComparison.Ordinal) && source[prefix.Length] == '.')))
            {
                best = prefix.Length;
                level = value;
            }
        }
        return level;
    }

    private static LogEventLevel? Parse(string? value) =>
        Enum.TryParse<LogEventLevel>(value, ignoreCase: true, out var level) ? level : null;
}

/// <summary>Stands in for an enricher that isn't configured.</summary>
internal sealed class NoEnricher : Serilog.Core.ILogEventEnricher
{
    public void Enrich(Serilog.Events.LogEvent logEvent, Serilog.Core.ILogEventPropertyFactory propertyFactory)
    {
    }
}
