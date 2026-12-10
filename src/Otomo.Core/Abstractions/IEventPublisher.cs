namespace Otomo.Core.Abstractions;

/// <summary>
/// Publishes ephemeral realtime events (spec 03 §5.7). Durable events are emitted inside a harness commit instead.
/// </summary>
public interface IEventPublisher
{
    ValueTask PublishAsync(string topic, string type, object data, CancellationToken ct);
}
