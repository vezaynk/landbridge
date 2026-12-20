using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using DynamicData;

namespace LiveSet;

internal enum IndexPlanPriority : byte
{
    None = 0,
    Candidate = 1,
    ExactRangeOrPrefix = 2,
    ExactMultiPoint = 3,
    ExactPoint = 4,
}

internal readonly record struct RegisteredIndexWherePlan(
    object LookupToken,
    IndexPlanPriority Priority,
    int CoveredClauseCount,
    bool IsExact);

internal readonly record struct OrderedWindowRequest<TRow>(
    object WindowPlan,
    int Offset,
    int Limit,
    Func<TRow, bool>? ResidualPredicate)
    where TRow : notnull;

internal enum InMemoryClauseKind : byte
{
    Comparison = 0,
    IsNull = 1,
    IsNotNull = 2,
    In = 3,
    StringMatch = 4,
    ElementContains = 5,
}

internal sealed record InMemoryColumnClause(
    string Column,
    InMemoryClauseKind Kind,
    LiveComparisonOperator ComparisonOperator = LiveComparisonOperator.Equal,
    object? Value = null,
    IReadOnlyList<object>? InValues = null,
    LiveStringOperator StringOperator = LiveStringOperator.Equals,
    string? Pattern = null,
    StringComparison? StringComparison = null,
    object? CustomComparer = null);

internal sealed class ColumnClauseGroup(string column, List<InMemoryColumnClause> clauses)
{
    public string Column { get; } = column;

    public IReadOnlyList<InMemoryColumnClause> Clauses { get; } = clauses;
}

internal readonly record struct LiveIndexRowDelta<TRow, TKey>(
    TKey Key,
    bool IsPresent,
    TRow? Row,
    ChangeReason Reason)
    where TRow : notnull
    where TKey : notnull;

internal sealed class LiveIndexDeliveryQueue<TRow, TKey>(
    Lock queryGate,
    Action onTerminalUnderGate,
    CompositeDisposable subscriptions,
    Action<IChangeSet<TRow, TKey>> onNext,
    Action<Exception> onError,
    Action onCompleted)
    where TRow : notnull
    where TKey : notnull
{
    private readonly Queue<(ChangeSet<TRow, TKey>? Changes, Exception? Error, bool Completed)> _queue = [];
    private bool _delivering;
    private int _deliveringThreadId;
    private bool _disposed;

    public bool IsDisposed => _disposed;

    public static ChangeSet<TRow, TKey>? ApplyRowDeltas(
        Dictionary<TKey, TRow> current,
        List<LiveIndexRowDelta<TRow, TKey>> deltas)
    {
        ChangeSet<TRow, TKey>? output = null;
        for (var i = 0; i < deltas.Count; i++)
        {
            var d = deltas[i];
            var inCurrent = current.TryGetValue(d.Key, out var existing);
            if (!d.IsPresent)
            {
                if (inCurrent)
                {
                    current.Remove(d.Key);
                    (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Remove, d.Key, existing!));
                }
            }
            else if (!inCurrent)
            {
                current[d.Key] = d.Row!;
                (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Add, d.Key, d.Row!));
            }
            else if (!EqualityComparer<TRow>.Default.Equals(existing!, d.Row!) || d.Reason is ChangeReason.Update or ChangeReason.Add)
            {
                current[d.Key] = d.Row!;
                (output ??= new ChangeSet<TRow, TKey>()).Add(
                    new Change<TRow, TKey>(ChangeReason.Update, d.Key, d.Row!, DynamicData.Kernel.Optional.Some(existing!)));
            }
            else if (d.Reason == ChangeReason.Refresh)
            {
                (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Refresh, d.Key, d.Row!));
            }
        }

        return output;
    }

    public void EnqueueChangesUnderGate(ChangeSet<TRow, TKey>? changes)
    {
        if (!_disposed && changes is { Count: > 0 })
        {
            _queue.Enqueue((changes, null, false));
        }
    }

    public void EnqueueError(Exception error)
    {
        lock (queryGate)
        {
            if (_disposed)
            {
                return;
            }

            _queue.Enqueue((null, error, false));
        }

        Drain();
    }

    public void EnqueueCompleted()
    {
        lock (queryGate)
        {
            if (_disposed)
            {
                return;
            }

            _queue.Enqueue((null, null, true));
        }

        Drain();
    }

    public void DisposeQueue()
    {
        lock (queryGate)
        {
            _disposed = true;
            _queue.Clear();
            onTerminalUnderGate();
        }

        subscriptions.Dispose();
    }

    public void Drain()
    {
        var currentThread = Environment.CurrentManagedThreadId;
        var isRootDrain = false;
        lock (queryGate)
        {
            if (_disposed || _queue.Count == 0)
            {
                return;
            }

            if (_delivering)
            {
                if (_deliveringThreadId != currentThread)
                {
                    return;
                }
            }
            else
            {
                _delivering = true;
                _deliveringThreadId = currentThread;
                isRootDrain = true;
            }
        }

        try
        {
            while (true)
            {
                (ChangeSet<TRow, TKey>? Changes, Exception? Error, bool Completed) item;
                var terminal = false;
                lock (queryGate)
                {
                    if (_disposed || _queue.Count == 0)
                    {
                        if (isRootDrain)
                        {
                            _delivering = false;
                            _deliveringThreadId = 0;
                            isRootDrain = false;
                        }

                        return;
                    }

                    item = _queue.Dequeue();
                    if (item.Error is not null || item.Completed)
                    {
                        terminal = true;
                        _disposed = true;
                        _queue.Clear();
                        onTerminalUnderGate();
                    }
                }

                if (terminal)
                {
                    subscriptions.Dispose();
                    if (item.Error is not null)
                    {
                        onError(item.Error);
                    }
                    else
                    {
                        onCompleted();
                    }

                    return;
                }

                if (item.Changes is { Count: > 0 })
                {
                    onNext(item.Changes);
                }
            }
        }
        finally
        {
            if (isRootDrain)
            {
                lock (queryGate)
                {
                    _delivering = false;
                    _deliveringThreadId = 0;
                }
            }
        }
    }
}

/// <summary>
/// Shared reactive host framework for capability-typed registered client indexes (<see cref="ILiveEqualityIndexer{TValue}"/>,
/// <see cref="ILiveRangeIndexer{TValue}"/>, <see cref="ILiveMultiValueIndexer{TCollection, TElement}"/>, and
/// <see cref="ILiveTextIndexer"/>). Preserves the exact lazy reference-counted lifecycle, selector failure isolation,
/// and deadlock-free lock hierarchy of <see cref="LiveIndexHost{TRow, TKey, TValue}"/>.
/// </summary>
internal abstract class LiveCapabilityIndexHostBase<TRow, TKey, TBuilt>(
    LiveScope scope,
    Func<IObservable<IChangeSet<TRow, TKey>>> connect)
    where TRow : notnull
    where TKey : notnull
    where TBuilt : LiveCapabilityIndexHostBase<TRow, TKey, TBuilt>.BuiltBase
{
    private TBuilt? _built;

    internal bool IsBuilt
    {
        get
        {
            using (scope.Enter())
            {
                return _built is { IsTerminated: false };
            }
        }
    }

    protected abstract TBuilt CreateBuilt();

    protected TBuilt Acquire()
    {
        using (scope.Enter())
        {
            if (_built is null || _built.IsTerminated)
            {
                var built = CreateBuilt();
                _built = built;
                built.References = 1;
                try
                {
                    built.Upstream = connect().Subscribe(
                        changes => OnBatch(built, changes),
                        ex => OnUpstreamEnded(built, ex),
                        () => OnUpstreamEnded(built, error: null));
                }
                catch
                {
                    if (ReferenceEquals(_built, built))
                    {
                        _built = null;
                    }

                    built.References = 0;
                    built.Dispose();
                    throw;
                }

                return built;
            }

            _built.References++;
            return _built;
        }
    }

    protected void Release(TBuilt built)
    {
        using (scope.Enter())
        {
            if (--built.References > 0)
            {
                return;
            }

            if (ReferenceEquals(_built, built))
            {
                _built = null;
            }

            built.Dispose();
        }
    }

    private void OnBatch(TBuilt built, IChangeSet<TRow, TKey> changes)
    {
        using (scope.Enter())
        {
            if (built.IsTerminated)
            {
                return;
            }

            built.ApplyBatch(changes);
        }
    }

    private void OnUpstreamEnded(TBuilt built, Exception? error)
    {
        using (scope.Enter())
        {
            if (!built.TryTerminate())
            {
                return;
            }

            if (ReferenceEquals(_built, built))
            {
                _built = null;
            }

            if (error is not null)
            {
                built.Failure.OnNext(error);
            }
            else
            {
                built.Failure.OnCompleted();
                built.Completed.OnNext(Unit.Default);
                built.Completed.OnCompleted();
            }
        }
    }

    protected IObservable<IChangeSet<TRow, TKey>> RunQueryStream(
        Func<TBuilt, Action<IChangeSet<TRow, TKey>>, Action<Exception>, Action, IDisposable> attach) =>
        Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var built = Acquire();
            var ended = 0;
            IDisposable? subscription = null;

            void Fault(Exception error)
            {
                if (Interlocked.Exchange(ref ended, 1) == 0)
                {
                    subscription?.Dispose();
                    try
                    {
                        observer.OnError(error);
                    }
#pragma warning disable CA1031
                    catch (Exception)
#pragma warning restore CA1031
                    {
                    }
                }
            }

            void Complete()
            {
                if (Interlocked.Exchange(ref ended, 1) == 0)
                {
                    subscription?.Dispose();
                    try
                    {
                        observer.OnCompleted();
                    }
#pragma warning disable CA1031
                    catch (Exception)
#pragma warning restore CA1031
                    {
                    }
                }
            }

            void DeliverNext(IChangeSet<TRow, TKey> changes)
            {
                if (Volatile.Read(ref ended) != 0)
                {
                    return;
                }

                try
                {
                    observer.OnNext(changes);
                }
#pragma warning disable CA1031
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Fault(ex);
                }
            }

            try
            {
                subscription = attach(built, DeliverNext, Fault, Complete);
                if (Volatile.Read(ref ended) != 0)
                {
                    subscription.Dispose();
                }
            }
            catch
            {
                subscription?.Dispose();
                Release(built);
                throw;
            }

            return Disposable.Create(() =>
            {
                Interlocked.Exchange(ref ended, 1);
                subscription?.Dispose();
                Release(built);
            });
        });

    internal abstract class BuiltBase : IDisposable
    {
        protected readonly Lock DataGate = new();
        private bool _terminated;

        public int References { get; set; }

        public bool IsTerminated => Volatile.Read(ref _terminated);

        public IDisposable? Upstream { get; set; }

        public BehaviorSubject<Exception?> Failure { get; } = new(null);

        public AsyncSubject<Unit> Completed { get; } = new();

        public bool TryTerminate()
        {
            lock (DataGate)
            {
                if (_terminated)
                {
                    return false;
                }

                Volatile.Write(ref _terminated, true);
                return true;
            }
        }

        public abstract void ApplyBatch(IChangeSet<TRow, TKey> changes);

        protected abstract void ClearUnderDataGate();

        public void Dispose()
        {
            Upstream?.Dispose();
            lock (DataGate)
            {
                Volatile.Write(ref _terminated, true);
                ClearUnderDataGate();
            }

            Failure.Dispose();
            Completed.Dispose();
        }
    }

    protected static void ReconcileDictionaryToTarget(
        Dictionary<TKey, TRow> current,
        Dictionary<TKey, TRow>? target,
        out ChangeSet<TRow, TKey>? output)
    {
        output = null;
        if (target is null || target.Count == 0)
        {
            if (current.Count > 0)
            {
                output = new ChangeSet<TRow, TKey>(current.Count);
                foreach (var (key, previous) in current)
                {
                    output.Add(new Change<TRow, TKey>(ChangeReason.Remove, key, previous));
                }

                current.Clear();
            }

            return;
        }

        if (current.Count > 0)
        {
            List<TKey>? removed = null;
            foreach (var key in current.Keys)
            {
                if (!target.ContainsKey(key))
                {
                    (removed ??= []).Add(key);
                }
            }

            if (removed is not null)
            {
                output ??= new ChangeSet<TRow, TKey>();
                foreach (var key in removed)
                {
                    if (current.Remove(key, out var previous))
                    {
                        output.Add(new Change<TRow, TKey>(ChangeReason.Remove, key, previous));
                    }
                }
            }
        }

        foreach (var (key, row) in target)
        {
            if (current.TryGetValue(key, out var existing))
            {
                if (!EqualityComparer<TRow>.Default.Equals(existing, row))
                {
                    current[key] = row;
                    (output ??= new ChangeSet<TRow, TKey>()).Add(
                        new Change<TRow, TKey>(ChangeReason.Update, key, row, DynamicData.Kernel.Optional.Some(existing)));
                }
            }
            else
            {
                current[key] = row;
                (output ??= new ChangeSet<TRow, TKey>()).Add(
                    new Change<TRow, TKey>(ChangeReason.Add, key, row));
            }
        }
    }
}

// =====================================================================================================================
// 1. Equality Indexer Host & Registration (ILiveEqualityIndexer<TValue>)
// =====================================================================================================================

internal enum EqualityLookupKind : byte
{
    Empty = 0,
    NullOnly = 1,
    Single = 2,
    Multi = 3,
}

internal sealed class EqualityLookupToken<TValue>
{
    public static EqualityLookupToken<TValue> Empty { get; } = new(EqualityLookupKind.Empty, default, null, includeNull: false);

    public static EqualityLookupToken<TValue> NullOnly { get; } = new(EqualityLookupKind.NullOnly, default, null, includeNull: true);

    public EqualityLookupToken(EqualityLookupKind kind, TValue? singleValue, TValue[]? multiValues, bool includeNull)
    {
        Kind = kind;
        SingleValue = singleValue;
        MultiValues = multiValues;
        IncludeNull = includeNull;
    }

    public EqualityLookupKind Kind { get; }

    public TValue? SingleValue { get; }

    public TValue[]? MultiValues { get; }

    public bool IncludeNull { get; }

