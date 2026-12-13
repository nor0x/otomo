using System.Diagnostics.Metrics;

namespace Otomo.Server.Observability;

/// <summary>Metrics of the server itself (spec 18 §5.2).</summary>
public static class OtomoServerTelemetry
{
    public const string Name = "Otomo.Server";

    public static readonly Meter Meter = new(Name);
}
