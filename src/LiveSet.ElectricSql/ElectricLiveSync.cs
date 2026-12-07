using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// An <see cref="ILiveSync{TRow, TKey}"/> over one Electric shape (spec §9.1), and its <see cref="ITxFence{TTxToken}"/>
/// for Postgres txids (spec §9.2).
/// </summary>
/// <remarks>
/// <para>Each subscription to <see cref="Batches"/> looks the shape up in the client's cache, so after an idle eviction a
/// new subscription observes the re-created shape. The first state of every subscription becomes a reset batch built
/// from the shape's rows; after that, a state whose version follows the last one is applied as a delta collapsed per
/// Electric key, and any other version (or a rotated shape) becomes a reset again (design note §1).</para>
/// <para>Batches are delivered synchronously inside the shape's notification, with no scheduler in between. The shape
/// notifies observers before it resolves txid waits, so a fence wait completes only after the batch carrying its txid
/// has been delivered (fence ordering, spec §5).</para>
/// </remarks>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The table's key.</typeparam>
public sealed class ElectricLiveSync<TRow, TKey> : ILiveSync<TRow, TKey>, ITxFence<ulong>, ITxFenceDeliveryProbe<ulong>
    where TRow : notnull
    where TKey : notnull
{
    private readonly IElectricClient _client;
    private readonly ShapeDefinition<TRow> _shape;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private ShapeSeed<TRow>? _seed;
    private Shape<TRow>? _current;
    private bool _disposed;

    /// <summary>Creates the sync. Nothing connects until <see cref="Batches"/> is subscribed or a fence wait starts.</summary>
    /// <param name="client">The Electric client whose cache owns the shape.</param>
    /// <param name="shape">The shape to observe.</param>
    /// <param name="keySelector">The table's key selector.</param>
    /// <param name="seed">Rows and position to start the shape from if the client has no stream for it yet (spec §8.3).
    /// Used for the first lookup only.</param>
    /// <param name="timeProvider">Clock for fence timeouts. Default <see cref="TimeProvider.System"/>.</param>
    public ElectricLiveSync(
        IElectricClient client,
        ShapeDefinition<TRow> shape,
        Func<TRow, TKey> keySelector,
        ShapeSeed<TRow>? seed = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(keySelector);
        if (shape.Options is null)
        {
            throw new ArgumentException("The shape definition has no options.", nameof(shape));
        }

        _client = client;
        _shape = shape;
        _keySelector = keySelector;
        _seed = seed;
        _time = timeProvider ?? TimeProvider.System;
        Batches = new BatchObservable(this);
    }

    /// <inheritdoc />
    public IObservable<SyncBatch<TRow, TKey>> Batches { get; }

    /// <summary>The shape this sync observes.</summary>
    public ShapeDefinition<TRow> Shape => _shape;

    /// <inheritdoc />
    /// <remarks>
    /// Delegates to <see cref="Shape{TRow}.WaitForTxIdAsync"/> on the cached shape, which also resolves from snapshot
    /// visibility. Throws <see cref="TimeoutException"/> after <paramref name="timeout"/>
    /// (<see cref="Timeout.InfiniteTimeSpan"/> waits without limit).
    /// </remarks>
    public async Task WaitForTxAsync(ulong token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var shape = AcquireShape();
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            await shape.WaitForTxIdAsync(token, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var timeoutSource = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            await shape.WaitForTxIdAsync(token, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Transaction {token} was not synced into shape '{_shape.Options.Table}' within {timeout}.");
        }
    }

    /// <inheritdoc />
    public bool IsDeliveringOrSeen(ulong token)
    {
        Shape<TRow>? shape;
        lock (_gate)
        {
            shape = _current;
        }

        return shape?.IsTxIdStagedOrCommitted(token) == true;
    }

    /// <summary>
    /// Captures the observed shape's rows and resume token (handle, offset and the txid evidence the rows reflect), or <see langword="null"/> when the shape
    /// is not up to date, failed, uses <see cref="LogMode.ChangesOnly"/>, or was never observed. The seed's
    /// <see cref="LiveSeed{TRow}.SourceKey"/> is empty; the caller fills it in.
    /// </summary>
    public LiveSeed<TRow>? CreateSeed()
    {
        Shape<TRow>? shape;
        lock (_gate)
        {
            shape = _current;
        }

        if (shape?.CreateSeed() is not { } seed)
        {
            return null;
        }

        var rows = new List<LiveSeedRow<TRow>>(seed.Rows.Count);
        foreach (var (key, row) in seed.Rows)
        {
            rows.Add(new LiveSeedRow<TRow>(key, row));
        }

        return new LiveSeed<TRow>(string.Empty, ElectricResumeToken.Encode(seed.Handle, seed.Offset, seed.Snapshots, seed.TxIds), rows);
    }

    /// <summary>Completes current subscribers and detaches them from the shape. The shape stays in the client's cache.</summary>
    public ValueTask DisposeAsync()
    {
        Subscription[] subscriptions;
        lock (_gate)
        {
            _disposed = true;
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var subscription in subscriptions)
        {
            subscription.Complete();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>The cached shape, created from the seed if this is the first lookup and the client has none yet.</summary>
    private Shape<TRow> AcquireShape()
    {
        ShapeSeed<TRow>? seed;
        lock (_gate)
        {
            seed = _seed;
            _seed = null;
        }

        var shape = _client.GetShape(_shape.Options, _shape.TypeInfo, seed);
        lock (_gate)
        {
            _current = shape;
        }

        return shape;
    }

    private Subscription Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var subscription = new Subscription(this, observer);
        lock (_gate)
        {
            if (_disposed)
            {
                observer.OnError(new ObjectDisposedException(GetType().Name));
                return subscription;
            }

            _subscriptions.Add(subscription);
        }

        // A shape evicted between lookup and subscribe is disposed; the cache then hands out a fresh one.
        for (var attempt = 0; ; attempt++)
        {
            var shape = AcquireShape();
            try
            {
                subscription.SetUpstream(shape.Subscribe(subscription));
                return subscription;
            }
            catch (ObjectDisposedException) when (attempt < 2)
            {
            }
            catch (Exception ex)
            {
                subscription.Fail(ex);
                return subscription;
            }
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            _subscriptions.Remove(subscription);
        }
    }

    /// <summary>Turns a state into a batch: a reset unless it directly follows <paramref name="last"/>.</summary>
    internal static SyncBatch<TRow, TKey> ToBatch(ShapeState<TRow> state, long last, Func<TRow, TKey> keySelector)
    {
        if (last < 0 || state.IsReset || state.Version != last + 1)
        {
            return Reset(state, keySelector);
        }

        // Collapse per Electric key: the first entry's PreviousRow is the row before this version; state.Value is the
        // row after it (design note §1.3).
        var touched = new Dictionary<string, TRow?>(StringComparer.Ordinal);
        foreach (var change in state.Changes)
        {
            touched.TryAdd(change.Key, change.PreviousRow);
        }

        var comparer = EqualityComparer<TKey>.Default;
        var upserts = new Dictionary<TKey, TRow>();
        var deletes = new HashSet<TKey>();
        foreach (var (electricKey, before) in touched)
        {
            if (state.Value.TryGetValue(electricKey, out var row))
            {
                var key = keySelector(row);
                upserts[key] = row;
                if (before is not null && keySelector(before) is var oldKey && !comparer.Equals(oldKey, key))
                {
                    deletes.Add(oldKey);
                }
            }
            else if (before is not null)
            {
                // Only a row that existed before this version can have been in the collection. One inserted and deleted
                // within the version never was, so it deletes nothing.
                deletes.Add(keySelector(before));
            }
        }

        if (deletes.Count > 0)
        {
            // A key that another row now occupies is an upsert, never also a delete.
            deletes.ExceptWith(upserts.Keys);
        }

        if (deletes.Count > 0)
        {
            // With a non-unique key selector, a row this version didn't touch can still hold the key. Keep it (upsert
            // it, since the collection may have been holding the row that just left) instead of deleting the key.
            foreach (var row in state.Value.Values)
            {
                var key = keySelector(row);
                if (deletes.Remove(key))
                {
                    upserts[key] = row;
                    if (deletes.Count == 0)
                    {
                        break;
                    }
                }
            }
        }

        return new SyncBatch<TRow, TKey>([.. upserts.Values], [.. deletes], IsReset: false, IsSynced: state.IsUpToDate);
    }

    private static SyncBatch<TRow, TKey> Reset(ShapeState<TRow> state, Func<TRow, TKey> keySelector)
    {
        var rows = new Dictionary<TKey, TRow>(state.Value.Count);
        foreach (var row in state.Value.Values)
        {
            rows[keySelector(row)] = row;
        }

        return new SyncBatch<TRow, TKey>([.. rows.Values], [], IsReset: true, IsSynced: state.IsUpToDate);
    }

    private sealed class BatchObservable(ElectricLiveSync<TRow, TKey> owner) : IObservable<SyncBatch<TRow, TKey>>
    {
        public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer) => owner.Subscribe(observer);
    }

    /// <summary>One subscription to the shape: tracks the last version it delivered (design note §1.2).</summary>
    private sealed class Subscription(ElectricLiveSync<TRow, TKey> owner, IObserver<SyncBatch<TRow, TKey>> observer)
        : IObserver<ShapeState<TRow>>, IDisposable
    {
        private readonly object _gate = new();
        private IDisposable? _upstream;
        private long _last = -1;
        private bool _stopped;

        public void SetUpstream(IDisposable upstream)
        {
            lock (_gate)
            {
                if (!_stopped)
                {
                    _upstream = upstream;
                    return;
                }
            }

            // Stopped while subscribing (the shape had already failed, or the sync was disposed).
            upstream.Dispose();
        }

        public void OnNext(ShapeState<TRow> value)
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                if (value.Error is { } error)
                {
                    StopAndNotify(o => o.OnError(error));
                    return;
                }

                SyncBatch<TRow, TKey> batch;
                try
                {
                    batch = ToBatch(value, _last, owner._keySelector);
                }
                catch (Exception ex)
                {
                    // A throwing key selector stops the source.
                    StopAndNotify(o => o.OnError(ex));
                    return;
                }

                _last = value.Version;

                // Synchronously, inside the shape's notification: this is what makes fence ordering hold.
                try
                {
                    observer.OnNext(batch);
                }
                catch (Exception ex)
                {
                    // The observer rejected the batch: stop here rather than apply later versions as deltas on top of
                    // it, and keep the exception out of the shape (on a warm shape this runs inside Shape.Subscribe, and
                    // SetUpstream must still run to release the shape).
                    StopAndNotify(o => o.OnError(ex));
                }
            }
        }

        public void OnError(Exception error)
        {
            lock (_gate)
            {
                if (!_stopped)
                {
                    StopAndNotify(o => o.OnError(error));
                }
            }
        }

        public void OnCompleted()
        {
            lock (_gate)
            {
                if (!_stopped)
                {
                    StopAndNotify(o => o.OnCompleted());
                }
            }
        }

        public void Fail(Exception error) => OnError(error);

        public void Complete() => OnCompleted();

        public void Dispose()
        {
            IDisposable? upstream;
            lock (_gate)
            {
                _stopped = true;
                upstream = _upstream;
                _upstream = null;
            }

            upstream?.Dispose();
            owner.Remove(this);
        }

        /// <summary>
        /// Call under <c>_gate</c>. The terminal callback never throws out of here: it can run inside
        /// <c>Shape.Subscribe</c> (a warm shape replays synchronously), and an escaping exception would skip
        /// <see cref="SetUpstream"/>, which is what releases the shape (System.Reactive's <c>Subscribe(onNext)</c>
        /// rethrows from <c>OnError</c>).
        /// </summary>
        private void StopAndNotify(Action<IObserver<SyncBatch<TRow, TKey>>> notify)
        {
            _stopped = true;
            var upstream = _upstream;
            _upstream = null;
            owner.Remove(this);
            try
            {
                notify(observer);
            }
            catch (Exception)
            {
                // The observer has been told the source stopped; its own fault has nowhere else to go.
            }
            finally
            {
                upstream?.Dispose();
            }
        }
    }
}