    public bool EquivalentTo(EqualityLookupToken<TValue> other, ILiveEqualityIndexer<TValue> indexer)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Kind != other.Kind || IncludeNull != other.IncludeNull)
        {
            return false;
        }

        return Kind switch
        {
            EqualityLookupKind.Empty or EqualityLookupKind.NullOnly => true,
            EqualityLookupKind.Single => indexer.AreEqual(SingleValue!, other.SingleValue!),
            EqualityLookupKind.Multi => MultiValuesEqual(MultiValues!, other.MultiValues!, indexer),
            _ => false,
        };
    }

    public bool Matches(bool isNull, [AllowNull] TValue value, ILiveEqualityIndexer<TValue> indexer)
    {
        if (isNull)
        {
            return IncludeNull;
        }

        switch (Kind)
        {
            case EqualityLookupKind.Single:
                return indexer.AreEqual(value!, SingleValue!);
            case EqualityLookupKind.Multi:
                var arr = MultiValues!;
                for (var i = 0; i < arr.Length; i++)
                {
                    if (indexer.AreEqual(value!, arr[i]))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool MultiValuesEqual(TValue[] a, TValue[] b, ILiveEqualityIndexer<TValue> indexer)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (!indexer.AreEqual(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class EqualityIndexerHost<TRow, TKey, TValue>(
    LiveScope scope,
    Func<TRow, TValue> selector,
    ILiveEqualityIndexer<TValue> indexer,
    Func<IObservable<IChangeSet<TRow, TKey>>> connect)
    : LiveCapabilityIndexHostBase<TRow, TKey, EqualityIndexerHost<TRow, TKey, TValue>.Built>(scope, connect)
    where TRow : notnull
    where TKey : notnull
{
    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<EqualityLookupToken<TValue>> tokens) =>
        RunQueryStream((built, onNext, onError, onCompleted) => Follow(built, tokens, onNext, onError, onCompleted));

    protected override Built CreateBuilt() => new(selector, indexer);

    private IDisposable Follow(
        Built built,
        IObservable<EqualityLookupToken<TValue>> tokens,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var current = new Dictionary<TKey, TRow>();
        var subscriptions = new CompositeDisposable();
        EqualityLookupToken<TValue>? activeToken = null;
        Watcher? activeWatcher = null;

        var delivery = new LiveIndexDeliveryQueue<TRow, TKey>(
            queryGate,
            () =>
            {
                built.DetachWatcher(activeWatcher);
                activeWatcher = null;
                activeToken = null;
                current.Clear();
            },
            subscriptions,
            onNext,
            onError,
            onCompleted);

        void OnDelta(Watcher watcher, long batchVersion, List<LiveIndexRowDelta<TRow, TKey>> deltas)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed || !ReferenceEquals(watcher, activeWatcher) || batchVersion <= watcher.AttachedAtVersion)
                {
                    return;
                }

                var output = LiveIndexDeliveryQueue<TRow, TKey>.ApplyRowDeltas(current, deltas);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        void OnToken(EqualityLookupToken<TValue> nextToken)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed)
                {
                    return;
                }

                if (activeToken is not null && activeToken.EquivalentTo(nextToken, indexer))
                {
                    return;
                }

                var snapshot = built.SwitchWatcherAndSnapshot(activeWatcher, nextToken, OnDelta, out var nextWatcher);
                activeToken = nextToken;
                activeWatcher = nextWatcher;
                ReconcileDictionaryToTarget(current, snapshot, out var output);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        subscriptions.Add(built.Failure.Subscribe(err => { if (err is not null) delivery.EnqueueError(err); }, delivery.EnqueueError));
        bool skip;
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(built.Completed.Subscribe(_ => delivery.EnqueueCompleted(), delivery.EnqueueError, delivery.EnqueueCompleted));
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(tokens.Subscribe(OnToken, delivery.EnqueueError));

        return Disposable.Create(delivery.DisposeQueue);
    }

    internal sealed class Watcher(
        long attachedAtVersion,
        EqualityLookupToken<TValue> token,
        Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public EqualityLookupToken<TValue> Token { get; } = token;

        public Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> Callback { get; } = callback;

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    internal sealed class Built(Func<TRow, TValue> selector, ILiveEqualityIndexer<TValue> indexer) : BuiltBase
    {
        private readonly ILiveEqualityIndexStore<TValue, TKey> _store = indexer.CreateEqualityStore<TKey>();
        private readonly Dictionary<TKey, (bool HasRow, bool IsNull, TValue? Value, TRow Row)> _rows = [];
        private readonly HashSet<TKey> _nullKeys = [];
        private readonly Dictionary<TKey, Exception> _failures = [];
        private readonly List<Watcher> _watchers = [];
        private long _version;

        public Dictionary<TKey, TRow>? SwitchWatcherAndSnapshot(
            Watcher? previous,
            EqualityLookupToken<TValue> token,
            Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback,
            out Watcher? nextWatcher)
        {
            lock (DataGate)
            {
                DetachWatcherCore(previous);
                if (IsTerminated || token.Kind == EqualityLookupKind.Empty)
                {
                    nextWatcher = null;
                    return null;
                }

                var entry = new Watcher(_version, token, callback);
                _watchers.Add(entry);
                nextWatcher = entry;

                Dictionary<TKey, TRow>? result = null;
                if (token.IncludeNull && _nullKeys.Count > 0)
                {
                    result ??= [];
                    foreach (var k in _nullKeys)
                    {
                        if (_rows.TryGetValue(k, out var r))
                        {
                            result[k] = r.Row;
                        }
                    }
                }

                if (token.Kind == EqualityLookupKind.Single)
                {
                    foreach (var k in _store.Lookup(token.SingleValue!))
                    {
                        if (_rows.TryGetValue(k, out var r))
                        {
                            (result ??= [])[k] = r.Row;
                        }
                    }
                }
                else if (token.Kind == EqualityLookupKind.Multi)
                {
                    foreach (var v in token.MultiValues!)
                    {
                        foreach (var k in _store.Lookup(v))
                        {
                            if (_rows.TryGetValue(k, out var r))
                            {
                                (result ??= [])[k] = r.Row;
                            }
                        }
                    }
                }

                return result;
            }
        }

        public void DetachWatcher(Watcher? watcher)
        {
            if (watcher is null)
            {
                return;
            }

            lock (DataGate)
            {
                DetachWatcherCore(watcher);
            }
        }

        private void DetachWatcherCore(Watcher? watcher)
        {
            if (watcher is null)
            {
                return;
            }

            watcher.Deactivate();
            _watchers.Remove(watcher);
        }

        public override void ApplyBatch(IChangeSet<TRow, TKey> changes)
        {
            Exception? firstFailure;
            bool publishFailure;
            long batchVersion;
            List<(Watcher Watcher, List<LiveIndexRowDelta<TRow, TKey>> Deltas)>? deliveries = null;

            lock (DataGate)
            {
                if (IsTerminated)
                {
                    return;
                }

                batchVersion = ++_version;
                Dictionary<Watcher, List<LiveIndexRowDelta<TRow, TKey>>>? perWatcher = null;

                void NotifyMatchingWatchers(
                    TKey key,
                    bool hadPrev,
                    bool prevNull,
                    [AllowNull] TValue prevVal,
                    bool hasNext,
                    bool nextNull,
                    [AllowNull] TValue nextVal,
                    TRow? nextRow,
                    ChangeReason reason)
                {
                    for (var i = 0; i < _watchers.Count; i++)
                    {
                        var w = _watchers[i];
                        var wasIn = hadPrev && w.Token.Matches(prevNull, prevVal, indexer);
                        var isIn = hasNext && w.Token.Matches(nextNull, nextVal, indexer);
                        if (!wasIn && !isIn)
                        {
                            continue;
                        }

                        perWatcher ??= new(ReferenceEqualityComparer.Instance);
                        if (!perWatcher.TryGetValue(w, out var list))
                        {
                            list = [];
                            perWatcher.Add(w, list);
                        }

                        list.Add(new LiveIndexRowDelta<TRow, TKey>(key, isIn, isIn ? nextRow : default, reason));
                    }
                }

                foreach (var change in changes)
                {
                    if (change.Reason == ChangeReason.Remove)
                    {
                        _failures.Remove(change.Key);
                        if (_rows.Remove(change.Key, out var prev))
                        {
                            if (prev.IsNull)
                            {
                                _nullKeys.Remove(change.Key);
                            }
                            else
                            {
                                _store.Remove(change.Key, prev.Value!);
                            }

                            if (_watchers.Count > 0)
                            {
                                NotifyMatchingWatchers(change.Key, true, prev.IsNull, prev.Value, false, false, default, default, ChangeReason.Remove);
                            }
                        }

                        continue;
                    }

                    if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                    {
                        bool nextNull;
                        TValue? nextVal;
                        try
                        {
                            var extracted = selector(change.Current);
                            if (extracted is null)
                            {
                                nextNull = true;
                                nextVal = default;
                            }
                            else
                            {
                                nextNull = false;
                                nextVal = extracted;
                            }

                            _failures.Remove(change.Key);
                        }
#pragma warning disable CA1031
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            _failures[change.Key] = ex;
                            if (_rows.Remove(change.Key, out var prevFailed))
                            {
                                if (prevFailed.IsNull)
                                {
                                    _nullKeys.Remove(change.Key);
                                }
                                else
                                {
                                    _store.Remove(change.Key, prevFailed.Value!);
                                }

                                if (_watchers.Count > 0)
                                {
                                    NotifyMatchingWatchers(change.Key, true, prevFailed.IsNull, prevFailed.Value, false, false, default, default, ChangeReason.Remove);
                                }
                            }

                            continue;
                        }

                        if (_rows.TryGetValue(change.Key, out var prev))
                        {
                            var sameBucket = (prev.IsNull && nextNull)
                                || (!prev.IsNull && !nextNull && indexer.AreEqual(prev.Value!, nextVal!));
                            if (!sameBucket)
                            {
                                if (prev.IsNull)
                                {
                                    _nullKeys.Remove(change.Key);
                                }
                                else
                                {
                                    _store.Remove(change.Key, prev.Value!);
                                }

                                if (nextNull)
                                {
                                    _nullKeys.Add(change.Key);
                                }
                                else
                                {
                                    _store.Set(change.Key, nextVal!);
                                }
                            }

                            _rows[change.Key] = (true, nextNull, nextVal, change.Current);
                            if (_watchers.Count > 0)
                            {
                                NotifyMatchingWatchers(change.Key, true, prev.IsNull, prev.Value, true, nextNull, nextVal, change.Current, change.Reason);
                            }
                        }
                        else
                        {
                            if (nextNull)
                            {
                                _nullKeys.Add(change.Key);
                            }
                            else
                            {
                                _store.Set(change.Key, nextVal!);
                            }

                            _rows[change.Key] = (true, nextNull, nextVal, change.Current);
                            if (_watchers.Count > 0)
                            {
                                NotifyMatchingWatchers(change.Key, false, false, default, true, nextNull, nextVal, change.Current, change.Reason);
                            }
                        }
                    }
                }

                firstFailure = _failures.Count == 0 ? null : _failures.Values.First();
                publishFailure = !ReferenceEquals(firstFailure, Failure.Value);

                if (perWatcher is { Count: > 0 })
                {
                    deliveries = new(perWatcher.Count);
                    foreach (var (w, list) in perWatcher)
                    {
                        deliveries.Add((w, list));
                    }
                }
            }

            if (!IsTerminated && publishFailure)
            {
                Failure.OnNext(firstFailure);
            }

            if (IsTerminated || deliveries is null)
            {
                return;
            }

            for (var i = 0; i < deliveries.Count; i++)
            {
                if (IsTerminated)
                {
                    return;
                }

                var (w, deltas) = deliveries[i];
                if (w.IsActive)
                {
                    w.Callback(w, batchVersion, deltas);
                }
            }
        }

        protected override void ClearUnderDataGate()
        {
            _watchers.Clear();
            _store.Clear();
            _nullKeys.Clear();
            _rows.Clear();
            _failures.Clear();
        }
    }
}

// =====================================================================================================================
// 2. Range Indexer Host & Registration (ILiveRangeIndexer<TValue>)
// =====================================================================================================================

internal enum RangeLookupMode : byte
{
    Empty = 0,
    Interval = 1,
    MultiPoint = 2,
}

internal sealed class RangeLookupToken<TValue>
{
    public static RangeLookupToken<TValue> Empty { get; } =
        new(RangeLookupMode.Empty, false, default, false, false, default, false, includeNulls: false, hasValueRange: false, null);

    public static RangeLookupToken<TValue> NullOnly { get; } =
        new(RangeLookupMode.Interval, false, default, false, false, default, false, includeNulls: true, hasValueRange: false, null);

    public static RangeLookupToken<TValue> UnboundedWithNulls { get; } =
        new(RangeLookupMode.Interval, false, default, false, false, default, false, includeNulls: true, hasValueRange: true, null);

    public static RangeLookupToken<TValue> UnboundedNonNull { get; } =
        new(RangeLookupMode.Interval, false, default, false, false, default, false, includeNulls: false, hasValueRange: true, null);

    public RangeLookupToken(
        RangeLookupMode mode,
        bool hasLower,
        TValue? lower,
        bool lowerInclusive,
        bool hasUpper,
        TValue? upper,
        bool upperInclusive,
        bool includeNulls,
        bool hasValueRange,
        TValue[]? multiPoints)
    {
        Mode = mode;
        HasLower = hasLower;
        Lower = lower;
        LowerInclusive = lowerInclusive;
        HasUpper = hasUpper;
        Upper = upper;
        UpperInclusive = upperInclusive;
        IncludeNulls = includeNulls;
        HasValueRange = hasValueRange;
        MultiPoints = multiPoints;
    }

    public RangeLookupMode Mode { get; }

    public bool HasLower { get; }

    public TValue? Lower { get; }

    public bool LowerInclusive { get; }

    public bool HasUpper { get; }

    public TValue? Upper { get; }

    public bool UpperInclusive { get; }

    public bool IncludeNulls { get; }

    public bool HasValueRange { get; }

    public TValue[]? MultiPoints { get; }

    public bool EquivalentTo(RangeLookupToken<TValue> other, ILiveRangeIndexer<TValue> indexer)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Mode != other.Mode || IncludeNulls != other.IncludeNulls || HasValueRange != other.HasValueRange)
        {
            return false;
        }

        if (Mode == RangeLookupMode.Empty)
        {
            return true;
        }

        if (Mode == RangeLookupMode.MultiPoint)
        {
            var a = MultiPoints!;
            var b = other.MultiPoints!;
            if (a.Length != b.Length)
            {
                return false;
            }

            for (var i = 0; i < a.Length; i++)
            {
                if (indexer.Compare(a[i], b[i]) != 0)
                {
                    return false;
                }
            }

            return true;
        }

        if (!HasValueRange)
        {
            return true;
        }

        if (HasLower != other.HasLower || LowerInclusive != other.LowerInclusive
            || HasUpper != other.HasUpper || UpperInclusive != other.UpperInclusive)
        {
            return false;
        }

        if (HasLower && indexer.Compare(Lower!, other.Lower!) != 0)
        {
            return false;
        }

        if (HasUpper && indexer.Compare(Upper!, other.Upper!) != 0)
        {
            return false;
        }

        return true;
    }

    public bool Matches(RangeValueKind kind, [AllowNull] TValue value, ILiveRangeIndexer<TValue> indexer)
    {
        if (kind == RangeValueKind.NaN || Mode == RangeLookupMode.Empty)
        {
            return false;
        }

        if (kind == RangeValueKind.Null)
        {
            return IncludeNulls;
        }

        if (Mode == RangeLookupMode.MultiPoint)
        {
            var pts = MultiPoints!;
            for (var i = 0; i < pts.Length; i++)
            {
                if (indexer.Compare(value!, pts[i]) == 0)
                {
                    return true;
                }
            }

            return false;
        }

        if (!HasValueRange)
        {
            return false;
        }

        if (HasLower)
        {
            var c = indexer.Compare(value!, Lower!);
            if (c < 0 || (c == 0 && !LowerInclusive))
            {
                return false;
            }
        }

        if (HasUpper)
        {
            var c = indexer.Compare(value!, Upper!);
            if (c > 0 || (c == 0 && !UpperInclusive))
            {
                return false;
            }
        }

        return true;
    }
}

