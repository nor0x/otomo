using Serilog.Core;
using Serilog.Events;

namespace Otomo.Server.Observability;

/// <summary>
/// Drops properties named like <c>*token*</c>, <c>*secret*</c>, <c>*password*</c>, <c>*apikey*</c>, <c>*privatekey*</c>,
/// <c>*authorization*</c> or <c>*vapid*</c> from every log
/// event, also inside destructured objects and dictionaries (spec 18 §6). Token counts (<c>InputTokens</c>,
/// <c>OutputTokenCount</c>, ...) are numbers, not secrets, and stay. The token in a webhook URL (<c>/api/hooks/…</c>) is
/// replaced by <c>***</c> in every string value.
/// </summary>
public sealed class RedactingEnricher : ILogEventEnricher
{
    private static readonly string[] Markers = ["token", "secret", "password", "apikey", "api_key", "api-key", "privatekey", "private_key", "authorization", "vapid", "verifier", "oauthcode", "authcode"];

    public static bool IsSensitive(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.EndsWith("Tokens", StringComparison.OrdinalIgnoreCase) || name.EndsWith("TokenCount", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return Markers.Any(m => name.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            if (IsSensitive(name))
            {
                logEvent.RemovePropertyIfPresent(name);
            }
            else if (Clean(value) is { } cleaned && !ReferenceEquals(cleaned, value))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, cleaned));
            }
        }
    }

    /// <summary>The value without sensitive members; the same instance when nothing was removed.</summary>
    private static LogEventPropertyValue Clean(LogEventPropertyValue value)
    {
        switch (value)
        {
            case StructureValue structure:
                {
                    var changed = false;
                    var properties = new List<LogEventProperty>(structure.Properties.Count);
                    foreach (var property in structure.Properties)
                    {
                        if (IsSensitive(property.Name))
                        {
                            changed = true;
                            continue;
                        }
                        var inner = Clean(property.Value);
                        changed |= !ReferenceEquals(inner, property.Value);
                        properties.Add(ReferenceEquals(inner, property.Value) ? property : new LogEventProperty(property.Name, inner));
                    }
                    return changed ? new StructureValue(properties, structure.TypeTag) : structure;
                }
            case DictionaryValue dictionary:
                {
                    var changed = false;
                    var elements = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Elements.Count);
                    foreach (var (key, element) in dictionary.Elements)
                    {
                        if (key.Value is string name && IsSensitive(name))
                        {
                            changed = true;
                            continue;
                        }
                        var inner = Clean(element);
                        changed |= !ReferenceEquals(inner, element);
                        elements.Add(new(key, inner));
                    }
                    return changed ? new DictionaryValue(elements) : dictionary;
                }
            case SequenceValue sequence:
                {
                    var items = sequence.Elements.Select(Clean).ToList();
                    return items.Where((item, i) => !ReferenceEquals(item, sequence.Elements[i])).Any() ? new SequenceValue(items) : sequence;
                }
            case ScalarValue { Value: string text } when text.Contains("/api/hooks/", StringComparison.OrdinalIgnoreCase):
                // Webhook URLs carry their token in the path (spec 16 §8).
                return new ScalarValue(Endpoints.WebhookEndpoints.Redact(text));
            default:
                return value;
        }
    }
}
