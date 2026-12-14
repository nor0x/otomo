using System.Collections.Concurrent;

namespace Otomo.Knowledge.Graph;

/// <summary>
/// Serializes changes to a graph's shared entities (spec 11 §9.1): entities are shared by documents, so reading them,
/// merging descriptions and writing them back, and pruning unmentioned ones, run one at a time per graph. otomo is one
/// server process (spec 00), so an in-process lock is enough.
/// </summary>
public sealed class KnowledgeGraphLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> AcquireAsync(Guid graphId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(graphId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
