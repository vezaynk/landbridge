using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// The synced truth for one source (spec §4.1). Owned by the <see cref="LiveCollectionPool"/>: started on the first
/// reference, stopped (and its source disposed) when the last reference is released. A collection is single-use; the
/// pool builds a fresh one for a later acquire.
/// </summary>
internal sealed class LiveCollection<TRow, TKey> : IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private readonly object _stateGate = new();
    private readonly object _applyGate = new();
    private readonly SourceCache<TRow, TKey> _cache;
    private readonly IEqualityComparer<TRow> _comparer;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly StatusValue<bool> _isSynced = new(false);
    private readonly StatusValue<Exception?> _error = new(null, ReferenceEqualityComparer.Instance);
    // Written only under _stateGate. Stopped wins over Terminated: the source ending does not unsubscribe.
    private int _run = (int)CollectionRun.New;
    private bool _hasBatch;
    private IDisposable? _subscription;

    private enum CollectionRun
    {
        New,
        Started,
        Terminated,
        Stopped,
    }

    private CollectionRun Run => (CollectionRun)Volatile.Read(ref _run);

    public LiveCollection(LiveSourceRef sourceRef, LiveSource<TRow, TKey> source, Func<TRow, TKey> keySelector, IEqualityComparer<TRow> comparer, LiveSeed<TRow>? seed)
    {
        SourceRef = sourceRef;
        Source = source;
        _comparer = comparer;
        _keySelector = keySelector;
        _cache = new SourceCache<TRow, TKey>(keySelector);
        if (seed is { Rows.Count: > 0 })
        {
            _cache.AddOrUpdate(seed.Rows.Select(r => r.Row));
        }
    }

    public LiveSourceRef SourceRef { get; }

    public LiveSource<TRow, TKey> Source { get; }

    public bool IsSynced => _isSynced.Value;

    public IObservable<bool> IsSyncedChanged => _isSynced.Changes;

    public Exception? Error => _error.Value;

    public IObservable<Exception?> ErrorChanged => _error.Changes;

    public bool IsStopped => Run == CollectionRun.Stopped;

    /// <summary>
    /// The source errored or completed. The pool's next acquire replaces the collection (the Electric client evicts
    /// errored streams, so the new source retries); current holders keep this instance, with its <see cref="Error"/> and
    /// <see cref="IsSynced"/> = false, until they release it.
    /// </summary>
    internal bool IsTerminated => Run == CollectionRun.Terminated;

    /// <summary>Whether at least one batch was applied before the collection terminated.</summary>
    internal bool HasBatch => Volatile.Read(ref _hasBatch);

    public IObservable<IChangeSet<TRow, TKey>> Connect() => _cache.Connect();

    public Optional<TRow> Lookup(TKey key) => _cache.Lookup(key);

    public int Count => _cache.Count;

    /// <summary>Subscribes to the source. Batches are applied synchronously in <c>OnNext</c> (fence ordering, spec §5).</summary>
    public void Start()
    {
        lock (_stateGate)
        {
            if (Run != CollectionRun.New)
            {
                return;
            }

            _run = (int)CollectionRun.Started;
        }

        IDisposable subscription;
        try
        {
            subscription = Source.Sync.Batches.Subscribe(Apply, OnError, OnCompleted);
        }
        catch (Exception ex)
        {
            OnError(ex);
            return;
        }

        lock (_stateGate)
        {
            // Stop during subscribe drops this subscription. A source that already ended does not:
            // holders keep the collection until they release it.
            if (Run != CollectionRun.Stopped)
            {
                _subscription = subscription;
                return;
            }
        }

        subscription.Dispose();
    }

    /// <summary>Stops observing and disposes the source. Synchronous; an asynchronous dispose is observed, not awaited.</summary>
    public void Stop()
    {
        IDisposable? subscription;
        lock (_stateGate)
        {
            if (Run == CollectionRun.Stopped)
            {
                return;
            }

            _run = (int)CollectionRun.Stopped;
            subscription = _subscription;
            _subscription = null;
        }

        subscription?.Dispose();
        ValueTask dispose;
        try
        {
            dispose = Source.DisposeAsync();
        }
        catch (Exception)
        {
            return;
        }

        if (!dispose.IsCompletedSuccessfully)
        {
            _ = ObserveAsync(dispose);
        }
    }

    /// <summary>Stops the collection and completes its subscribers.</summary>
    public void Dispose()
    {
        Stop();
        lock (_applyGate)
        {
            _cache.Dispose();
            _isSynced.Dispose();
            _error.Dispose();
        }
    }

    private static async Task ObserveAsync(ValueTask task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Disposal faults of a released source have no one to report to.
        }
    }

    private void Apply(SyncBatch<TRow, TKey> batch)
    {
        Exception? failure = null;
        lock (_applyGate)
        {
            if (Run is CollectionRun.Stopped or CollectionRun.Terminated)
            {
                return;
            }

            try
            {
                ApplyCore(batch);
            }
            catch (Exception ex)
            {
                // Subscribers are guarded (tables, the singleton views and leases), so this is the cache edit itself
                // failing: the key selector or the comparer threw. The rows can no longer be trusted.
                failure = ex;
            }

            if (failure is null)
            {
                _hasBatch = true;
                SetStatus(_isSynced, batch.IsSynced);
                return;
            }
        }

        // Fail the collection like a source error: Error sticks, IsSynced is false, and the pool replaces it so the next
        // acquire starts fresh. The source must not see the exception.
        Terminate(failure);
    }

    /// <summary>Sets a status value. A throwing status observer must not escape into the source's delivery.</summary>
    private static void SetStatus<T>(StatusValue<T> status, T value)
    {
        try
        {
            status.Set(value);
        }
        catch (Exception)
        {
            // The value is set; only the throwing observer (and any after it) missed the notification.
        }
    }

    private void ApplyCore(SyncBatch<TRow, TKey> batch)
    {

        if (batch.IsReset)
        {
            // Atomic reset: only rows that actually changed (by the table's comparer) reach subscribers (spec §5).
            if (batch.Deletes.Count == 0)
            {
                _cache.EditDiff(batch.Upserts, _comparer);
            }
            else
            {
                var deletes = new HashSet<TKey>(batch.Deletes);
                _cache.EditDiff(batch.Upserts.Where(r => !deletes.Contains(_keySelector(r))), _comparer);
            }
        }
        else if (batch.Upserts.Count > 0 || batch.Deletes.Count > 0)
        {
            _cache.Edit(updater =>
            {
                updater.AddOrUpdate(batch.Upserts, _comparer);
                updater.RemoveKeys(batch.Deletes);
            });
        }

    }

    private void OnError(Exception error) => Terminate(error);

    private void OnCompleted() => Terminate(null);

    /// <summary>The source stopped (error or completion): the rows are no longer kept current.</summary>
    private void Terminate(Exception? error)
    {
        lock (_stateGate)
        {
            if (Run != CollectionRun.Started)
            {
                return;
            }

            _run = (int)CollectionRun.Terminated;
        }

        lock (_applyGate)
        {
            SetStatus(_isSynced, false);
            if (error is not null)
            {
                SetStatus(_error, error);
            }
        }
    }
}