internal enum RangeValueKind : byte
{
    Valid = 0,
    Null = 1,
    NaN = 2,
}

internal readonly record struct RangeOrderedWindowPlan<TValue>(
    RangeLookupToken<TValue> Range,
    bool Descending);

internal sealed class RangeIndexerHost<TRow, TKey, TValue>(
    LiveScope scope,
    Func<TRow, TValue> selector,
    ILiveRangeIndexer<TValue> indexer,
    Func<IObservable<IChangeSet<TRow, TKey>>> connect)
    : LiveCapabilityIndexHostBase<TRow, TKey, RangeIndexerHost<TRow, TKey, TValue>.Built>(scope, connect)
    where TRow : notnull
    where TKey : notnull
{
    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<RangeLookupToken<TValue>> tokens) =>
        RunQueryStream((built, onNext, onError, onCompleted) => FollowRange(built, tokens, onNext, onError, onCompleted));

    public IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(IObservable<OrderedWindowRequest<TRow>> requests) =>
        RunQueryStream((built, onNext, onError, onCompleted) => FollowWindow(built, requests, onNext, onError, onCompleted));

    protected override Built CreateBuilt() => new(selector, indexer);

    private IDisposable FollowRange(
        Built built,
        IObservable<RangeLookupToken<TValue>> tokens,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var current = new Dictionary<TKey, TRow>();
        var subscriptions = new CompositeDisposable();
        RangeLookupToken<TValue>? activeToken = null;
        RangeWatcher? activeWatcher = null;

        var delivery = new LiveIndexDeliveryQueue<TRow, TKey>(
            queryGate,
            () =>
            {
                built.DetachRangeWatcher(activeWatcher);
                activeWatcher = null;
                activeToken = null;
                current.Clear();
            },
            subscriptions,
            onNext,
            onError,
            onCompleted);

        void OnDelta(RangeWatcher watcher, long batchVersion, List<LiveIndexRowDelta<TRow, TKey>> deltas)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed || !ReferenceEquals(watcher, activeWatcher) || batchVersion <= watcher.AttachedAtVersion)
                {
                    return;
                }

                var output = LiveIndexDeliveryQueue<TRow, TKey>.ApplyRowDeltas(current, deltas);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        void OnToken(RangeLookupToken<TValue> nextToken)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed)
                {
                    return;
                }

                if (activeToken is not null && activeToken.EquivalentTo(nextToken, indexer))
                {
                    return;
                }

                var output = built.SwitchRangeWatcherAndDiff(
                    activeWatcher,
                    activeToken,
                    nextToken,
                    current,
                    OnDelta,
                    out var nextWatcher);
                activeToken = nextToken;
                activeWatcher = nextWatcher;
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        subscriptions.Add(built.Failure.Subscribe(err => { if (err is not null) delivery.EnqueueError(err); }, delivery.EnqueueError));
        bool skip;
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(built.Completed.Subscribe(_ => delivery.EnqueueCompleted(), delivery.EnqueueError, delivery.EnqueueCompleted));
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(tokens.Subscribe(OnToken, delivery.EnqueueError));

        return Disposable.Create(delivery.DisposeQueue);
    }

    private IDisposable FollowWindow(
        Built built,
        IObservable<OrderedWindowRequest<TRow>> requests,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var current = new Dictionary<TKey, TRow>();
        var subscriptions = new CompositeDisposable();
        WindowWatcher? activeWatcher = null;

        var delivery = new LiveIndexDeliveryQueue<TRow, TKey>(
            queryGate,
            () =>
            {
                built.DetachWindowWatcher(activeWatcher);
                activeWatcher = null;
                current.Clear();
            },
            subscriptions,
            onNext,
            onError,
            onCompleted);

        void OnWindowSnapshot(WindowWatcher watcher, long batchVersion, Dictionary<TKey, TRow> target, HashSet<TKey>? refreshed)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed || !ReferenceEquals(watcher, activeWatcher) || batchVersion <= watcher.AttachedAtVersion)
                {
                    return;
                }

                ReconcileDictionaryToTarget(current, target, out var output);
                if (refreshed is { Count: > 0 })
                {
                    foreach (var rk in refreshed)
                    {
                        if (current.TryGetValue(rk, out var row))
                        {
                            (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Refresh, rk, row));
                        }
                    }
                }

                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        void OnRequest(OrderedWindowRequest<TRow> req)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed)
                {
                    return;
                }

                var snapshot = built.SwitchWindowWatcherAndSnapshot(activeWatcher, req, OnWindowSnapshot, out var nextWatcher);
                activeWatcher = nextWatcher;
                ReconcileDictionaryToTarget(current, snapshot, out var output);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        subscriptions.Add(built.Failure.Subscribe(err => { if (err is not null) delivery.EnqueueError(err); }, delivery.EnqueueError));
        bool skip;
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(built.Completed.Subscribe(_ => delivery.EnqueueCompleted(), delivery.EnqueueError, delivery.EnqueueCompleted));
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(requests.Subscribe(OnRequest, delivery.EnqueueError));

        return Disposable.Create(delivery.DisposeQueue);
    }

    internal sealed class RangeWatcher(
        long attachedAtVersion,
        RangeLookupToken<TValue> token,
        Action<RangeWatcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public RangeLookupToken<TValue> Token { get; } = token;

        public Action<RangeWatcher, long, List<LiveIndexRowDelta<TRow, TKey>>> Callback { get; } = callback;

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    internal sealed class WindowWatcher(
        long attachedAtVersion,
        RangeOrderedWindowPlan<TValue> plan,
        int offset,
        int limit,
        Func<TRow, bool>? predicate,
        Action<WindowWatcher, long, Dictionary<TKey, TRow>, HashSet<TKey>?> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public RangeOrderedWindowPlan<TValue> Plan { get; } = plan;

        public int Offset { get; } = offset;

        public int Limit { get; } = limit;

        public Func<TRow, bool>? Predicate { get; } = predicate;

        public Action<WindowWatcher, long, Dictionary<TKey, TRow>, HashSet<TKey>?> Callback { get; } = callback;

        // Watermark state updated under Built.DataGate:
        public HashSet<TKey> PrefixKeys { get; } = [];
        public bool Exhausted { get; set; } = true;
        public bool HasWatermark { get; set; }
        public RangeValueKind WatermarkKind { get; set; }
        public TValue? WatermarkValue { get; set; }
        public TKey? WatermarkKey { get; set; }

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    internal sealed class Built(Func<TRow, TValue> selector, ILiveRangeIndexer<TValue> indexer) : BuiltBase
    {
        private static readonly bool IsFloat = (Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue)) == typeof(float);
        private static readonly bool IsDouble = (Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue)) == typeof(double);
        private static readonly bool KeyIsComparable =
            typeof(IComparable<TKey>).IsAssignableFrom(typeof(TKey))
            || typeof(IComparable).IsAssignableFrom(typeof(TKey));

        private readonly ILiveRangeIndexStore<TValue, TKey> _store = indexer.CreateRangeStore<TKey>();
        private readonly Dictionary<TKey, (RangeValueKind Kind, TValue? Value, TRow Row)> _rows = [];
        private readonly ICollection<TKey> _nullKeys = KeyIsComparable
            ? new SortedSet<TKey>(Comparer<TKey>.Default)
            : new HashSet<TKey>();
        private readonly Dictionary<TKey, Exception> _failures = [];
        private readonly List<RangeWatcher> _rangeWatchers = [];
        private readonly List<WindowWatcher> _windowWatchers = [];
        private long _version;

        public ChangeSet<TRow, TKey>? SwitchRangeWatcherAndDiff(
            RangeWatcher? previous,
            RangeLookupToken<TValue>? previousToken,
            RangeLookupToken<TValue> nextToken,
            Dictionary<TKey, TRow> current,
            Action<RangeWatcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback,
            out RangeWatcher? nextWatcher)
        {
            lock (DataGate)
            {
                DetachRangeWatcherCore(previous);
                if (IsTerminated || nextToken.Mode == RangeLookupMode.Empty)
                {
                    nextWatcher = null;
                    ReconcileDictionaryToTarget(current, null, out var emptyOut);
                    return emptyOut;
                }

                var entry = new RangeWatcher(_version, nextToken, callback);
                _rangeWatchers.Add(entry);
                nextWatcher = entry;

                // Fast path: O(log N + Δ) boundary-delta panning when switching between two overlapping intervals!
                if (previousToken is { Mode: RangeLookupMode.Interval, HasValueRange: true }
                    && nextToken is { Mode: RangeLookupMode.Interval, HasValueRange: true }
                    && IntervalsOverlap(previousToken, nextToken))
                {
                    return ApplyBoundaryDeltaUnderDataGate(previousToken, nextToken, current);
                }

                var snapshot = MaterializeTokenUnderDataGate(nextToken);
                ReconcileDictionaryToTarget(current, snapshot, out var output);
                return output;
            }
        }

        public Dictionary<TKey, TRow>? SwitchWindowWatcherAndSnapshot(
            WindowWatcher? previous,
            OrderedWindowRequest<TRow> request,
            Action<WindowWatcher, long, Dictionary<TKey, TRow>, HashSet<TKey>?> callback,
            out WindowWatcher? nextWatcher)
        {
            lock (DataGate)
            {
                DetachWindowWatcherCore(previous);
                var plan = (RangeOrderedWindowPlan<TValue>)request.WindowPlan;
                if (IsTerminated || request.Limit <= 0 || plan.Range.Mode == RangeLookupMode.Empty)
                {
                    nextWatcher = null;
                    return null;
                }

                var watcher = new WindowWatcher(_version, plan, request.Offset, request.Limit, request.ResidualPredicate, callback);
                _windowWatchers.Add(watcher);
                nextWatcher = watcher;
                return ComputeWindowUnderDataGate(watcher);
            }
        }

        public void DetachRangeWatcher(RangeWatcher? watcher)
        {
            if (watcher is null)
            {
                return;
            }

            lock (DataGate)
            {
                DetachRangeWatcherCore(watcher);
            }
        }

        public void DetachWindowWatcher(WindowWatcher? watcher)
        {
            if (watcher is null)
            {
                return;
            }

            lock (DataGate)
            {
                DetachWindowWatcherCore(watcher);
            }
        }

        private void DetachRangeWatcherCore(RangeWatcher? watcher)
        {
            if (watcher is null)
            {
                return;
            }

            watcher.Deactivate();
            _rangeWatchers.Remove(watcher);
        }

        private void DetachWindowWatcherCore(WindowWatcher? watcher)
        {
            if (watcher is null)
            {
                return;
            }

            watcher.Deactivate();
            _windowWatchers.Remove(watcher);
        }

        private bool IntervalsOverlap(RangeLookupToken<TValue> a, RangeLookupToken<TValue> b)
        {
            // Effective lower = max(a.Lower, b.Lower); effective upper = min(a.Upper, b.Upper).
            bool hasLo;
            TValue? lo;
            bool loInc;
            if (!a.HasLower)
            {
                hasLo = b.HasLower;
                lo = b.Lower;
                loInc = b.LowerInclusive;
            }
            else if (!b.HasLower)
            {
                hasLo = true;
                lo = a.Lower;
                loInc = a.LowerInclusive;
            }
            else
            {
                var c = indexer.Compare(a.Lower!, b.Lower!);
                hasLo = true;
                if (c > 0)
                {
                    lo = a.Lower;
                    loInc = a.LowerInclusive;
                }
                else if (c < 0)
                {
                    lo = b.Lower;
                    loInc = b.LowerInclusive;
                }
                else
                {
                    lo = a.Lower;
                    loInc = a.LowerInclusive && b.LowerInclusive;
                }
            }

            bool hasHi;
            TValue? hi;
            bool hiInc;
            if (!a.HasUpper)
            {
                hasHi = b.HasUpper;
                hi = b.Upper;
                hiInc = b.UpperInclusive;
            }
            else if (!b.HasUpper)
            {
                hasHi = true;
                hi = a.Upper;
                hiInc = a.UpperInclusive;
            }
            else
            {
                var c = indexer.Compare(a.Upper!, b.Upper!);
                hasHi = true;
                if (c < 0)
                {
                    hi = a.Upper;
                    hiInc = a.UpperInclusive;
                }
                else if (c > 0)
                {
                    hi = b.Upper;
                    hiInc = b.UpperInclusive;
                }
                else
                {
                    hi = a.Upper;
                    hiInc = a.UpperInclusive && b.UpperInclusive;
                }
            }

            if (!hasLo || !hasHi)
            {
                return true;
            }

            var cmp = indexer.Compare(lo!, hi!);
            return cmp < 0 || (cmp == 0 && loInc && hiInc);
        }

        private ChangeSet<TRow, TKey>? ApplyBoundaryDeltaUnderDataGate(
            RangeLookupToken<TValue> oldToken,
            RangeLookupToken<TValue> newToken,
            Dictionary<TKey, TRow> current)
        {
            ChangeSet<TRow, TKey>? output = null;

            void RemoveSlice(bool hasLo, TValue? lo, bool loInc, bool hasHi, TValue? hi, bool hiInc)
            {
                foreach (var k in _store.EnumerateRange(hasLo, lo!, loInc, hasHi, hi!, hiInc))
                {
                    if (current.Remove(k, out var prev))
                    {
                        (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Remove, k, prev));
                    }
                }
            }

            void AddSlice(bool hasLo, TValue? lo, bool loInc, bool hasHi, TValue? hi, bool hiInc)
            {
                foreach (var k in _store.EnumerateRange(hasLo, lo!, loInc, hasHi, hi!, hiInc))
                {
                    if (_rows.TryGetValue(k, out var r) && !current.ContainsKey(k))
                    {
                        current[k] = r.Row;
                        (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Add, k, r.Row));
                    }
                }
            }

            // 1. Nulls delta:
            if (oldToken.IncludeNulls && !newToken.IncludeNulls)
            {
                foreach (var k in _nullKeys)
                {
                    if (current.Remove(k, out var prev))
                    {
                        (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Remove, k, prev));
                    }
                }
            }
            else if (!oldToken.IncludeNulls && newToken.IncludeNulls)
            {
                foreach (var k in _nullKeys)
                {
                    if (_rows.TryGetValue(k, out var r) && !current.ContainsKey(k))
                    {
                        current[k] = r.Row;
                        (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Add, k, r.Row));
                    }
                }
            }

            // 2. Left boundary delta: compare lower bounds
            var lowerCmp = CompareLowerBounds(oldToken, newToken);
            if (lowerCmp < 0)
            {
                // old started earlier than new -> [old.Lower .. invert(new.Lower)] is leaving
                RemoveSlice(oldToken.HasLower, oldToken.Lower, oldToken.LowerInclusive, true, newToken.Lower, !newToken.LowerInclusive);
            }
            else if (lowerCmp > 0)
            {
                // new starts earlier than old -> [new.Lower .. invert(old.Lower)] is entering
                AddSlice(newToken.HasLower, newToken.Lower, newToken.LowerInclusive, true, oldToken.Lower, !oldToken.LowerInclusive);
            }

            // 3. Right boundary delta: compare upper bounds
            var upperCmp = CompareUpperBounds(oldToken, newToken);
            if (upperCmp > 0)
            {
                // old ended later than new -> [invert(new.Upper) .. old.Upper] is leaving
                RemoveSlice(true, newToken.Upper, !newToken.UpperInclusive, oldToken.HasUpper, oldToken.Upper, oldToken.UpperInclusive);
            }
            else if (upperCmp < 0)
            {
                // new ends later than old -> [invert(old.Upper) .. new.Upper] is entering
                AddSlice(true, oldToken.Upper, !oldToken.UpperInclusive, newToken.HasUpper, newToken.Upper, newToken.UpperInclusive);
            }

            return output;
        }

        private int CompareLowerBounds(RangeLookupToken<TValue> a, RangeLookupToken<TValue> b)
        {
            if (!a.HasLower && !b.HasLower) return 0;
            if (!a.HasLower) return -1; // -infinity < finite
            if (!b.HasLower) return 1;
            var c = indexer.Compare(a.Lower!, b.Lower!);
            if (c != 0) return c;
            if (a.LowerInclusive == b.LowerInclusive) return 0;
            return a.LowerInclusive ? -1 : 1; // [x starts earlier than (x
        }

        private int CompareUpperBounds(RangeLookupToken<TValue> a, RangeLookupToken<TValue> b)
        {
            if (!a.HasUpper && !b.HasUpper) return 0;
            if (!a.HasUpper) return 1; // +infinity > finite
            if (!b.HasUpper) return -1;
            var c = indexer.Compare(a.Upper!, b.Upper!);
            if (c != 0) return c;
            if (a.UpperInclusive == b.UpperInclusive) return 0;
            return a.UpperInclusive ? 1 : -1; // x] ends later than x)
        }

        private Dictionary<TKey, TRow>? MaterializeTokenUnderDataGate(RangeLookupToken<TValue> token)
        {
            Dictionary<TKey, TRow>? result = null;
            if (token.IncludeNulls && _nullKeys.Count > 0)
            {
                result ??= [];
                foreach (var k in _nullKeys)
                {
                    if (_rows.TryGetValue(k, out var r))
                    {
                        result[k] = r.Row;
                    }
                }
            }

            if (token.Mode == RangeLookupMode.MultiPoint)
            {
                foreach (var pt in token.MultiPoints!)
                {
                    foreach (var k in _store.EnumerateRange(true, pt, true, true, pt, true))
                    {
                        if (_rows.TryGetValue(k, out var r))
                        {
                            (result ??= [])[k] = r.Row;
                        }
                    }
                }
            }
            else if (token.HasValueRange)
            {
                foreach (var k in _store.EnumerateRange(
                    token.HasLower,
                    token.Lower!,
                    token.LowerInclusive,
                    token.HasUpper,
                    token.Upper!,
                    token.UpperInclusive))
                {
                    if (_rows.TryGetValue(k, out var r))
                    {
                        (result ??= [])[k] = r.Row;
                    }
                }
            }

            return result;
        }

        private Dictionary<TKey, TRow> ComputeWindowUnderDataGate(WindowWatcher watcher)
        {
            watcher.PrefixKeys.Clear();
            watcher.Exhausted = true;
            watcher.HasWatermark = false;

            var result = new Dictionary<TKey, TRow>(watcher.Limit);
            var range = watcher.Plan.Range;
            var descending = watcher.Plan.Descending;
            var pred = watcher.Predicate;
            var skipped = 0;
            var taken = 0;

            bool AcceptKey(TKey key, RangeValueKind kind, [AllowNull] TValue val)
            {
                if (!_rows.TryGetValue(key, out var entry))
                {
                    return false;
                }

                if (pred is not null && !pred(entry.Row))
                {
                    return false;
                }

                watcher.PrefixKeys.Add(key);
                watcher.HasWatermark = true;
                watcher.WatermarkKind = kind;
                watcher.WatermarkValue = val;
                watcher.WatermarkKey = key;

                if (skipped < watcher.Offset)
                {
                    skipped++;
                    return false;
                }

                result[key] = entry.Row;
                taken++;
                if (taken >= watcher.Limit)
                {
                    watcher.Exhausted = false;
                    return true;
                }

                return false;
            }

            // Ascending: nulls sort first (Compare(null, nonNull) == -1), ordered by TKey ascending!
            if (!descending && range.IncludeNulls && _nullKeys.Count > 0)
            {
                foreach (var k in _nullKeys)
                {
                    if (AcceptKey(k, RangeValueKind.Null, default))
                    {
                        return result;
                    }
                }
            }

            if (range.Mode == RangeLookupMode.Interval && range.HasValueRange)
            {
                foreach (var k in _store.EnumerateRange(
                    range.HasLower,
                    range.Lower!,
                    range.LowerInclusive,
                    range.HasUpper,
                    range.Upper!,
                    range.UpperInclusive,
                    descending))
                {
                    if (_rows.TryGetValue(k, out var e) && AcceptKey(k, RangeValueKind.Valid, e.Value))
                    {
                        return result;
                    }
                }
            }

            // Descending: nulls sort last, ordered by TKey ascending!
            if (descending && range.IncludeNulls && _nullKeys.Count > 0)
            {
                foreach (var k in _nullKeys)
                {
                    if (AcceptKey(k, RangeValueKind.Null, default))
                    {
                        return result;
                    }
                }
            }

            return result;
        }

        private bool IsAtOrAheadOfWatermark(WindowWatcher watcher, RangeValueKind kind, [AllowNull] TValue value, TKey key)
        {
            if (watcher.Exhausted || !watcher.HasWatermark)
            {
                return true;
            }

            var descending = watcher.Plan.Descending;
            int valueCmp;
            if (kind == RangeValueKind.Null && watcher.WatermarkKind == RangeValueKind.Null)
            {
                valueCmp = 0;
            }
            else if (kind == RangeValueKind.Null)
            {
                // Ascending: null < nonNull (-1); Descending: nonNull < null (+1)
                valueCmp = descending ? 1 : -1;
            }
            else if (watcher.WatermarkKind == RangeValueKind.Null)
            {
                valueCmp = descending ? -1 : 1;
            }
            else
            {
                var c = indexer.Compare(value!, watcher.WatermarkValue!);
                valueCmp = descending ? -c : c;
            }

            if (valueCmp < 0)
            {
                return true;
            }

            if (valueCmp > 0)
            {
                return false;
            }

            if (!KeyIsComparable)
            {
                return true;
            }

            return Comparer<TKey>.Default.Compare(key, watcher.WatermarkKey!) <= 0;
        }

        private static RangeValueKind ClassifyValue([AllowNull] TValue value)
        {
            if (value is null)
            {
                return RangeValueKind.Null;
            }

            if (IsFloat && float.IsNaN((float)(object)value))
            {
                return RangeValueKind.NaN;
            }

            if (IsDouble && double.IsNaN((double)(object)value))
            {
                return RangeValueKind.NaN;
            }

            return RangeValueKind.Valid;
        }

        public override void ApplyBatch(IChangeSet<TRow, TKey> changes)
        {
            Exception? firstFailure;
            bool publishFailure;
            long batchVersion;
            List<(RangeWatcher Watcher, List<LiveIndexRowDelta<TRow, TKey>> Deltas)>? rangeDeliveries = null;
            List<(WindowWatcher Watcher, Dictionary<TKey, TRow> Target, HashSet<TKey>? Refreshed)>? windowDeliveries = null;

            lock (DataGate)
            {
                if (IsTerminated)
                {
                    return;
                }

                batchVersion = ++_version;
                Dictionary<RangeWatcher, List<LiveIndexRowDelta<TRow, TKey>>>? perRange = null;
                HashSet<WindowWatcher>? dirtyWindows = null;
                Dictionary<WindowWatcher, HashSet<TKey>>? windowRefreshes = null;

                void NotifyRangeWatchers(
                    TKey key,
                    bool hadPrev,
                    RangeValueKind prevKind,
                    [AllowNull] TValue prevVal,
                    bool hasNext,
                    RangeValueKind nextKind,
                    [AllowNull] TValue nextVal,
                    TRow? nextRow,
                    ChangeReason reason)
                {
                    for (var i = 0; i < _rangeWatchers.Count; i++)
                    {
                        var w = _rangeWatchers[i];
                        var wasIn = hadPrev && w.Token.Matches(prevKind, prevVal, indexer);
                        var isIn = hasNext && w.Token.Matches(nextKind, nextVal, indexer);
                        if (!wasIn && !isIn)
                        {
                            continue;
                        }

                        perRange ??= new(ReferenceEqualityComparer.Instance);
                        if (!perRange.TryGetValue(w, out var list))
                        {
                            list = [];
                            perRange.Add(w, list);
                        }

                        list.Add(new LiveIndexRowDelta<TRow, TKey>(key, isIn, isIn ? nextRow : default, reason));
                    }
                }

                void CheckWindowWatchers(
                    TKey key,
                    bool hasNext,
                    RangeValueKind nextKind,
                    [AllowNull] TValue nextVal,
                    TRow? nextRow,
                    ChangeReason reason)
                {
                    for (var i = 0; i < _windowWatchers.Count; i++)
                    {
                        var w = _windowWatchers[i];
                        if (dirtyWindows is not null && dirtyWindows.Contains(w))
                        {
                            if (reason == ChangeReason.Refresh && hasNext)
                            {
                                ((windowRefreshes ??= new(ReferenceEqualityComparer.Instance)).TryGetValue(w, out var rSet)
                                    ? rSet
                                    : (windowRefreshes[w] = [])).Add(key);
                            }

                            continue;
                        }

                        if (w.PrefixKeys.Contains(key))
                        {
                            (dirtyWindows ??= new(ReferenceEqualityComparer.Instance)).Add(w);
                            if (reason == ChangeReason.Refresh && hasNext)
                            {
                                ((windowRefreshes ??= new(ReferenceEqualityComparer.Instance)).TryGetValue(w, out var rSet)
                                    ? rSet
                                    : (windowRefreshes[w] = [])).Add(key);
                            }

                            continue;
                        }

                        if (hasNext
                            && w.Plan.Range.Matches(nextKind, nextVal, indexer)
                            && IsAtOrAheadOfWatermark(w, nextKind, nextVal, key)
                            && (w.Predicate is null || w.Predicate(nextRow!)))
                        {
                            (dirtyWindows ??= new(ReferenceEqualityComparer.Instance)).Add(w);
                        }
                    }
                }

                foreach (var change in changes)
                {
                    if (change.Reason == ChangeReason.Remove)
                    {
                        _failures.Remove(change.Key);
                        if (_rows.Remove(change.Key, out var prev))
                        {
                            if (prev.Kind == RangeValueKind.Null)
                            {
                                _nullKeys.Remove(change.Key);
                            }
                            else if (prev.Kind == RangeValueKind.Valid)
                            {
                                _store.Remove(change.Key, prev.Value!);
                            }

                            if (_rangeWatchers.Count > 0)
                            {
                                NotifyRangeWatchers(change.Key, true, prev.Kind, prev.Value, false, default, default, default, ChangeReason.Remove);
                            }

                            if (_windowWatchers.Count > 0)
                            {
                                CheckWindowWatchers(change.Key, false, default, default, default, ChangeReason.Remove);
                            }
                        }

                        continue;
                    }

                    if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                    {
                        RangeValueKind nextKind;
                        TValue? nextVal;
                        try
                        {
                            var extracted = selector(change.Current);
                            nextKind = ClassifyValue(extracted);
                            nextVal = nextKind == RangeValueKind.Valid ? extracted : default;
                            _failures.Remove(change.Key);
                        }
#pragma warning disable CA1031
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            _failures[change.Key] = ex;
                            if (_rows.Remove(change.Key, out var prevFailed))
                            {
                                if (prevFailed.Kind == RangeValueKind.Null)
                                {
                                    _nullKeys.Remove(change.Key);
                                }
                                else if (prevFailed.Kind == RangeValueKind.Valid)
                                {
                                    _store.Remove(change.Key, prevFailed.Value!);
                                }

                                if (_rangeWatchers.Count > 0)
                                {
                                    NotifyRangeWatchers(change.Key, true, prevFailed.Kind, prevFailed.Value, false, default, default, default, ChangeReason.Remove);
                                }

                                if (_windowWatchers.Count > 0)
                                {
                                    CheckWindowWatchers(change.Key, false, default, default, default, ChangeReason.Remove);
                                }
                            }

                            continue;
                        }

                        if (_rows.TryGetValue(change.Key, out var prev))
                        {
                            var sameOrderedSlot = prev.Kind == nextKind
                                && (nextKind != RangeValueKind.Valid || indexer.Compare(prev.Value!, nextVal!) == 0);
                            if (!sameOrderedSlot)
                            {
                                if (prev.Kind == RangeValueKind.Null)
                                {
                                    _nullKeys.Remove(change.Key);
                                }
                                else if (prev.Kind == RangeValueKind.Valid)
                                {
                                    _store.Remove(change.Key, prev.Value!);
                                }

                                if (nextKind == RangeValueKind.Null)
                                {
                                    _nullKeys.Add(change.Key);
                                }
                                else if (nextKind == RangeValueKind.Valid)
                                {
                                    _store.Set(change.Key, nextVal!);
                                }
                            }

                            _rows[change.Key] = (nextKind, nextVal, change.Current);
                            if (_rangeWatchers.Count > 0)
                            {
                                NotifyRangeWatchers(change.Key, true, prev.Kind, prev.Value, true, nextKind, nextVal, change.Current, change.Reason);
                            }

                            if (_windowWatchers.Count > 0)
                            {
                                CheckWindowWatchers(change.Key, true, nextKind, nextVal, change.Current, change.Reason);
                            }
                        }
                        else
                        {
                            if (nextKind == RangeValueKind.Null)
                            {
                                _nullKeys.Add(change.Key);
                            }
                            else if (nextKind == RangeValueKind.Valid)
                            {
                                _store.Set(change.Key, nextVal!);
                            }

                            _rows[change.Key] = (nextKind, nextVal, change.Current);
                            if (_rangeWatchers.Count > 0)
                            {
                                NotifyRangeWatchers(change.Key, false, default, default, true, nextKind, nextVal, change.Current, change.Reason);
                            }

                            if (_windowWatchers.Count > 0)
                            {
                                CheckWindowWatchers(change.Key, true, nextKind, nextVal, change.Current, change.Reason);
                            }
                        }
                    }
                }

                firstFailure = _failures.Count == 0 ? null : _failures.Values.First();
                publishFailure = !ReferenceEquals(firstFailure, Failure.Value);

                if (perRange is { Count: > 0 })
                {
                    rangeDeliveries = new(perRange.Count);
                    foreach (var (w, list) in perRange)
                    {
                        rangeDeliveries.Add((w, list));
                    }
                }

                if (dirtyWindows is { Count: > 0 })
                {
                    windowDeliveries = new(dirtyWindows.Count);
                    foreach (var w in dirtyWindows)
                    {
                        HashSet<TKey>? rSet = null;
                        windowRefreshes?.TryGetValue(w, out rSet);
                        try
                        {
                            var target = ComputeWindowUnderDataGate(w);
                            windowDeliveries.Add((w, target, rSet));
                        }
#pragma warning disable CA1031
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            firstFailure ??= ex;
                            publishFailure = !ReferenceEquals(firstFailure, Failure.Value);
                        }
                    }
                }
            }

            if (!IsTerminated && publishFailure)
            {
                Failure.OnNext(firstFailure);
            }

            if (IsTerminated)
            {
                return;
            }

            if (rangeDeliveries is not null)
            {
                for (var i = 0; i < rangeDeliveries.Count; i++)
                {
                    if (IsTerminated) return;
                    var (w, deltas) = rangeDeliveries[i];
                    if (w.IsActive) w.Callback(w, batchVersion, deltas);
                }
            }

            if (windowDeliveries is not null)
            {
                for (var i = 0; i < windowDeliveries.Count; i++)
                {
                    if (IsTerminated) return;
                    var (w, target, rSet) = windowDeliveries[i];
                    if (w.IsActive) w.Callback(w, batchVersion, target, rSet);
                }
            }
        }

        protected override void ClearUnderDataGate()
        {
            _rangeWatchers.Clear();
            _windowWatchers.Clear();
            _store.Clear();
            _nullKeys.Clear();
            _rows.Clear();
            _failures.Clear();
        }
    }
}

