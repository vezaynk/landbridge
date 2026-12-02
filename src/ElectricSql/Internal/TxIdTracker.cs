using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;

namespace ElectricSql.Internal;

/// <summary>
/// Tracks committed Postgres transaction ids observed on <see cref="ChangeMessage"/>s at completed batch boundaries
/// (matching <c>@electric-sql/client</c>'s <c>matchStream</c> txid check).
/// </summary>
internal sealed class TxIdTracker
{
    private const int MaxRememberedTxIds = 256;

    private readonly object _gate = new();
    private readonly Queue<ulong> _ring = new(MaxRememberedTxIds);
    private readonly HashSet<ulong> _seen = [];
    private readonly HashSet<ulong> _pending = [];
    private readonly List<Waiter> _waiters = [];
    private Exception? _error;

    public void RecordPending(ChangeMessage change)
    {
        if (change.Headers["txids"] is not JsonArray array || array.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var item in array)
            {
                if (TryReadU64(item, out var txid))
                {
                    _pending.Add(txid);
                }
            }
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _pending.Clear();
            _seen.Clear();
            _ring.Clear();
        }
    }

    public void CommitBatch()
    {
        List<TaskCompletionSource>? resolved = null;
        lock (_gate)
        {
            foreach (var txid in _pending)
            {
                Remember(txid);
            }

            _pending.Clear();
            if (_waiters.Count == 0)
            {
                return;
            }

            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                var waiter = _waiters[i];
                if (_seen.Contains(waiter.TxId))
                {
                    _waiters.RemoveAt(i);
                    (resolved ??= []).Add(waiter.Tcs);
                }
            }
        }

        if (resolved is not null)
        {
            foreach (var tcs in resolved)
            {
                tcs.TrySetResult();
            }
        }
    }

    public void Fail(Exception error)
    {
        Waiter[] waiters;
        lock (_gate)
        {
            _error = error;
            waiters = [.. _waiters];
            _waiters.Clear();
        }

        foreach (var w in waiters)
        {
            w.Tcs.TrySetException(error);
        }
    }

    public void Complete()
    {
        var error = new InvalidOperationException("The shape stream stopped before the awaited transaction id arrived.");
        Waiter[] waiters;
        lock (_gate)
        {
            _error ??= error;
            waiters = [.. _waiters];
            _waiters.Clear();
        }

        foreach (var w in waiters)
        {
            w.Tcs.TrySetException(error);
        }
    }

    public async Task WaitAsync(ulong txid, Func<IDisposable> retainSubscription, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource tcs;
        Waiter waiter;
        lock (_gate)
        {
            if (_error is not null)
            {
                ExceptionDispatchInfo.Capture(_error).Throw();
            }

            if (_seen.Contains(txid))
            {
                return;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = new Waiter(txid, tcs);
            _waiters.Add(waiter);
        }

        using var subscription = retainSubscription();
        lock (_gate)
        {
            if (_error is not null)
            {
                _waiters.Remove(waiter);
                ExceptionDispatchInfo.Capture(_error).Throw();
            }

            if (_seen.Contains(txid))
            {
                _waiters.Remove(waiter);
                return;
            }
        }

        using var registration = cancellationToken.Register(() =>
        {
            bool removed;
            lock (_gate)
            {
                removed = _waiters.Remove(waiter);
            }

            if (removed)
            {
                tcs.TrySetCanceled(cancellationToken);
            }
        });

        await tcs.Task.ConfigureAwait(false);
    }

    private void Remember(ulong txid)
    {
        if (!_seen.Add(txid))
        {
            return;
        }

        if (_ring.Count >= MaxRememberedTxIds)
        {
            var oldest = _ring.Dequeue();
            _seen.Remove(oldest);
        }

        _ring.Enqueue(txid);
    }

    private static bool TryReadU64(JsonNode? node, out ulong value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<ulong>(out value))
            {
                return true;
            }

            if (v.TryGetValue<long>(out var signed) && signed >= 0)
            {
                value = (ulong)signed;
                return true;
            }

            if (v.TryGetValue<string>(out var text) && ulong.TryParse(text, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private sealed record Waiter(ulong TxId, TaskCompletionSource Tcs);
}
