using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;

namespace ElectricSql.Internal;

/// <summary>
/// Tracks committed Postgres transaction ids at completed batch boundaries. Evidence comes from the <c>txids</c> of
/// <see cref="ChangeMessage"/>s and from <c>snapshot-end</c> visibility (<c>xmin</c>/<c>xmax</c>/<c>xip_list</c>): rows
/// delivered in a snapshot carry no txids, so a write committed before the snapshot is only known through it. Matches
/// TanStack DB's Electric collection.
/// </summary>
internal sealed class TxIdTracker
{
    /// <summary>
    /// Enough for the transactions that commit between a write and the response that names it. If its id were forgotten by
    /// then, the wait would time out and a saved change would be rolled back.
    /// </summary>
    internal const int MaxRememberedTxIds = 4096;

    /// <summary>A seed is part of the page, so it carries only the latest.</summary>
    private const int MaxExportedTxIds = 256;
    private const int MaxRememberedSnapshots = 8;

    private readonly List<SnapshotMetadata> _pendingSnapshots = [];
    private readonly List<SnapshotMetadata> _stagedSnapshots = [];
    private readonly List<ulong> _staged = [];
    private readonly Queue<SnapshotMetadata> _snapshots = new(MaxRememberedSnapshots);

    private readonly Lock _gate = new();
    private readonly Queue<ulong> _ring = new();
    private readonly HashSet<ulong> _seen = [];
    private readonly HashSet<ulong> _pending = [];
    private readonly List<Waiter> _waiters = [];
    private Exception? _error;

    public void RecordPending(ChangeMessage change)
    {
        lock (_gate)
        {
            ReadTxIds(change, _pending);
        }
    }

    /// <summary>Adds the transaction ids <paramref name="change"/> names to <paramref name="into"/>.</summary>
    public static void ReadTxIds(ChangeMessage change, HashSet<ulong> into)
    {
        if (change.Headers["txids"] is not JsonArray array)
        {
            return;
        }

        foreach (var item in array)
        {
            if (TryReadU64(item, out var txid))
            {
                into.Add(txid);
            }
        }
    }

    /// <summary>Records a <c>snapshot-end</c> seen in the current batch; it counts as evidence once the batch commits.</summary>
    public void RecordSnapshot(SnapshotMetadata snapshot)
    {
        lock (_gate)
        {
            _pendingSnapshots.Add(snapshot);
        }
    }

    /// <summary>
    /// Marks the current batch as published (its rows are in the state observers are about to receive) without yet
    /// resolving waiters: <see cref="Export"/> includes it, <see cref="WaitAsync"/> doesn't until <see cref="CommitBatch"/>.
    /// Waiters resolve only after observers have the rows (fence ordering).
    /// </summary>
    public void Stage()
    {
        lock (_gate)
        {
            _staged.AddRange(_pending);
            _pending.Clear();
            _stagedSnapshots.AddRange(_pendingSnapshots);
            _pendingSnapshots.Clear();
        }
    }

    public bool IsStagedOrCommitted(ulong txid)
    {
        lock (_gate)
        {
            if (IsCommitted(txid) || _staged.Contains(txid))
            {
                return true;
            }

            foreach (var snapshot in _stagedSnapshots)
            {
                if (snapshot.IsVisible(txid))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The evidence of the latest published batches (txids, oldest first, and snapshots), for a seed. A batch still
    /// being applied is not included.
    /// </summary>
    public (IReadOnlyList<SnapshotMetadata> Snapshots, IReadOnlyList<ulong> TxIds) Export()
    {
        lock (_gate)
        {
            var snapshots = _snapshots.Concat(_stagedSnapshots).TakeLast(MaxRememberedSnapshots).ToList();
            var txIds = _ring.Concat(_staged.Where(t => !_seen.Contains(t))).TakeLast(MaxExportedTxIds).ToList();
            return (snapshots, txIds);
        }
    }

    /// <summary>Adds committed evidence carried by a seed, as if its batches had just committed.</summary>
    public void Import(IEnumerable<SnapshotMetadata> snapshots, IEnumerable<ulong> txIds)
    {
        lock (_gate)
        {
            foreach (var txid in txIds)
            {
                Remember(txid);
            }

            foreach (var snapshot in snapshots)
            {
                if (_snapshots.Count >= MaxRememberedSnapshots)
                {
                    _snapshots.Dequeue();
                }

                _snapshots.Enqueue(snapshot);
            }
        }
    }

    /// <summary>Lets waits start again after <see cref="Fail"/> or <see cref="Complete"/>, for an owner that reconnects.</summary>
    public void ResetError()
    {
        lock (_gate)
        {
            _error = null;
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _pending.Clear();
            _seen.Clear();
            _ring.Clear();
            _pendingSnapshots.Clear();
            _staged.Clear();
            _stagedSnapshots.Clear();
            _snapshots.Clear();
        }
    }

    /// <summary>Marks <paramref name="txIds"/> as synced now, leaving a batch in progress alone.</summary>
    public void Commit(ReadOnlySpan<ulong> txIds)
    {
        List<TaskCompletionSource>? resolved;
        lock (_gate)
        {
            foreach (var txid in txIds)
            {
                Remember(txid);
            }

            resolved = TakeResolved();
        }

        Resolve(resolved);
    }

    public void CommitBatch()
    {
        List<TaskCompletionSource>? resolved;
        lock (_gate)
        {
            foreach (var txid in _staged.Concat(_pending))
            {
                Remember(txid);
            }

            _staged.Clear();
            _pending.Clear();
            foreach (var snapshot in _stagedSnapshots.Concat(_pendingSnapshots))
            {
                if (_snapshots.Count >= MaxRememberedSnapshots)
                {
                    _snapshots.Dequeue();
                }

                _snapshots.Enqueue(snapshot);
            }

            _stagedSnapshots.Clear();
            _pendingSnapshots.Clear();
            resolved = TakeResolved();
        }

        Resolve(resolved);
    }

    /// <summary>Removes the waiters whose transaction is committed. Call under <c>_gate</c>.</summary>
    private List<TaskCompletionSource>? TakeResolved()
    {
        List<TaskCompletionSource>? resolved = null;
        for (var i = _waiters.Count - 1; i >= 0; i--)
        {
            var waiter = _waiters[i];
            if (IsCommitted(waiter.TxId))
            {
                _waiters.RemoveAt(i);
                (resolved ??= []).Add(waiter.Tcs);
            }
        }

        return resolved;
    }

    private static void Resolve(List<TaskCompletionSource>? resolved)
    {
        foreach (var tcs in resolved ?? [])
        {
            tcs.TrySetResult();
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

            if (IsCommitted(txid))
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

            if (IsCommitted(txid))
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

    /// <summary>Call under <c>_gate</c>.</summary>
    private bool IsCommitted(ulong txid)
    {
        if (_seen.Contains(txid))
        {
            return true;
        }

        foreach (var snapshot in _snapshots)
        {
            if (snapshot.IsVisible(txid))
            {
                return true;
            }
        }

        return false;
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