// =====================================================================================================================
// 3. Multi-Value Indexer Host (ILiveMultiValueIndexer<TCollection, TElement>)
// =====================================================================================================================

internal sealed class MultiValueLookupToken<TElement>(bool isNullElement, [AllowNull] TElement element)
{
    public static MultiValueLookupToken<TElement> NullElement { get; } = new(true, default);

    public bool IsNullElement { get; } = isNullElement;

    public TElement? Element { get; } = element;

    public bool EquivalentTo(MultiValueLookupToken<TElement> other, ILiveMultiValueIndexer<object?, TElement>? _ = null, Func<TElement, TElement, bool>? areEqual = null)
    {
        if (ReferenceEquals(this, other)) return true;
        if (IsNullElement != other.IsNullElement) return false;
        return IsNullElement || (areEqual is not null && areEqual(Element!, other.Element!));
    }
}

internal sealed class MultiValueIndexerHost<TRow, TKey, TCollection, TElement>(
    LiveScope scope,
    Func<TRow, TCollection> selector,
    ILiveMultiValueIndexer<TCollection, TElement> indexer,
    Func<IObservable<IChangeSet<TRow, TKey>>> connect)
    : LiveCapabilityIndexHostBase<TRow, TKey, MultiValueIndexerHost<TRow, TKey, TCollection, TElement>.Built>(scope, connect)
    where TRow : notnull
    where TKey : notnull
{
    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<MultiValueLookupToken<TElement>> tokens) =>
        RunQueryStream((built, onNext, onError, onCompleted) => Follow(built, tokens, onNext, onError, onCompleted));

    protected override Built CreateBuilt() => new(selector, indexer);

    private IDisposable Follow(
        Built built,
        IObservable<MultiValueLookupToken<TElement>> tokens,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var current = new Dictionary<TKey, TRow>();
        var subscriptions = new CompositeDisposable();
        MultiValueLookupToken<TElement>? activeToken = null;
        Watcher? activeWatcher = null;

        var delivery = new LiveIndexDeliveryQueue<TRow, TKey>(
            queryGate,
            () =>
            {
                built.DetachWatcher(activeWatcher);
                activeWatcher = null;
                activeToken = null;
                current.Clear();
            },
            subscriptions,
            onNext,
            onError,
            onCompleted);

        void OnDelta(Watcher watcher, long batchVersion, List<LiveIndexRowDelta<TRow, TKey>> deltas)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed || !ReferenceEquals(watcher, activeWatcher) || batchVersion <= watcher.AttachedAtVersion)
                {
                    return;
                }

                var output = LiveIndexDeliveryQueue<TRow, TKey>.ApplyRowDeltas(current, deltas);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        void OnToken(MultiValueLookupToken<TElement> nextToken)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed)
                {
                    return;
                }

                if (activeToken is not null && activeToken.EquivalentTo(nextToken, areEqual: indexer.AreElementsEqual))
                {
                    return;
                }

                var snapshot = built.SwitchWatcherAndSnapshot(activeWatcher, nextToken, OnDelta, out var nextWatcher);
                activeToken = nextToken;
                activeWatcher = nextWatcher;
                ReconcileDictionaryToTarget(current, snapshot, out var output);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        subscriptions.Add(built.Failure.Subscribe(err => { if (err is not null) delivery.EnqueueError(err); }, delivery.EnqueueError));
        bool skip;
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(built.Completed.Subscribe(_ => delivery.EnqueueCompleted(), delivery.EnqueueError, delivery.EnqueueCompleted));
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(tokens.Subscribe(OnToken, delivery.EnqueueError));

        return Disposable.Create(delivery.DisposeQueue);
    }

    internal sealed class Watcher(
        long attachedAtVersion,
        MultiValueLookupToken<TElement> token,
        Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public MultiValueLookupToken<TElement> Token { get; } = token;

        public Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> Callback { get; } = callback;

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    internal sealed class Built(Func<TRow, TCollection> selector, ILiveMultiValueIndexer<TCollection, TElement> indexer) : BuiltBase
    {
        private readonly ILiveMultiValueIndexStore<TElement, TKey> _store = indexer.CreateMultiValueStore<TKey>();
        private readonly Dictionary<TKey, (TElement[] Elements, bool HasNullElement, TRow Row)> _rows = [];
        private readonly HashSet<TKey> _nullElementKeys = [];
        private readonly Dictionary<TKey, Exception> _failures = [];
        private readonly List<Watcher> _watchers = [];
        private long _version;

        public Dictionary<TKey, TRow>? SwitchWatcherAndSnapshot(
            Watcher? previous,
            MultiValueLookupToken<TElement> token,
            Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback,
            out Watcher? nextWatcher)
        {
            lock (DataGate)
            {
                DetachWatcherCore(previous);
                if (IsTerminated)
                {
                    nextWatcher = null;
                    return null;
                }

                var entry = new Watcher(_version, token, callback);
                _watchers.Add(entry);
                nextWatcher = entry;

                Dictionary<TKey, TRow>? result = null;
                if (token.IsNullElement)
                {
                    foreach (var k in _nullElementKeys)
                    {
                        if (_rows.TryGetValue(k, out var r))
                        {
                            (result ??= [])[k] = r.Row;
                        }
                    }
                }
                else
                {
                    foreach (var k in _store.Lookup(token.Element!))
                    {
                        if (_rows.TryGetValue(k, out var r))
                        {
                            (result ??= [])[k] = r.Row;
                        }
                    }
                }

                return result;
            }
        }

        public void DetachWatcher(Watcher? watcher)
        {
            if (watcher is null) return;
            lock (DataGate) DetachWatcherCore(watcher);
        }

        private void DetachWatcherCore(Watcher? watcher)
        {
            if (watcher is null) return;
            watcher.Deactivate();
            _watchers.Remove(watcher);
        }

        private bool RowContainsToken((TElement[] Elements, bool HasNullElement, TRow Row) row, MultiValueLookupToken<TElement> token)
        {
            if (token.IsNullElement)
            {
                return row.HasNullElement;
            }

            var elems = row.Elements;
            var target = token.Element!;
            for (var i = 0; i < elems.Length; i++)
            {
                if (indexer.AreElementsEqual(elems[i], target))
                {
                    return true;
                }
            }

            return false;
        }

        private (TElement[] Elements, bool HasNull) ExtractDeduplicated(TCollection collection)
        {
            if (collection is null)
            {
                return ([], false);
            }

            var seq = indexer.ExtractElements(collection);
            if (seq is null)
            {
                return ([], false);
            }

            List<TElement>? list = null;
            var hasNull = false;
            foreach (var item in seq)
            {
                if (item is null)
                {
                    hasNull = true;
                    continue;
                }

                var exists = false;
                if (list is not null)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (indexer.AreElementsEqual(list[i], item))
                        {
                            exists = true;
                            break;
                        }
                    }
                }

                if (!exists)
                {
                    (list ??= []).Add(item);
                }
            }

            return (list is null ? [] : [.. list], hasNull);
        }

        private static bool ContainsElement(TElement[] array, TElement item, ILiveMultiValueIndexer<TCollection, TElement> idx)
        {
            for (var i = 0; i < array.Length; i++)
            {
                if (idx.AreElementsEqual(array[i], item))
                {
                    return true;
                }
            }

            return false;
        }

        public override void ApplyBatch(IChangeSet<TRow, TKey> changes)
        {
            Exception? firstFailure;
            bool publishFailure;
            long batchVersion;
            List<(Watcher Watcher, List<LiveIndexRowDelta<TRow, TKey>> Deltas)>? deliveries = null;

            lock (DataGate)
            {
                if (IsTerminated) return;
                batchVersion = ++_version;
                Dictionary<Watcher, List<LiveIndexRowDelta<TRow, TKey>>>? perWatcher = null;

                void NotifyWatchers(
                    TKey key,
                    bool hadPrev,
                    (TElement[] Elements, bool HasNullElement, TRow Row) prev,
                    bool hasNext,
                    (TElement[] Elements, bool HasNullElement, TRow Row) next,
                    ChangeReason reason)
                {
                    for (var i = 0; i < _watchers.Count; i++)
                    {
                        var w = _watchers[i];
                        var wasIn = hadPrev && RowContainsToken(prev, w.Token);
                        var isIn = hasNext && RowContainsToken(next, w.Token);
                        if (!wasIn && !isIn) continue;

                        perWatcher ??= new(ReferenceEqualityComparer.Instance);
                        if (!perWatcher.TryGetValue(w, out var list))
                        {
                            list = [];
                            perWatcher.Add(w, list);
                        }

                        list.Add(new LiveIndexRowDelta<TRow, TKey>(key, isIn, isIn ? next.Row : default, reason));
                    }
                }

                foreach (var change in changes)
                {
                    if (change.Reason == ChangeReason.Remove)
                    {
                        _failures.Remove(change.Key);
                        if (_rows.Remove(change.Key, out var prev))
                        {
                            if (prev.HasNullElement) _nullElementKeys.Remove(change.Key);
                            for (var i = 0; i < prev.Elements.Length; i++)
                            {
                                _store.Remove(change.Key, prev.Elements[i]);
                            }

                            if (_watchers.Count > 0) NotifyWatchers(change.Key, true, prev, false, default, ChangeReason.Remove);
                        }

                        continue;
                    }

                    if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                    {
                        TElement[] nextElems;
                        bool nextHasNull;
                        try
                        {
                            var col = selector(change.Current);
                            (nextElems, nextHasNull) = ExtractDeduplicated(col);
                            _failures.Remove(change.Key);
                        }
#pragma warning disable CA1031
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            _failures[change.Key] = ex;
                            if (_rows.Remove(change.Key, out var prevFailed))
                            {
                                if (prevFailed.HasNullElement) _nullElementKeys.Remove(change.Key);
                                for (var i = 0; i < prevFailed.Elements.Length; i++)
                                {
                                    _store.Remove(change.Key, prevFailed.Elements[i]);
                                }

                                if (_watchers.Count > 0) NotifyWatchers(change.Key, true, prevFailed, false, default, ChangeReason.Remove);
                            }

                            continue;
                        }

                        var nextEntry = (nextElems, nextHasNull, change.Current);
                        if (_rows.TryGetValue(change.Key, out var prev))
                        {
                            if (prev.HasNullElement && !nextHasNull) _nullElementKeys.Remove(change.Key);
                            else if (!prev.HasNullElement && nextHasNull) _nullElementKeys.Add(change.Key);

                            for (var i = 0; i < prev.Elements.Length; i++)
                            {
                                if (!ContainsElement(nextElems, prev.Elements[i], indexer))
                                {
                                    _store.Remove(change.Key, prev.Elements[i]);
                                }
                            }

                            for (var i = 0; i < nextElems.Length; i++)
                            {
                                if (!ContainsElement(prev.Elements, nextElems[i], indexer))
                                {
                                    _store.Add(change.Key, nextElems[i]);
                                }
                            }

                            _rows[change.Key] = nextEntry;
                            if (_watchers.Count > 0) NotifyWatchers(change.Key, true, prev, true, nextEntry, change.Reason);
                        }
                        else
                        {
                            if (nextHasNull) _nullElementKeys.Add(change.Key);
                            for (var i = 0; i < nextElems.Length; i++)
                            {
                                _store.Add(change.Key, nextElems[i]);
                            }

                            _rows[change.Key] = nextEntry;
                            if (_watchers.Count > 0) NotifyWatchers(change.Key, false, default, true, nextEntry, change.Reason);
                        }
                    }
                }

                firstFailure = _failures.Count == 0 ? null : _failures.Values.First();
                publishFailure = !ReferenceEquals(firstFailure, Failure.Value);

                if (perWatcher is { Count: > 0 })
                {
                    deliveries = new(perWatcher.Count);
                    foreach (var (w, list) in perWatcher) deliveries.Add((w, list));
                }
            }

            if (!IsTerminated && publishFailure) Failure.OnNext(firstFailure);
            if (IsTerminated || deliveries is null) return;

            for (var i = 0; i < deliveries.Count; i++)
            {
                if (IsTerminated) return;
                var (w, deltas) = deliveries[i];
                if (w.IsActive) w.Callback(w, batchVersion, deltas);
            }
        }

        protected override void ClearUnderDataGate()
        {
            _watchers.Clear();
            _store.Clear();
            _nullElementKeys.Clear();
            _rows.Clear();
            _failures.Clear();
        }
    }
}

