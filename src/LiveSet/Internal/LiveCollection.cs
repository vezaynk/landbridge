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
    private const int StateNew = 0;
    private const int StateStarted = 1;
    private const int StateStopped = 2;

    private readonly object _stateGate = new();
    private readonly object _applyGate = new();
    private readonly SourceCache<TRow, TKey> _cache;
    private readonly IEqualityComparer<TRow> _comparer;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly StatusValue<bool> _isSynced = new(false);
    private readonly StatusValue<Exception?> _error = new(null, ReferenceEqualityComparer.Instance);
    private int _state;
    private bool _terminated;
    private IDisposable? _subscription;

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

    public bool IsStopped => Volatile.Read(ref _state) == StateStopped;

    /// <summary>The source errored or completed; the pool evicts the collection (see <see cref="Terminated"/>).</summary>
    internal bool IsTerminated => Volatile.Read(ref _terminated);

    public IObservable<IChangeSet<TRow, TKey>> Connect() => _cache.Connect();

    public Optional<TRow> Lookup(TKey key) => _cache.Lookup(key);

    public int Count => _cache.Count;

    /// <summary>Subscribes to the source. Batches are applied synchronously in <c>OnNext</c> (fence ordering, spec §5).</summary>
    public void Start()
    {
        lock (_stateGate)
        {
            if (_state != StateNew)
            {
                return;
            }

            _state = StateStarted;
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
            if (_state == StateStarted)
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
            if (_state == StateStopped)
            {
                return;
            }

            _state = StateStopped;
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

    /// <summary>
    /// Called once when the source errors or completes while the collection is in use. The pool evicts the collection, so
    /// later acquires build a fresh source (the Electric client evicts errored streams, so the next one retries); current
    /// holders keep this instance, with its <see cref="Error"/> and <see cref="IsSynced"/> = false, until they release it.
    /// </summary>
    public Action? Terminated { get; set; }

    private void Apply(SyncBatch<TRow, TKey> batch)
    {
        Exception? failure = null;
        lock (_applyGate)
        {
            if (IsStopped || _terminated)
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
                SetStatus(_isSynced, batch.IsSynced);
                return;
            }
        }

        // Fail the collection like a source error: Error sticks, IsSynced is false, and the pool evicts it so the next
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
        lock (_applyGate)
        {
            if (IsStopped || _terminated)
            {
                return;
            }

            _terminated = true;
            SetStatus(_isSynced, false);
            if (error is not null)
            {
                SetStatus(_error, error);
            }
        }

        Terminated?.Invoke();
    }
}
