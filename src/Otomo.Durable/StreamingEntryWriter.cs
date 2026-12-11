using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Otomo.Durable;

/// <summary>
/// Writes one streaming entry (spec 07 §5.5): <see cref="Update"/> coalesces and is flushed at most every
/// <see cref="DurableHarnessOptions.StreamFlushInterval"/>; <see cref="OnDelta"/> goes straight to the ephemeral sink;
/// <see cref="SealAsync"/> writes the final payload and makes the entry immutable.
/// </summary>
public sealed class StreamingEntryWriter : IAsyncDisposable
{
    private readonly TaskExecution _exec;
    private readonly Guid _conversationId;
    private readonly SemaphoreSlim _commitLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private JsonNode? _pending;
    private Task? _flushLoop;
    private bool _sealed;
    private Exception? _flushError;

    internal StreamingEntryWriter(TaskExecution exec, Guid conversationId, long seq)
    {
        _exec = exec;
        _conversationId = conversationId;
        Seq = seq;
    }

    public long Seq { get; }

    /// <summary>Replaces the entry's payload; committed by the next flush.</summary>
    public void Update(JsonNode payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_sealed, this);
            _pending = payload.DeepClone();
            _flushLoop ??= FlushLoopAsync();
        }
    }

    /// <summary>Sends a UI delta now. Deltas are not persisted.</summary>
    public void OnDelta(object delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        _ = PublishDeltaAsync(delta);
    }

    /// <summary>Writes the final payload and seals the entry.</summary>
    public async Task SealAsync(JsonNode finalPayload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(finalPayload);
        Task? loop;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_sealed, this);
            _sealed = true;
            _pending = null;
            loop = _flushLoop;
        }
        await _stop.CancelAsync();
        if (loop is not null)
        {
            await loop;
        }
        await CommitAsync(finalPayload, seal: true, ct);
    }

    /// <summary>Flushes a pending update without sealing; the owner's rerun seals an abandoned entry (spec 06).</summary>
    public async ValueTask DisposeAsync()
    {
        Task? loop;
        JsonNode? pending;
        lock (_gate)
        {
            if (_sealed)
            {
                return;
            }
            _sealed = true;
            loop = _flushLoop;
            pending = _pending;
            _pending = null;
        }
        await _stop.CancelAsync();
        if (loop is not null)
        {
            await loop;
        }
        if (pending is not null && !_exec.LeaseLost.IsCancellationRequested)
        {
            try
            {
                await CommitAsync(pending, seal: false, CancellationToken.None);
            }
            catch (Exception ex) when (ex is DurableCommitException or OperationCanceledException)
            {
                // The task lost its lease; the new owner takes over the entry.
            }
        }
        _stop.Dispose();
        _commitLock.Dispose();
    }

    private async Task FlushLoopAsync()
    {
        await Task.Yield();
        while (true)
        {
            try
            {
                await Task.Delay(_exec.Harness.Options.StreamFlushInterval, _exec.Time, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return; // sealed or disposed: the final write takes over
            }
            JsonNode? payload;
            lock (_gate)
            {
                payload = _pending;
                _pending = null;
            }
            if (payload is not null)
            {
                try
                {
                    await CommitAsync(payload, seal: false, _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is DurableCommitException)
                {
                    _flushError = ex;
                    _exec.Harness.Log.LogWarning(ex, "Flushing streaming entry {Seq} of task {TaskId} failed", Seq, _exec.TaskId);
                    lock (_gate)
                    {
                        _flushLoop = null;
                    }
                    return;
                }
            }
            lock (_gate)
            {
                if (_pending is null || _sealed)
                {
                    _flushLoop = null;
                    return;
                }
            }
        }
    }

    private async Task CommitAsync(JsonNode payload, bool seal, CancellationToken ct)
    {
        if (_flushError is not null && seal)
        {
            throw _flushError;
        }
        await _commitLock.WaitAsync(ct);
        try
        {
            var builder = _exec.NewBuilder();
            builder.UpdateStreamingEntry(_conversationId, Seq, payload, seal);
            await _exec.CommitAsync(builder, ct);
        }
        finally
        {
            _commitLock.Release();
        }
    }

    private async Task PublishDeltaAsync(object delta)
    {
        try
        {
            await _exec.Harness.Sink.PublishDeltaAsync(_conversationId, Seq, delta, _stop.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _exec.Harness.Log.LogDebug(ex, "Publishing a delta of entry {Seq} failed", Seq);
        }
    }
}