// =====================================================================================================================
// 4. Text Indexer Host (ILiveTextIndexer)
// =====================================================================================================================

internal sealed class TextIndexerHost<TRow, TKey>(
    LiveScope scope,
    Func<TRow, string?> selector,
    ILiveTextIndexer indexer,
    Func<IObservable<IChangeSet<TRow, TKey>>> connect)
    : LiveCapabilityIndexHostBase<TRow, TKey, TextIndexerHost<TRow, TKey>.Built>(scope, connect)
    where TRow : notnull
    where TKey : notnull
{
    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<LiveTextQuery> queries) =>
        RunQueryStream((built, onNext, onError, onCompleted) => Follow(built, queries, onNext, onError, onCompleted));

    protected override Built CreateBuilt() => new(selector, indexer);

    private IDisposable Follow(
        Built built,
        IObservable<LiveTextQuery> queries,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var current = new Dictionary<TKey, TRow>();
        var subscriptions = new CompositeDisposable();
        var hasQuery = false;
        LiveTextQuery activeQuery = default;
        Watcher? activeWatcher = null;

        var delivery = new LiveIndexDeliveryQueue<TRow, TKey>(
            queryGate,
            () =>
            {
                built.DetachWatcher(activeWatcher);
                activeWatcher = null;
                hasQuery = false;
                current.Clear();
            },
            subscriptions,
            onNext,
            onError,
            onCompleted);

        void OnDelta(Watcher watcher, long batchVersion, List<LiveIndexRowDelta<TRow, TKey>> deltas)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed || !ReferenceEquals(watcher, activeWatcher) || batchVersion <= watcher.AttachedAtVersion)
                {
                    return;
                }

                var output = LiveIndexDeliveryQueue<TRow, TKey>.ApplyRowDeltas(current, deltas);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        void OnQuery(LiveTextQuery nextQuery)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed)
                {
                    return;
                }

                if (hasQuery && activeQuery.Equals(nextQuery))
                {
                    return;
                }

                var snapshot = built.SwitchWatcherAndSnapshot(activeWatcher, nextQuery, OnDelta, out var nextWatcher);
                hasQuery = true;
                activeQuery = nextQuery;
                activeWatcher = nextWatcher;
                ReconcileDictionaryToTarget(current, snapshot, out var output);
                delivery.EnqueueChangesUnderGate(output);
            }

            delivery.Drain();
        }

        subscriptions.Add(built.Failure.Subscribe(err => { if (err is not null) delivery.EnqueueError(err); }, delivery.EnqueueError));
        bool skip;
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(built.Completed.Subscribe(_ => delivery.EnqueueCompleted(), delivery.EnqueueError, delivery.EnqueueCompleted));
        lock (queryGate) skip = delivery.IsDisposed;
        if (!skip) subscriptions.Add(queries.Subscribe(OnQuery, delivery.EnqueueError));

        return Disposable.Create(delivery.DisposeQueue);
    }

    internal sealed class Watcher(
        long attachedAtVersion,
        LiveTextQuery query,
        Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public LiveTextQuery Query { get; } = query;

        public Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> Callback { get; } = callback;

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    internal sealed class Built(Func<TRow, string?> selector, ILiveTextIndexer indexer) : BuiltBase
    {
        private readonly ILiveTextIndexStore<TKey> _store = indexer.CreateTextStore<TKey>();
        private readonly Dictionary<TKey, (string? Value, TRow Row)> _rows = [];
        private readonly Dictionary<TKey, Exception> _failures = [];
        private readonly List<Watcher> _watchers = [];
        private long _version;

        public Dictionary<TKey, TRow>? SwitchWatcherAndSnapshot(
            Watcher? previous,
            LiveTextQuery query,
            Action<Watcher, long, List<LiveIndexRowDelta<TRow, TKey>>> callback,
            out Watcher? nextWatcher)
        {
            lock (DataGate)
            {
                DetachWatcherCore(previous);
                if (IsTerminated)
                {
                    nextWatcher = null;
                    return null;
                }

                var entry = new Watcher(_version, query, callback);
                _watchers.Add(entry);
                nextWatcher = entry;

                Dictionary<TKey, TRow>? result = null;
                foreach (var k in _store.Lookup(query))
                {
                    if (_rows.TryGetValue(k, out var r))
                    {
                        (result ??= [])[k] = r.Row;
                    }
                }

                return result;
            }
        }

        public void DetachWatcher(Watcher? watcher)
        {
            if (watcher is null) return;
            lock (DataGate) DetachWatcherCore(watcher);
        }

        private void DetachWatcherCore(Watcher? watcher)
        {
            if (watcher is null) return;
            watcher.Deactivate();
            _watchers.Remove(watcher);
        }

        public override void ApplyBatch(IChangeSet<TRow, TKey> changes)
        {
            Exception? firstFailure;
            bool publishFailure;
            long batchVersion;
            List<(Watcher Watcher, List<LiveIndexRowDelta<TRow, TKey>> Deltas)>? deliveries = null;

            lock (DataGate)
            {
                if (IsTerminated) return;
                batchVersion = ++_version;
                Dictionary<Watcher, List<LiveIndexRowDelta<TRow, TKey>>>? perWatcher = null;

                void NotifyWatchers(TKey key, bool hadPrev, string? prevVal, bool hasNext, string? nextVal, TRow? nextRow, ChangeReason reason)
                {
                    for (var i = 0; i < _watchers.Count; i++)
                    {
                        var w = _watchers[i];
                        var wasIn = hadPrev && indexer.Matches(prevVal, w.Query);
                        var isIn = hasNext && indexer.Matches(nextVal, w.Query);
                        if (!wasIn && !isIn) continue;

                        perWatcher ??= new(ReferenceEqualityComparer.Instance);
                        if (!perWatcher.TryGetValue(w, out var list))
                        {
                            list = [];
                            perWatcher.Add(w, list);
                        }

                        list.Add(new LiveIndexRowDelta<TRow, TKey>(key, isIn, isIn ? nextRow : default, reason));
                    }
                }

                foreach (var change in changes)
                {
                    if (change.Reason == ChangeReason.Remove)
                    {
                        _failures.Remove(change.Key);
                        if (_rows.Remove(change.Key, out var prev))
                        {
                            if (prev.Value is not null) _store.Remove(change.Key, prev.Value);
                            if (_watchers.Count > 0) NotifyWatchers(change.Key, true, prev.Value, false, null, default, ChangeReason.Remove);
                        }

                        continue;
                    }

                    if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                    {
                        string? nextVal;
                        try
                        {
                            nextVal = selector(change.Current);
                            _failures.Remove(change.Key);
                        }
#pragma warning disable CA1031
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            _failures[change.Key] = ex;
                            if (_rows.Remove(change.Key, out var prevFailed))
                            {
                                if (prevFailed.Value is not null) _store.Remove(change.Key, prevFailed.Value);
                                if (_watchers.Count > 0) NotifyWatchers(change.Key, true, prevFailed.Value, false, null, default, ChangeReason.Remove);
                            }

                            continue;
                        }

                        if (_rows.TryGetValue(change.Key, out var prev))
                        {
                            if (!string.Equals(prev.Value, nextVal, StringComparison.Ordinal))
                            {
                                if (prev.Value is not null) _store.Remove(change.Key, prev.Value);
                                if (nextVal is not null) _store.Set(change.Key, nextVal);
                            }

                            _rows[change.Key] = (nextVal, change.Current);
                            if (_watchers.Count > 0) NotifyWatchers(change.Key, true, prev.Value, true, nextVal, change.Current, change.Reason);
                        }
                        else
                        {
                            if (nextVal is not null) _store.Set(change.Key, nextVal);
                            _rows[change.Key] = (nextVal, change.Current);
                            if (_watchers.Count > 0) NotifyWatchers(change.Key, false, null, true, nextVal, change.Current, change.Reason);
                        }
                    }
                }

                firstFailure = _failures.Count == 0 ? null : _failures.Values.First();
                publishFailure = !ReferenceEquals(firstFailure, Failure.Value);

                if (perWatcher is { Count: > 0 })
                {
                    deliveries = new(perWatcher.Count);
                    foreach (var (w, list) in perWatcher) deliveries.Add((w, list));
                }
            }

            if (!IsTerminated && publishFailure) Failure.OnNext(firstFailure);
            if (IsTerminated || deliveries is null) return;

            for (var i = 0; i < deliveries.Count; i++)
            {
                if (IsTerminated) return;
                var (w, deltas) = deliveries[i];
                if (w.IsActive) w.Callback(w, batchVersion, deltas);
            }
        }

        protected override void ClearUnderDataGate()
        {
            _watchers.Clear();
            _store.Clear();
            _rows.Clear();
            _failures.Clear();
        }
    }
}

