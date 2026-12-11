using Microsoft.Extensions.Logging;

namespace Otomo.Durable;

/// <summary>
/// Sends committed outbox rows in ID order and marks them published (spec 07 §5.7). Rows are read by "unpublished",
/// not by a cursor, so a row committed after a higher ID is not skipped. One drain runs at a time.
/// </summary>
public sealed class OutboxDispatcher(IDurableStorage storage, TimeProvider time, ILogger<OutboxDispatcher> log) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Publishes every unpublished row. A failed publish stops the drain; the row is retried next time.</summary>
    public async Task<int> DrainAsync(Func<OutboxRecord, CancellationToken, ValueTask> publish, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(publish);
        await _gate.WaitAsync(ct);
        try
        {
            var sent = 0;
            while (true)
            {
                var rows = await storage.ReadOutboxAsync(0, 200, ct);
                if (rows.Count == 0)
                {
                    return sent;
                }
                var done = new List<long>(rows.Count);
                try
                {
                    foreach (var row in rows)
                    {
                        await publish(row, ct);
                        done.Add(row.Id);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    log.LogWarning(ex, "Publishing outbox events failed; they are retried later");
                    await storage.MarkPublishedAsync(done, time.GetUtcNow(), ct);
                    return sent + done.Count;
                }
                await storage.MarkPublishedAsync(done, time.GetUtcNow(), ct);
                sent += done.Count;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
