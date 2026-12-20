using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;

namespace LiveSet.Testing;

/// <summary>
/// A deterministic in-memory source for tests and samples (spec §5). Holds its own rows; every new subscription first
/// receives a reset with the current rows. Pushing a batch delivers it synchronously to all subscribers, then completes
/// fence waits for the batch's tokens, so fence ordering holds. Also an <see cref="ITxFence{TTxToken}"/> for
/// <see cref="long"/> tokens and an <see cref="ILiveSubsetLoader{TRow, TKey}"/> for <see cref="LiveSyncMode.OnDemand"/>
/// and <see cref="LiveSyncMode.Progressive"/> tables. Disposing completes current subscribers but the instance stays
/// usable, so a table can release and later re-create a source over the same data.
/// </summary>
public sealed class InMemoryLiveSync<TRow, TKey>
    : ILiveSync<TRow, TKey>,
      ILiveSubsetLoader<TRow, TKey>,
      IColumnAwareSubsetLoader<TRow>,
      ITxFence<long>,
      ITxFenceDeliveryProbe<long>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();

    // Serializes deliveries (batches, a new subscriber's initial reset, errors, completion) so each observer sees them in
    // order and never concurrently. Unsubscribing takes only _gate.
    private readonly Lock _deliveryGate = new();
    private readonly Func<TRow, TKey> _keySelector;
    private readonly IComparer<TRow> _keyTieBreaker;
    private readonly TimeProvider _time;
    private readonly Dictionary<TKey, TRow> _rows = [];
    private readonly List<IObserver<SyncBatch<TRow, TKey>>> _observers = [];
    private readonly Dictionary<LiveSubset, SubsetSlot> _subsets = [];
    private readonly HashSet<long> _seenTokens = [];
    private readonly Dictionary<long, int> _deliveringTokens = [];
    private readonly List<(long Token, TaskCompletionSource Tcs)> _waiters = [];
    private LiveColumnResolver<TRow> _columnResolver = LiveColumnResolver<TRow>.Default;
    private bool _synced;
    private bool _deferSubsetLoads;
    private int _subsetLoadCount;
    private Exception? _error;

    /// <summary>Creates an empty, not-synced source.</summary>
    public InMemoryLiveSync(Func<TRow, TKey> keySelector, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        _keySelector = keySelector;
        _keyTieBreaker = Comparer<TRow>.Create((a, b) => Comparer<TKey>.Default.Compare(keySelector(a), keySelector(b)));
        _time = timeProvider ?? TimeProvider.System;
        Batches = Observable.Create<SyncBatch<TRow, TKey>>(Subscribe);
    }

    /// <inheritdoc />
    public IObservable<SyncBatch<TRow, TKey>> Batches { get; }

    /// <summary>Current subscribers.</summary>
    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _observers.Count;
            }
        }
    }

    /// <summary>How many times the subscriber count went from 0 to 1.</summary>
    public int ConnectCount { get; private set; }

    /// <summary>How many times <see cref="DisposeAsync"/> was called.</summary>
    public int DisposeCount { get; private set; }

    /// <summary>Whether the source reports itself caught up.</summary>
    public bool IsSynced
    {
        get
        {
            lock (_gate)
            {
                return _synced;
            }
        }
    }

    /// <summary>A copy of the current rows.</summary>
    public IReadOnlyDictionary<TKey, TRow> Rows
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<TKey, TRow>(_rows);
            }
        }
    }

    /// <summary>How many distinct subset snapshot loads have been initiated on this source.</summary>
    public int SubsetLoadCount
    {
        get
        {
            lock (_gate)
            {
                return _subsetLoadCount;
            }
        }
    }

    /// <summary>The currently active (reference-counted) subsets held against this source.</summary>
    public IReadOnlyList<LiveSubset> ActiveSubsets
    {
        get
        {
            lock (_gate)
            {
                return [.. _subsets.Keys];
            }
        }
    }

    /// <summary>
    /// When <see langword="true"/>, newly requested subsets stay pending until <see cref="CompleteDeferredSubsets"/>,
    /// <see cref="TryCompleteSubset"/>, or <see cref="TryFailSubset"/> is called, allowing deterministic testing of async
    /// subset loads and reactive parameter switches.
    /// </summary>
    public bool DeferSubsetLoads
    {
        get
        {
            lock (_gate)
            {
                return _deferSubsetLoads;
            }
        }
        set
        {
            lock (_gate)
            {
                _deferSubsetLoads = value;
            }
        }
    }

    void IColumnAwareSubsetLoader<TRow>.SetColumnResolver(LiveColumnResolver<TRow> resolver)
    {
        lock (_gate)
        {
            _columnResolver = resolver;
        }
    }

    /// <summary>Inserts or replaces rows (keeps the current synced flag). Completes <paramref name="txTokens"/> after delivery.</summary>
    public void Upsert(IEnumerable<TRow> rows, params ReadOnlySpan<long> txTokens) =>
        Push(new SyncBatch<TRow, TKey>([.. rows], [], IsReset: false, IsSynced: IsSynced), txTokens);

    /// <summary>Inserts or replaces rows.</summary>
    public void Upsert(params ReadOnlySpan<TRow> rows) =>
        Push(new SyncBatch<TRow, TKey>([.. rows], [], IsReset: false, IsSynced: IsSynced));

    /// <summary>Deletes keys (keeps the current synced flag). Completes <paramref name="txTokens"/> after delivery.</summary>
    public void Delete(IEnumerable<TKey> keys, params ReadOnlySpan<long> txTokens) =>
        Push(new SyncBatch<TRow, TKey>([], [.. keys], IsReset: false, IsSynced: IsSynced), txTokens);

    /// <summary>Deletes keys.</summary>
    public void Delete(params ReadOnlySpan<TKey> keys) =>
        Push(new SyncBatch<TRow, TKey>([], [.. keys], IsReset: false, IsSynced: IsSynced));

    /// <summary>Replaces all rows.</summary>
    public void Reset(IEnumerable<TRow> rows, bool isSynced = true, params ReadOnlySpan<long> txTokens) =>
        Push(new SyncBatch<TRow, TKey>([.. rows], [], IsReset: true, IsSynced: isSynced), txTokens);

    /// <summary>Changes only the synced flag (an empty batch).</summary>
    public void SetSynced(bool isSynced = true) =>
        Push(new SyncBatch<TRow, TKey>([], [], IsReset: false, IsSynced: isSynced));

    /// <summary>
    /// Applies <paramref name="batch"/> to the source's rows, delivers it synchronously to every subscriber, then
    /// completes fence waits for <paramref name="txTokens"/>.
    /// </summary>
    public void Push(SyncBatch<TRow, TKey> batch, params ReadOnlySpan<long> txTokens)
    {
        ArgumentNullException.ThrowIfNull(batch);
        lock (_deliveryGate)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                if (batch.IsReset)
                {
                    _rows.Clear();
                }

                foreach (var key in batch.Deletes)
                {
                    _rows.Remove(key);
                }

                foreach (var row in batch.Upserts)
                {
                    _rows[_keySelector(row)] = row;
                }

                _synced = batch.IsSynced;
                foreach (var token in txTokens)
                {
                    _deliveringTokens[token] = _deliveringTokens.GetValueOrDefault(token) + 1;
                }

                observers = [.. _observers];
            }

            var completed = false;
            List<(Action<IReadOnlyList<TRow>>[] Callbacks, IReadOnlyList<TRow> Snapshot)>? subsetRefreshes = null;
            lock (_gate)
            {
                if (_subsets.Count > 0)
                {
                    foreach (var slot in _subsets.Values)
                    {
                        if (slot.State is SubsetSlotState.Loaded && slot.Listeners.Count > 0)
                        {
                            var snap = LiveSubsetEvaluator.Evaluate(_rows.Values, slot.Subset, _columnResolver, _keyTieBreaker);
                            slot.State = new SubsetSlotState.Loaded(snap);
                            if (batch.IsReset || slot.Subset.Limit.HasValue || slot.Subset.Offset is > 0)
                            {
                                (subsetRefreshes ??= []).Add(([.. slot.Listeners.Select(static l => l.OnSnapshot)], snap));
                            }
                        }
                    }
                }
            }

            try
            {
                foreach (var observer in observers)
                {
                    observer.OnNext(batch);
                }

                if (subsetRefreshes is not null)
                {
                    foreach (var (callbacks, snap) in subsetRefreshes)
                    {
                        foreach (var cb in callbacks)
                        {
                            cb(snap);
                        }
                    }
                }

                // Atomically transition tokens from _deliveringTokens to _seenTokens under one lock acquisition so
                // IsDeliveringOrSeen never observes a gap between delivery and completion.
                CompleteTxCore(txTokens, decrementDelivering: true);
                completed = true;
            }
            finally
            {
                if (!completed && txTokens.Length > 0)
                {
                    lock (_gate)
                    {
                        DecrementDeliveringLocked(txTokens);
                    }
                }
            }
        }
    }

    bool ITxFenceDeliveryProbe<long>.IsDeliveringOrSeen(long token)
    {
        lock (_gate)
        {
            return _seenTokens.Contains(token) || _deliveringTokens.ContainsKey(token);
        }
    }

    /// <summary>Marks tokens as applied without a batch and completes their waits.</summary>
    public void CompleteTx(params ReadOnlySpan<long> txTokens) =>
        CompleteTxCore(txTokens, decrementDelivering: false);

    private void CompleteTxCore(ReadOnlySpan<long> txTokens, bool decrementDelivering)
    {
        List<TaskCompletionSource> ready = [];
        lock (_gate)
        {
            if (decrementDelivering)
            {
                DecrementDeliveringLocked(txTokens);
            }

            foreach (var token in txTokens)
            {
                _seenTokens.Add(token);
            }

            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_seenTokens.Contains(_waiters[i].Token))
                {
                    ready.Add(_waiters[i].Tcs);
                    _waiters.RemoveAt(i);
                }
            }
        }

        foreach (var tcs in ready)
        {
            tcs.TrySetResult();
        }
    }

    private void DecrementDeliveringLocked(ReadOnlySpan<long> txTokens)
    {
        foreach (var token in txTokens)
        {
            if (_deliveringTokens.TryGetValue(token, out var count) && count > 1)
            {
                _deliveringTokens[token] = count - 1;
            }
            else
            {
                _deliveringTokens.Remove(token);
            }
        }
    }

    /// <summary>Fails the stream: current subscribers get <c>OnError</c>, later subscribers get it immediately.</summary>
    public void Fail(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (_deliveryGate)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                _error = error;
                observers = [.. _observers];
                _observers.Clear();
            }

            foreach (var observer in observers)
            {
                observer.OnError(error);
            }
        }
    }

    /// <summary>Clears a previous <see cref="Fail"/> so new subscriptions work again.</summary>
    public void Recover()
    {
        lock (_gate)
        {
            _error = null;
        }
    }

    /// <inheritdoc />
    public Task WaitForTxAsync(long token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        TaskCompletionSource tcs;
        lock (_gate)
        {
            if (_seenTokens.Contains(token))
            {
                return Task.CompletedTask;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((token, tcs));
        }

        return WaitAsync(tcs, timeout, cancellationToken);
    }

    private async Task WaitAsync(TaskCompletionSource tcs, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await tcs.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.RemoveAll(w => w.Tcs == tcs);
            }
        }
    }

    /// <summary>Completes current subscribers. The instance remains usable.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_deliveryGate)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                DisposeCount++;
                observers = [.. _observers];
                _observers.Clear();
            }

            foreach (var observer in observers)
            {
                observer.OnCompleted();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Completes <paramref name="observers"/> (those still subscribed), as <see cref="DisposeAsync"/> does for all of
    /// them: one <see cref="InMemoryLiveSource{TRow, TKey}.Create"/>'s source releasing only its own subscribers.
    /// </summary>
    internal ValueTask Complete(IReadOnlyCollection<IObserver<SyncBatch<TRow, TKey>>> observers)
    {
        lock (_deliveryGate)
        {
            List<IObserver<SyncBatch<TRow, TKey>>> completing = [];
            lock (_gate)
            {
                DisposeCount++;
                foreach (var observer in observers)
                {
                    if (_observers.Remove(observer))
                    {
                        completing.Add(observer);
                    }
                }
            }

            foreach (var observer in completing)
            {
                observer.OnCompleted();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>The source-row key used in seeds.</summary>
    internal static string SeedKey(TKey key) => Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty;

    internal LiveSeed<TRow>? CreateSeed()
    {
        lock (_gate)
        {
            return _synced && _error is null
                ? new LiveSeed<TRow>(string.Empty, "in-memory", [.. _rows.Select(p => new LiveSeedRow<TRow>(SeedKey(p.Key), p.Value))])
                : null;
        }
    }

    private IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        lock (_deliveryGate)
        {
            SyncBatch<TRow, TKey> initial;
            Exception? error;
            lock (_gate)
            {
                error = _error;
                if (error is null)
                {
                    if (_observers.Count == 0)
                    {
                        ConnectCount++;
                    }

                    _observers.Add(observer);
                }

                initial = new SyncBatch<TRow, TKey>([.. _rows.Values], [], IsReset: true, IsSynced: _synced);
            }

            if (error is not null)
            {
                observer.OnError(error);
                return Disposable.Empty;
            }

            observer.OnNext(initial);
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                _observers.Remove(observer);
            }
        });
    }

    /// <inheritdoc />
    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(subset);
        ArgumentNullException.ThrowIfNull(onSnapshot);
        ArgumentNullException.ThrowIfNull(onError);

        Exception? immediateError = null;
        IReadOnlyList<TRow>? immediateSnapshot = null;
        SubsetListener listener = new(onSnapshot, onError);

        lock (_deliveryGate)
        {
            lock (_gate)
            {
                if (_error is not null)
                {
                    immediateError = _error;
                }
                else
                {
                    if (!_subsets.TryGetValue(subset, out var slot))
                    {
                        var initialState = _deferSubsetLoads
                            ? (SubsetSlotState)new SubsetSlotState.Deferred()
                            : new SubsetSlotState.Loaded(LiveSubsetEvaluator.Evaluate(_rows.Values, subset, _columnResolver, _keyTieBreaker));
                        slot = new SubsetSlot(subset, initialState);
                        _subsets[subset] = slot;
                        _subsetLoadCount++;
                    }

                    switch (slot.State)
                    {
                        case SubsetSlotState.Loaded loaded:
                            slot.Listeners.Add(listener);
                            immediateSnapshot = loaded.Rows;
                            break;
                        case SubsetSlotState.Deferred when !_deferSubsetLoads:
                            var evaluated = LiveSubsetEvaluator.Evaluate(_rows.Values, subset, _columnResolver, _keyTieBreaker);
                            slot.State = new SubsetSlotState.Loaded(evaluated);
                            slot.Listeners.Add(listener);
                            immediateSnapshot = evaluated;
                            break;
                        case SubsetSlotState.Deferred:
                            slot.Listeners.Add(listener);
                            break;
                    }
                }
            }

            if (immediateError is not null)
            {
                onError(immediateError);
                return Disposable.Empty;
            }

            if (immediateSnapshot is not null)
            {
                onSnapshot(immediateSnapshot);
            }
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                if (_subsets.TryGetValue(subset, out var slot))
                {
                    slot.Listeners.Remove(listener);
                    if (slot.Listeners.Count == 0)
                    {
                        _subsets.Remove(subset);
                    }
                }
            }
        });
    }

    /// <summary>Completes all currently deferred subset snapshot requests against the source's current rows.</summary>
    public void CompleteDeferredSubsets()
    {
        lock (_deliveryGate)
        {
            List<(Action<IReadOnlyList<TRow>>[] Callbacks, IReadOnlyList<TRow> Rows)>? deliveries = null;
            lock (_gate)
            {
                foreach (var slot in _subsets.Values)
                {
                    if (slot.State is SubsetSlotState.Deferred && slot.Listeners.Count > 0)
                    {
                        var rows = LiveSubsetEvaluator.Evaluate(_rows.Values, slot.Subset, _columnResolver, _keyTieBreaker);
                        slot.State = new SubsetSlotState.Loaded(rows);
                        (deliveries ??= []).Add(([.. slot.Listeners.Select(static l => l.OnSnapshot)], rows));
                    }
                }
            }

            if (deliveries is not null)
            {
                foreach (var (callbacks, rows) in deliveries)
                {
                    foreach (var cb in callbacks)
                    {
                        cb(rows);
                    }
                }
            }
        }
    }

    /// <summary>Completes a single deferred <paramref name="subset"/> load against the source's current rows.</summary>
    public bool TryCompleteSubset(LiveSubset subset)
    {
        ArgumentNullException.ThrowIfNull(subset);
        lock (_deliveryGate)
        {
            Action<IReadOnlyList<TRow>>[]? callbacks = null;
            IReadOnlyList<TRow>? rows = null;
            lock (_gate)
            {
                if (_subsets.TryGetValue(subset, out var slot) && slot.State is SubsetSlotState.Deferred && slot.Listeners.Count > 0)
                {
                    rows = LiveSubsetEvaluator.Evaluate(_rows.Values, slot.Subset, _columnResolver, _keyTieBreaker);
                    slot.State = new SubsetSlotState.Loaded(rows);
                    callbacks = [.. slot.Listeners.Select(static l => l.OnSnapshot)];
                }
            }

            if (callbacks is null)
            {
                return false;
            }

            foreach (var cb in callbacks)
            {
                cb(rows!);
            }

            return true;
        }
    }

    /// <summary>Fails a single deferred <paramref name="subset"/> load with <paramref name="error"/>.</summary>
    public bool TryFailSubset(LiveSubset subset, Exception error)
    {
        ArgumentNullException.ThrowIfNull(subset);
        ArgumentNullException.ThrowIfNull(error);
        lock (_deliveryGate)
        {
            Action<Exception>[]? callbacks = null;
            lock (_gate)
            {
                if (_subsets.TryGetValue(subset, out var slot) && slot.State is SubsetSlotState.Deferred && slot.Listeners.Count > 0)
                {
                    callbacks = [.. slot.Listeners.Select(static l => l.OnError)];
                }
            }

            if (callbacks is null)
            {
                return false;
            }

            foreach (var cb in callbacks)
            {
                cb(error);
            }

            return true;
        }
    }

    private sealed record SubsetListener(Action<IReadOnlyList<TRow>> OnSnapshot, Action<Exception> OnError);

    private abstract record SubsetSlotState
    {
        public sealed record Deferred : SubsetSlotState;

        public sealed record Loaded(IReadOnlyList<TRow> Rows) : SubsetSlotState;
    }

    private sealed class SubsetSlot(LiveSubset subset, SubsetSlotState initialState)
    {
        public LiveSubset Subset { get; } = subset;

        public List<SubsetListener> Listeners { get; } = [];

        public SubsetSlotState State { get; set; } = initialState;
    }
}