// =====================================================================================================================
// 5. Registered Table Index Adapters & Cost-Based In-Memory Query Planner
// =====================================================================================================================

internal static class RegisteredIndexScalarBinder
{
    public static bool TryBindNonNullScalar<TValue>(object? rawValue, Type underlyingType, [MaybeNullWhen(false)] out TValue typed)
    {
        if (rawValue is null)
        {
            typed = default;
            return false;
        }

        if (IsNonFiniteFloat(rawValue))
        {
            typed = default;
            return false;
        }

        if (rawValue is TValue direct)
        {
            typed = direct;
            return true;
        }

        try
        {
            var converted = LiveSubsetTranslator.ConvertValue(rawValue, underlyingType);
            if (converted is TValue t && !IsNonFiniteFloat(converted))
            {
                if (rawValue is Enum || converted is Enum
                    || Equals(LiveSubsetTranslator.ConvertValue(converted, rawValue.GetType()), rawValue))
                {
                    typed = t;
                    return true;
                }
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        typed = default;
        return false;
    }

    private static bool IsNonFiniteFloat(object? value) =>
        value switch
        {
            float f => float.IsNaN(f) || float.IsInfinity(f),
            double d => double.IsNaN(d) || double.IsInfinity(d),
            _ => false,
        };
}

internal sealed class RegisteredEqualityTableIndex<TRow, TKey, TValue>(
    PropertyInfo property,
    Func<TRow, TValue> selector,
    ILiveEqualityIndexer<TValue> indexer) : IRegisteredTableIndex<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Type _underlyingType = Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue);
    private readonly bool _canHoldNull = default(TValue) is null;
    private readonly ConditionalWeakTable<ILiveTable<TRow, TKey>, EqualityIndexerHost<TRow, TKey, TValue>> _hosts = new();

    public PropertyInfo Property { get; } = property;

    public object IndexInstance => indexer;

    public bool SupportsAutomaticRouting =>
        _underlyingType != typeof(float) && _underlyingType != typeof(double);

    public bool IsBuiltOn(ILiveTable<TRow, TKey> table) => GetHost(table).IsBuilt;

    private EqualityIndexerHost<TRow, TKey, TValue> GetHost(ILiveTable<TRow, TKey> table) =>
        _hosts.GetValue(table, t =>
        {
            var scope = t is ILiveScopedTable s ? s.Scope : new LiveScope();
            return new EqualityIndexerHost<TRow, TKey, TValue>(scope, selector, indexer, t.Connect);
        });

    public bool TryPlanWhere(ColumnClauseGroup group, out RegisteredIndexWherePlan plan)
    {
        plan = default;
        if (!SupportsAutomaticRouting)
        {
            return false;
        }

        for (var i = 0; i < group.Clauses.Count; i++)
        {
            var c = group.Clauses[i];
            switch (c.Kind)
            {
                case InMemoryClauseKind.IsNull:
                    plan = new RegisteredIndexWherePlan(
                        _canHoldNull ? EqualityLookupToken<TValue>.NullOnly : EqualityLookupToken<TValue>.Empty,
                        IndexPlanPriority.ExactPoint,
                        CoveredClauseCount: 1,
                        IsExact: true);
                    return true;

                case InMemoryClauseKind.Comparison when c.ComparisonOperator == LiveComparisonOperator.Equal:
                    if (c.Value is null)
                    {
                        plan = new RegisteredIndexWherePlan(
                            _canHoldNull ? EqualityLookupToken<TValue>.NullOnly : EqualityLookupToken<TValue>.Empty,
                            IndexPlanPriority.ExactPoint,
                            CoveredClauseCount: 1,
                            IsExact: true);
                        return true;
                    }

                    if (!CanHandleDefaultEquality(out var eqExact))
                    {
                        break;
                    }

                    if (RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.Value, _underlyingType, out var singleVal))
                    {
                        plan = new RegisteredIndexWherePlan(
                            new EqualityLookupToken<TValue>(EqualityLookupKind.Single, singleVal, null, includeNull: false),
                            eqExact ? IndexPlanPriority.ExactPoint : IndexPlanPriority.Candidate,
                            CoveredClauseCount: 1,
                            IsExact: eqExact);
                        return true;
                    }

                    break;

                case InMemoryClauseKind.StringMatch when c.StringOperator == LiveStringOperator.Equals
                    && _underlyingType == typeof(string)
                    && c.Pattern is not null
                    && CanHandleStringComparison(c.StringComparison ?? StringComparison.Ordinal, out var strExact):
                    if (RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.Pattern, _underlyingType, out var strVal))
                    {
                        plan = new RegisteredIndexWherePlan(
                            new EqualityLookupToken<TValue>(EqualityLookupKind.Single, strVal, null, includeNull: false),
                            strExact ? IndexPlanPriority.ExactPoint : IndexPlanPriority.Candidate,
                            CoveredClauseCount: 1,
                            IsExact: strExact);
                        return true;
                    }

                    break;

                case InMemoryClauseKind.In when c.InValues is not null && CanHandleDefaultEquality(out var inExact):
                {
                    var values = new List<TValue>(c.InValues.Count);
                    var allBound = true;
                    for (var j = 0; j < c.InValues.Count; j++)
                    {
                        if (!RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.InValues[j], _underlyingType, out var v))
                        {
                            allBound = false;
                            break;
                        }

                        var dup = false;
                        for (var k = 0; k < values.Count; k++)
                        {
                            if (indexer.AreEqual(values[k], v))
                            {
                                dup = true;
                                break;
                            }
                        }

                        if (!dup)
                        {
                            values.Add(v);
                        }
                    }

                    if (!allBound)
                    {
                        break;
                    }

                    EqualityLookupToken<TValue> tok = values.Count switch
                    {
                        0 => EqualityLookupToken<TValue>.Empty,
                        1 => new EqualityLookupToken<TValue>(EqualityLookupKind.Single, values[0], null, includeNull: false),
                        _ => new EqualityLookupToken<TValue>(EqualityLookupKind.Multi, default, [.. values], includeNull: false),
                    };
                    var prio = !inExact
                        ? IndexPlanPriority.Candidate
                        : (values.Count <= 1 ? IndexPlanPriority.ExactPoint : IndexPlanPriority.ExactMultiPoint);
                    plan = new RegisteredIndexWherePlan(tok, prio, CoveredClauseCount: 1, IsExact: inExact);
                    return true;
                }
            }
        }

        return false;
    }

    private bool CanHandleDefaultEquality(out bool isExact)
    {
        if (indexer.IsCandidateOnly)
        {
            isExact = false;
            return indexer.UsesDefaultEquality
                || (_underlyingType == typeof(string) && indexer.StringComparison is StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase);
        }

        if (indexer.UsesDefaultEquality)
        {
            isExact = true;
            return true;
        }

        if (_underlyingType == typeof(string))
        {
            return CanHandleStringComparison(StringComparison.Ordinal, out isExact);
        }

        // Coarser custom reflexive equality comparer on non-string value/reference types is safe as a candidate superset.
        isExact = false;
        return true;
    }

    private bool CanHandleStringComparison(StringComparison queryComparison, out bool isExact)
    {
        isExact = false;
        var idxCmp = indexer.StringComparison ?? (indexer.UsesDefaultEquality ? StringComparison.Ordinal : (StringComparison?)null);
        if (idxCmp is null)
        {
            return false;
        }

        if (idxCmp.Value == queryComparison)
        {
            isExact = !indexer.IsCandidateOnly;
            return true;
        }

        // OrdinalIgnoreCase bucket is a guaranteed superset of Ordinal equality.
        if (idxCmp.Value == StringComparison.OrdinalIgnoreCase && queryComparison == StringComparison.Ordinal)
        {
            isExact = false;
            return true;
        }

        return false;
    }

    public bool TryPlanOrderedWindow(
        LiveSortDirection direction,
        object? customOrderComparer,
        ColumnClauseGroup? sameColumnWhere,
        out object windowPlan)
    {
        windowPlan = default!;
        return false;
    }

    public IObservable<IChangeSet<TRow, TKey>> LookupConstant(ILiveTable<TRow, TKey> table, object lookupToken) =>
        GetHost(table).Lookup(Observable.Return((EqualityLookupToken<TValue>)lookupToken));

    public IObservable<IChangeSet<TRow, TKey>> LookupReactive(ILiveTable<TRow, TKey> table, IObservable<object> lookupTokens) =>
        GetHost(table).Lookup(lookupTokens.Select(static t => (EqualityLookupToken<TValue>)t));

    public IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(
        ILiveTable<TRow, TKey> table,
        IObservable<OrderedWindowRequest<TRow>> requests) =>
        throw new NotSupportedException();
}

