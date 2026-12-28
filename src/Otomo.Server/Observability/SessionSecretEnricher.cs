using Otomo.Runtime.SessionSecrets;
using Serilog.Core;
using Serilog.Events;

namespace Otomo.Server.Observability;

/// <summary>
/// Replaces session secret values in every string property of a log event, also inside destructured objects (spec 30
/// §6.6). Logs belong to no one thread, so every secret of the process is used. <see cref="SessionSecretSink"/> does the
/// message template and the exception text.
/// </summary>
public sealed class SessionSecretEnricher(ISecretRedactor redactor) : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            var cleaned = Clean(value);
            if (!ReferenceEquals(cleaned, value))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, cleaned));
            }
        }
    }

    private LogEventPropertyValue Clean(LogEventPropertyValue value)
    {
        switch (value)
        {
            case ScalarValue { Value: string text }:
                {
                    var redacted = redactor.RedactAll(text);
                    return ReferenceEquals(redacted, text) ? value : new ScalarValue(redacted);
                }
            case StructureValue structure:
                {
                    var properties = structure.Properties.Select(p => (Property: p, Value: Clean(p.Value))).ToList();
                    return properties.All(p => ReferenceEquals(p.Value, p.Property.Value))
                        ? structure
                        : new StructureValue([.. properties.Select(p => ReferenceEquals(p.Value, p.Property.Value) ? p.Property : new LogEventProperty(p.Property.Name, p.Value))], structure.TypeTag);
                }
            case DictionaryValue dictionary:
                {
                    var elements = dictionary.Elements.Select(e => (e.Key, Value: Clean(e.Value), Original: e.Value)).ToList();
                    return elements.All(e => ReferenceEquals(e.Value, e.Original))
                        ? dictionary
                        : new DictionaryValue([.. elements.Select(e => new KeyValuePair<ScalarValue, LogEventPropertyValue>(e.Key, e.Value))]);
                }
            case SequenceValue sequence:
                {
                    var items = sequence.Elements.Select(Clean).ToList();
                    return items.Where((item, i) => !ReferenceEquals(item, sequence.Elements[i])).Any() ? new SequenceValue(items) : sequence;
                }
            default:
                return value;
        }
    }
}