internal sealed class RegisteredRangeTableIndex<TRow, TKey, TValue>(
    PropertyInfo property,
    Func<TRow, TValue> selector,
    ILiveRangeIndexer<TValue> indexer) : IRegisteredTableIndex<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Type _underlyingType = Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue);
    private readonly bool _canHoldNull = default(TValue) is null;
    private readonly ConditionalWeakTable<ILiveTable<TRow, TKey>, RangeIndexerHost<TRow, TKey, TValue>> _hosts = new();

    public PropertyInfo Property { get; } = property;

    public object IndexInstance => indexer;

    public bool SupportsAutomaticRouting => true;

    public bool IsBuiltOn(ILiveTable<TRow, TKey> table) => GetHost(table).IsBuilt;

    private RangeIndexerHost<TRow, TKey, TValue> GetHost(ILiveTable<TRow, TKey> table) =>
        _hosts.GetValue(table, t =>
        {
            var scope = t is ILiveScopedTable s ? s.Scope : new LiveScope();
            return new RangeIndexerHost<TRow, TKey, TValue>(scope, selector, indexer, t.Connect);
        });

    public bool TryPlanWhere(ColumnClauseGroup group, out RegisteredIndexWherePlan plan)
    {
        plan = default;
        if (TryBuildIntervalFromClauses(group.Clauses, out var intervalToken, out var covered, out var allExact) && covered > 0)
        {
            var isPoint = intervalToken.Mode == RangeLookupMode.Empty
                || (!intervalToken.HasValueRange && intervalToken.IncludeNulls)
                || (intervalToken.HasLower && intervalToken.HasUpper
                    && intervalToken.LowerInclusive && intervalToken.UpperInclusive
                    && indexer.Compare(intervalToken.Lower!, intervalToken.Upper!) == 0);
            var prio = !allExact
                ? IndexPlanPriority.Candidate
                : (isPoint ? IndexPlanPriority.ExactPoint : IndexPlanPriority.ExactRangeOrPrefix);
            plan = new RegisteredIndexWherePlan(intervalToken, prio, covered, allExact);
            return true;
        }

        // Check multi-point IN clause:
        for (var i = 0; i < group.Clauses.Count; i++)
        {
            var c = group.Clauses[i];
            if (c.Kind == InMemoryClauseKind.In && c.InValues is not null && CanUseEqualityOnRange(null, out var inExact))
            {
                var pts = new List<TValue>(c.InValues.Count);
                var allBound = true;
                for (var j = 0; j < c.InValues.Count; j++)
                {
                    if (!RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.InValues[j], _underlyingType, out var v))
                    {
                        allBound = false;
                        break;
                    }

                    var dup = false;
                    for (var k = 0; k < pts.Count; k++)
                    {
                        if (indexer.Compare(pts[k], v) == 0)
                        {
                            dup = true;
                            break;
                        }
                    }

                    if (!dup)
                    {
                        pts.Add(v);
                    }
                }

                if (allBound)
                {
                    RangeLookupToken<TValue> tok = pts.Count switch
                    {
                        0 => RangeLookupToken<TValue>.Empty,
                        1 => new RangeLookupToken<TValue>(RangeLookupMode.Interval, true, pts[0], true, true, pts[0], true, includeNulls: false, hasValueRange: true, null),
                        _ => new RangeLookupToken<TValue>(RangeLookupMode.MultiPoint, false, default, false, false, default, false, includeNulls: false, hasValueRange: true, [.. pts]),
                    };
                    var prio = !inExact
                        ? IndexPlanPriority.Candidate
                        : (pts.Count <= 1 ? IndexPlanPriority.ExactPoint : IndexPlanPriority.ExactMultiPoint);
                    plan = new RegisteredIndexWherePlan(tok, prio, CoveredClauseCount: 1, IsExact: inExact);
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryPlanOrderedWindow(
        LiveSortDirection direction,
        object? customOrderComparer,
        ColumnClauseGroup? sameColumnWhere,
        out object windowPlan)
    {
        windowPlan = default!;
        if (indexer.IsCandidateOnly)
        {
            return false;
        }

        // OrderBy on float/double can include NaN rows whose position differs from valid finite numbers.
        if (_underlyingType == typeof(float) || _underlyingType == typeof(double))
        {
            return false;
        }

        // Under culture-sensitive default string ordering, Compare("ss", "ß") == 0 collapses distinct strings into one
        // value bucket in TKey order; verify exact order compatibility.
        if (!MatchesOrderComparer(customOrderComparer))
        {
            return false;
        }

        var rangeToken = RangeLookupToken<TValue>.UnboundedWithNulls;
        if (sameColumnWhere is { Clauses.Count: > 0 }
            && TryBuildIntervalFromClauses(sameColumnWhere.Clauses, out var narrowed, out var covered, out var exact)
            && covered > 0
            && exact)
        {
            rangeToken = narrowed;
        }

        windowPlan = new RangeOrderedWindowPlan<TValue>(rangeToken, direction == LiveSortDirection.Descending);
        return true;
    }

    private bool MatchesOrderComparer(object? customOrderComparer)
    {
        if (customOrderComparer is null)
        {
            return indexer.UsesDefaultOrdering;
        }

        return indexer.ComparerInstance is not null && Equals(customOrderComparer, indexer.ComparerInstance);
    }

    private bool MatchesRangeClauseOrdering(InMemoryColumnClause clause)
    {
        if (clause.CustomComparer is not null)
        {
            return indexer.ComparerInstance is not null && Equals(clause.CustomComparer, indexer.ComparerInstance);
        }

        if (clause.StringComparison is { } sc)
        {
            return indexer.StringComparison == sc;
        }

        return indexer.UsesDefaultOrdering
            || (_underlyingType == typeof(string) && indexer.StringComparison == StringComparison.CurrentCulture);
    }

    private bool CanUseEqualityOnRange(StringComparison? queryStringComparison, out bool isExact)
    {
        isExact = false;
        if (_underlyingType == typeof(string))
        {
            var requested = queryStringComparison ?? StringComparison.Ordinal;
            if (indexer.StringComparison is { } idxSc)
            {
                if (idxSc == requested)
                {
                    isExact = !indexer.IsCandidateOnly;
                    return true;
                }

                if (idxSc == StringComparison.OrdinalIgnoreCase && requested == StringComparison.Ordinal)
                {
                    isExact = false;
                    return true;
                }

                return false;
            }

            if (indexer.UsesDefaultOrdering && requested == StringComparison.Ordinal)
            {
                // Culture Compare(a, b) == 0 is a superset of Ordinal a == b (e.g. "ss" vs "ß").
                isExact = false;
                return true;
            }

            return false;
        }

        if (!indexer.UsesDefaultOrdering)
        {
            isExact = false;
            return true;
        }

        isExact = !indexer.IsCandidateOnly;
        return true;
    }

    private bool TryBuildIntervalFromClauses(
        IReadOnlyList<InMemoryColumnClause> clauses,
        out RangeLookupToken<TValue> token,
        out int coveredCount,
        out bool allExact)
    {
        coveredCount = 0;
        allExact = !indexer.IsCandidateOnly;
        var hasLo = false;
        TValue? lo = default;
        var loInc = false;
        var hasHi = false;
        TValue? hi = default;
        var hiInc = false;
        var wantsNullOnly = false;
        var excludesNull = false;

        void TightenLower(TValue val, bool inclusive)
        {
            excludesNull = true;
            if (!hasLo)
            {
                hasLo = true;
                lo = val;
                loInc = inclusive;
                return;
            }

            var c = indexer.Compare(val, lo!);
            if (c > 0)
            {
                lo = val;
                loInc = inclusive;
            }
            else if (c == 0 && !inclusive)
            {
                loInc = false;
            }
        }

        void TightenUpper(TValue val, bool inclusive)
        {
            excludesNull = true;
            if (!hasHi)
            {
                hasHi = true;
                hi = val;
                hiInc = inclusive;
                return;
            }

            var c = indexer.Compare(val, hi!);
            if (c < 0)
            {
                hi = val;
                hiInc = inclusive;
            }
            else if (c == 0 && !inclusive)
            {
                hiInc = false;
            }
        }

        for (var i = 0; i < clauses.Count; i++)
        {
            var c = clauses[i];
            switch (c.Kind)
            {
                case InMemoryClauseKind.IsNull:
                    wantsNullOnly = true;
                    coveredCount++;
                    break;

                case InMemoryClauseKind.IsNotNull:
                    excludesNull = true;
                    coveredCount++;
                    break;

                case InMemoryClauseKind.StringMatch when c.StringOperator == LiveStringOperator.Equals
                    && _underlyingType == typeof(string)
                    && c.Pattern is not null
                    && CanUseEqualityOnRange(c.StringComparison, out var strEqExact)
                    && RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.Pattern, _underlyingType, out var strEqVal):
                    TightenLower(strEqVal, inclusive: true);
                    TightenUpper(strEqVal, inclusive: true);
                    if (!strEqExact) allExact = false;
                    coveredCount++;
                    break;

                case InMemoryClauseKind.Comparison:
                    if (c.Value is null)
                    {
                        if (c.ComparisonOperator == LiveComparisonOperator.Equal)
                        {
                            wantsNullOnly = true;
                            coveredCount++;
                        }
                        else if (c.ComparisonOperator == LiveComparisonOperator.NotEqual)
                        {
                            excludesNull = true;
                            coveredCount++;
                        }

                        break;
                    }

                    if (c.ComparisonOperator == LiveComparisonOperator.Equal)
                    {
                        if (CanUseEqualityOnRange(c.StringComparison, out var eqExact)
                            && RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.Value, _underlyingType, out var eqVal))
                        {
                            TightenLower(eqVal, inclusive: true);
                            TightenUpper(eqVal, inclusive: true);
                            if (!eqExact) allExact = false;
                            coveredCount++;
                        }

                        break;
                    }

                    if (c.ComparisonOperator is LiveComparisonOperator.GreaterThan
                        or LiveComparisonOperator.GreaterThanOrEqual
                        or LiveComparisonOperator.LessThan
                        or LiveComparisonOperator.LessThanOrEqual)
                    {
                        if (!MatchesRangeClauseOrdering(c)
                            || !RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.Value, _underlyingType, out var boundVal))
                        {
                            break;
                        }

                        switch (c.ComparisonOperator)
                        {
                            case LiveComparisonOperator.GreaterThan:
                                TightenLower(boundVal, inclusive: false);
                                break;
                            case LiveComparisonOperator.GreaterThanOrEqual:
                                TightenLower(boundVal, inclusive: true);
                                break;
                            case LiveComparisonOperator.LessThan:
                                TightenUpper(boundVal, inclusive: false);
                                break;
                            case LiveComparisonOperator.LessThanOrEqual:
                                TightenUpper(boundVal, inclusive: true);
                                break;
                        }

                        coveredCount++;
                    }

                    break;
            }
        }

        if (coveredCount == 0)
        {
            token = RangeLookupToken<TValue>.Empty;
            return false;
        }

        if (wantsNullOnly)
        {
            if (excludesNull || !_canHoldNull)
            {
                token = RangeLookupToken<TValue>.Empty;
                return true;
            }

            token = RangeLookupToken<TValue>.NullOnly;
            return true;
        }

        if (hasLo && hasHi)
        {
            var cmp = indexer.Compare(lo!, hi!);
            if (cmp > 0 || (cmp == 0 && (!loInc || !hiInc)))
            {
                token = RangeLookupToken<TValue>.Empty;
                return true;
            }
        }

        token = new RangeLookupToken<TValue>(
            RangeLookupMode.Interval,
            hasLo,
            lo,
            loInc,
            hasHi,
            hi,
            hiInc,
            includeNulls: !excludesNull && !hasLo && !hasHi && _canHoldNull,
            hasValueRange: true,
            multiPoints: null);
        return true;
    }

    public IObservable<IChangeSet<TRow, TKey>> LookupConstant(ILiveTable<TRow, TKey> table, object lookupToken) =>
        GetHost(table).Lookup(Observable.Return((RangeLookupToken<TValue>)lookupToken));

    public IObservable<IChangeSet<TRow, TKey>> LookupReactive(ILiveTable<TRow, TKey> table, IObservable<object> lookupTokens) =>
        GetHost(table).Lookup(lookupTokens.Select(static t => (RangeLookupToken<TValue>)t));

    public IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(
        ILiveTable<TRow, TKey> table,
        IObservable<OrderedWindowRequest<TRow>> requests) =>
        GetHost(table).WatchOrderedWindow(requests);
}

internal sealed class RegisteredMultiValueTableIndex<TRow, TKey, TCollection, TElement>(
    PropertyInfo property,
    Func<TRow, TCollection> selector,
    ILiveMultiValueIndexer<TCollection, TElement> indexer) : IRegisteredTableIndex<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Type _underlyingElementType = Nullable.GetUnderlyingType(typeof(TElement)) ?? typeof(TElement);
    private readonly bool _elementCanHoldNull = default(TElement) is null;
    private readonly ConditionalWeakTable<ILiveTable<TRow, TKey>, MultiValueIndexerHost<TRow, TKey, TCollection, TElement>> _hosts = new();

    public PropertyInfo Property { get; } = property;

    public object IndexInstance => indexer;

    public bool SupportsAutomaticRouting =>
        _underlyingElementType != typeof(float) && _underlyingElementType != typeof(double);

    public bool IsBuiltOn(ILiveTable<TRow, TKey> table) => GetHost(table).IsBuilt;

    private MultiValueIndexerHost<TRow, TKey, TCollection, TElement> GetHost(ILiveTable<TRow, TKey> table) =>
        _hosts.GetValue(table, t =>
        {
            var scope = t is ILiveScopedTable s ? s.Scope : new LiveScope();
            return new MultiValueIndexerHost<TRow, TKey, TCollection, TElement>(scope, selector, indexer, t.Connect);
        });

    public bool TryPlanWhere(ColumnClauseGroup group, out RegisteredIndexWherePlan plan)
    {
        plan = default;
        if (!SupportsAutomaticRouting)
        {
            return false;
        }

        for (var i = 0; i < group.Clauses.Count; i++)
        {
            var c = group.Clauses[i];
            if (c.Kind != InMemoryClauseKind.ElementContains)
            {
                continue;
            }

            if (!MatchesElementComparer(c.CustomComparer, out var isExact))
            {
                continue;
            }

            if (c.Value is null)
            {
                if (!_elementCanHoldNull)
                {
                    continue;
                }

                plan = new RegisteredIndexWherePlan(
                    MultiValueLookupToken<TElement>.NullElement,
                    isExact ? IndexPlanPriority.ExactMultiPoint : IndexPlanPriority.Candidate,
                    CoveredClauseCount: 1,
                    IsExact: isExact);
                return true;
            }

            if (RegisteredIndexScalarBinder.TryBindNonNullScalar<TElement>(c.Value, _underlyingElementType, out var elem))
            {
                plan = new RegisteredIndexWherePlan(
                    new MultiValueLookupToken<TElement>(isNullElement: false, elem),
                    isExact ? IndexPlanPriority.ExactMultiPoint : IndexPlanPriority.Candidate,
                    CoveredClauseCount: 1,
                    IsExact: isExact);
                return true;
            }
        }

        return false;
    }

    private bool MatchesElementComparer(object? customComparer, out bool isExact)
    {
        isExact = false;
        if (customComparer is null)
        {
            if (indexer.UsesDefaultEquality)
            {
                isExact = !indexer.IsCandidateOnly;
                return true;
            }

            if (_underlyingElementType == typeof(string) && indexer.StringComparison == StringComparison.OrdinalIgnoreCase)
            {
                // OrdinalIgnoreCase bucket is a superset of default Ordinal Contains.
                isExact = false;
                return true;
            }

            return false;
        }

        if (_underlyingElementType == typeof(string)
            && LiveIndexer.TryRecognizeStringComparer(customComparer) is { } querySc
            && indexer.StringComparison is { } idxSc)
        {
            if (idxSc == querySc)
            {
                isExact = !indexer.IsCandidateOnly;
                return true;
            }

            if (idxSc == StringComparison.OrdinalIgnoreCase && querySc == StringComparison.Ordinal)
            {
                isExact = false;
                return true;
            }
        }

        return false;
    }

    public bool TryPlanOrderedWindow(
        LiveSortDirection direction,
        object? customOrderComparer,
        ColumnClauseGroup? sameColumnWhere,
        out object windowPlan)
    {
        windowPlan = default!;
        return false;
    }

    public IObservable<IChangeSet<TRow, TKey>> LookupConstant(ILiveTable<TRow, TKey> table, object lookupToken) =>
        GetHost(table).Lookup(Observable.Return((MultiValueLookupToken<TElement>)lookupToken));

    public IObservable<IChangeSet<TRow, TKey>> LookupReactive(ILiveTable<TRow, TKey> table, IObservable<object> lookupTokens) =>
        GetHost(table).Lookup(lookupTokens.Select(static t => (MultiValueLookupToken<TElement>)t));

    public IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(
        ILiveTable<TRow, TKey> table,
        IObservable<OrderedWindowRequest<TRow>> requests) =>
        throw new NotSupportedException();
}

internal sealed class RegisteredTextTableIndex<TRow, TKey>(
    PropertyInfo property,
    Func<TRow, string?> selector,
    ILiveTextIndexer indexer) : IRegisteredTableIndex<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly ConditionalWeakTable<ILiveTable<TRow, TKey>, TextIndexerHost<TRow, TKey>> _hosts = new();

    public PropertyInfo Property { get; } = property;

    public object IndexInstance => indexer;

    public bool SupportsAutomaticRouting => true;

    public bool IsBuiltOn(ILiveTable<TRow, TKey> table) => GetHost(table).IsBuilt;

    private TextIndexerHost<TRow, TKey> GetHost(ILiveTable<TRow, TKey> table) =>
        _hosts.GetValue(table, t =>
        {
            var scope = t is ILiveScopedTable s ? s.Scope : new LiveScope();
            return new TextIndexerHost<TRow, TKey>(scope, selector, indexer, t.Connect);
        });

    public bool TryPlanWhere(ColumnClauseGroup group, out RegisteredIndexWherePlan plan)
    {
        plan = default;
        for (var i = 0; i < group.Clauses.Count; i++)
        {
            var c = group.Clauses[i];
            LiveTextQuery query;
            if (c.Kind == InMemoryClauseKind.StringMatch && c.Pattern is not null)
            {
                var kind = c.StringOperator switch
                {
                    LiveStringOperator.Equals => LiveTextMatchKind.Equals,
                    LiveStringOperator.StartsWith => LiveTextMatchKind.StartsWith,
                    LiveStringOperator.Contains => LiveTextMatchKind.Contains,
                    _ => LiveTextMatchKind.EndsWith,
                };
                query = new LiveTextQuery(kind, c.Pattern, c.StringComparison ?? StringComparison.Ordinal);
            }
            else if (c.Kind == InMemoryClauseKind.Comparison
                && c.ComparisonOperator == LiveComparisonOperator.Equal
                && c.Value is string eqStr)
            {
                query = new LiveTextQuery(LiveTextMatchKind.Equals, eqStr, c.StringComparison ?? StringComparison.Ordinal);
            }
            else
            {
                continue;
            }

            if (!indexer.CanHandle(query, out var isExact))
            {
                continue;
            }

            var effectiveExact = isExact && !indexer.IsCandidateOnly;
            var prio = !effectiveExact
                ? IndexPlanPriority.Candidate
                : (query.Kind == LiveTextMatchKind.Equals ? IndexPlanPriority.ExactPoint : IndexPlanPriority.ExactRangeOrPrefix);
            plan = new RegisteredIndexWherePlan(query, prio, CoveredClauseCount: 1, IsExact: effectiveExact);
            return true;
        }

        return false;
    }

    public bool TryPlanOrderedWindow(
        LiveSortDirection direction,
        object? customOrderComparer,
        ColumnClauseGroup? sameColumnWhere,
        out object windowPlan)
    {
        windowPlan = default!;
        return false;
    }

    public IObservable<IChangeSet<TRow, TKey>> LookupConstant(ILiveTable<TRow, TKey> table, object lookupToken) =>
        GetHost(table).Lookup(Observable.Return((LiveTextQuery)lookupToken));

    public IObservable<IChangeSet<TRow, TKey>> LookupReactive(ILiveTable<TRow, TKey> table, IObservable<object> lookupTokens) =>
        GetHost(table).Lookup(lookupTokens.Select(static t => (LiveTextQuery)t));

    public IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(
        ILiveTable<TRow, TKey> table,
        IObservable<OrderedWindowRequest<TRow>> requests) =>
        throw new NotSupportedException();
}

internal static class InMemoryIndexPlanner
{
    public static bool TrySelectBestIndexPlan<TRow, TKey>(
        LiveWhereNode? whereNode,
        IReadOnlyList<InMemoryColumnClause>? extraClauses,
        ILiveSubsetTable<TRow, TKey>? subsetTable,
        LiveOrderClause? primaryOrder,
        object? customOrderComparer,
        bool hasLimit,
        bool allowOrderedWindow,
        out IRegisteredTableIndex<TRow, TKey> selectedIndex,
        out object selectedTokenOrWindowPlan,
        out bool isOrderedWindow,
        out bool requiresResidualWhereFilter)
        where TRow : notnull
        where TKey : notnull
    {
        selectedIndex = default!;
        selectedTokenOrWindowPlan = default!;
        isOrderedWindow = false;
        requiresResidualWhereFilter = true;

        if (subsetTable is not { HasRegisteredIndexes: true })
        {
            return false;
        }

        CollectColumnClauses(whereNode, extraClauses, out var byColumn, out var totalClauseCount, out var hasNonColumnClause);

        IRegisteredTableIndex<TRow, TKey>? bestWhereIndex = null;
        RegisteredIndexWherePlan bestWherePlan = default;
        var bestWhereBuilt = false;

        if (byColumn is not null)
        {
            foreach (var (col, list) in byColumn)
            {
                var group = new ColumnClauseGroup(col, list);
                var registered = subsetTable.GetRegisteredIndexes(col);
                for (var i = 0; i < registered.Count; i++)
                {
                    var idx = registered[i];
                    if (!idx.SupportsAutomaticRouting || !idx.TryPlanWhere(group, out var candidate))
                    {
                        continue;
                    }

                    var isBuilt = idx.IsBuiltOn(subsetTable);
                    if (bestWhereIndex is null || IsBetterPlan(candidate, isBuilt, bestWherePlan, bestWhereBuilt))
                    {
                        bestWhereIndex = idx;
                        bestWherePlan = candidate;
                        bestWhereBuilt = isBuilt;
                    }
                }
            }
        }

        // Check if an index-ordered Top-K window is available and superior to a lower-selectivity scan:
        if (allowOrderedWindow && hasLimit && primaryOrder is { } ord)
        {
            var canPreferWindow = bestWhereIndex is null
                || bestWherePlan.Priority < IndexPlanPriority.ExactMultiPoint
                || string.Equals( subsetTable.ColumnResolver.ResolveProperty(bestWhereIndex.Property), ord.Column, StringComparison.Ordinal);

            if (canPreferWindow)
            {
                ColumnClauseGroup? sameColGroup = null;
                if (byColumn is not null && byColumn.TryGetValue(ord.Column, out var ordClauses))
                {
                    sameColGroup = new ColumnClauseGroup(ord.Column, ordClauses);
                }

                var ordIndexes = subsetTable.GetRegisteredIndexes(ord.Column);
                for (var i = 0; i < ordIndexes.Count; i++)
                {
                    var ordIdx = ordIndexes[i];
                    if (ordIdx.TryPlanOrderedWindow(ord.Direction, customOrderComparer, sameColGroup, out var winPlan))
                    {
                        selectedIndex = ordIdx;
                        selectedTokenOrWindowPlan = winPlan;
                        isOrderedWindow = true;
                        // Determine whether the window plan already covers 100% of Where clauses:
                        var sameColCoveredAll = !hasNonColumnClause
                            && ((totalClauseCount == 0)
                                || (sameColGroup is not null
                                    && sameColGroup.Clauses.Count == totalClauseCount
                                    && winPlan is not null
                                    && IsRangePlanCoveringAll(ordIdx, sameColGroup, totalClauseCount)));
                        requiresResidualWhereFilter = !sameColCoveredAll;
                        return true;
                    }
                }
            }
        }

        if (bestWhereIndex is not null)
        {
            selectedIndex = bestWhereIndex;
            selectedTokenOrWindowPlan = bestWherePlan.LookupToken;
            isOrderedWindow = false;
            requiresResidualWhereFilter = !bestWherePlan.IsExact
                || hasNonColumnClause
                || bestWherePlan.CoveredClauseCount < totalClauseCount;
            return true;
        }

        return false;
    }

    private static bool IsRangePlanCoveringAll<TRow, TKey>(
        IRegisteredTableIndex<TRow, TKey> ordIdx,
        ColumnClauseGroup group,
        int totalClauseCount)
        where TRow : notnull
        where TKey : notnull =>
        ordIdx.TryPlanWhere(group, out var wp) && wp.IsExact && wp.CoveredClauseCount == totalClauseCount;

    private static bool IsBetterPlan(
        RegisteredIndexWherePlan candidate,
        bool candidateBuilt,
        RegisteredIndexWherePlan current,
        bool currentBuilt)
    {
        if (candidate.Priority != current.Priority)
        {
            return candidate.Priority > current.Priority;
        }

        if (candidateBuilt != currentBuilt)
        {
            return candidateBuilt;
        }

        return candidate.CoveredClauseCount > current.CoveredClauseCount;
    }

    private static void CollectColumnClauses(
        LiveWhereNode? whereNode,
        IReadOnlyList<InMemoryColumnClause>? extraClauses,
        out Dictionary<string, List<InMemoryColumnClause>>? byColumn,
        out int totalClauseCount,
        out bool hasNonColumnClause)
    {
        Dictionary<string, List<InMemoryColumnClause>>? localByColumn = null;
        var localTotalClauseCount = 0;
        var localHasNonColumnClause = false;

        void AddColumnClause(InMemoryColumnClause c)
        {
            localByColumn ??= new Dictionary<string, List<InMemoryColumnClause>>(StringComparer.Ordinal);
            if (!localByColumn.TryGetValue(c.Column, out var list))
            {
                list = [];
                localByColumn.Add(c.Column, list);
            }

            list.Add(c);
            localTotalClauseCount++;
        }

        void VisitNode(LiveWhereNode node)
        {
            switch (node)
            {
                case LiveWhereAnd andNode:
                    for (var i = 0; i < andNode.Clauses.Count; i++)
                    {
                        VisitNode(andNode.Clauses[i]);
                    }

                    break;

                case LiveWhereComparison cmp when cmp.Operator != LiveComparisonOperator.NotEqual:
                    AddColumnClause(new InMemoryColumnClause(cmp.Column, InMemoryClauseKind.Comparison, cmp.Operator, Value: cmp.Value));
                    break;

                case LiveWhereIsNull isNull:
                    AddColumnClause(new InMemoryColumnClause(isNull.Column, InMemoryClauseKind.IsNull));
                    break;

                case LiveWhereNot { Operand: LiveWhereIsNull isNotNull }:
                    AddColumnClause(new InMemoryColumnClause(isNotNull.Column, InMemoryClauseKind.IsNotNull));
                    break;

                case LiveWhereIn inNode:
                    AddColumnClause(new InMemoryColumnClause(inNode.Column, InMemoryClauseKind.In, InValues: inNode.Values));
                    break;

                case LiveWhereString strMatch:
                    AddColumnClause(new InMemoryColumnClause(
                        strMatch.Column,
                        InMemoryClauseKind.StringMatch,
                        StringOperator: strMatch.Operator,
                        Pattern: strMatch.Value,
                        StringComparison: strMatch.Comparison));
                    break;

                default:
                    localHasNonColumnClause = true;
                    localTotalClauseCount++;
                    break;
            }
        }

        if (whereNode is not null)
        {
            VisitNode(whereNode);
        }

        if (extraClauses is { Count: > 0 })
        {
            for (var i = 0; i < extraClauses.Count; i++)
            {
                AddColumnClause(extraClauses[i]);
            }
        }

        byColumn = localByColumn;
        totalClauseCount = localTotalClauseCount;
        hasNonColumnClause = localHasNonColumnClause;
    }
}
