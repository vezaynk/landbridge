using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using DynamicData;

namespace LiveSet;

internal interface ILiveScopedTable
{
    LiveScope Scope { get; }
}

/// <summary>
/// An equality index over one value of a row, like TanStack DB's <c>createIndex</c> (spec §7.4). Declare it once (a
/// <see langword="static readonly"/> field) and query with <c>table.Where(index.Is(value))</c>: instead of running a
/// predicate over every row for every query, the table groups its rows by the value once, and each query reads one group.
/// </summary>
/// <remarks>
/// The groups are built the first time a query on a table uses the index and dropped when its last such query
/// unsubscribes. Building costs one pass over the rows; afterwards a row change touches only the groups it leaves and
/// joins, whatever the number of live queries. Identity is the <see cref="LiveIndex{TRow, TValue}"/> instance, so share
/// one instance rather than creating one per query.
/// </remarks>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TValue">The indexed value; compared with <see cref="EqualityComparer{T}.Default"/>.</typeparam>
public sealed class LiveIndex<TRow, TValue>
    where TRow : notnull
{
    /// <summary>Declares an index on the value <paramref name="selector"/> returns. The selector must be pure.</summary>
    public LiveIndex(Func<TRow, TValue> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        Selector = selector;
    }

    /// <summary>The indexed value of a row.</summary>
    public Func<TRow, TValue> Selector { get; }

    /// <summary>
    /// The condition "the indexed value equals <paramref name="value"/>", for <c>Where</c>. A <see langword="null"/>
    /// lookup value matches nothing (spec §7.4).
    /// </summary>
    public LiveIndexMatch<TRow, TValue> Is(TValue? value) =>
        new(this, Observable.Return(value));

    /// <summary>
    /// The condition "the indexed value equals the latest <paramref name="value"/>", for <c>Where</c>. A new value switches
    /// the query to its group in one step: the old group's rows are removed and the new group's added.
    /// </summary>
    public LiveIndexMatch<TRow, TValue> Is(IObservable<TValue?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new LiveIndexMatch<TRow, TValue>(this, value);
    }
}

/// <summary>
/// An equality condition on a <see cref="LiveIndex{TRow, TValue}"/>, created by <see cref="LiveIndex{TRow, TValue}.Is(TValue)"/>
/// and passed to <c>Where</c>.
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TValue">The indexed value type.</typeparam>
public sealed class LiveIndexMatch<TRow, TValue>
    where TRow : notnull
{
    internal LiveIndexMatch(LiveIndex<TRow, TValue> index, IObservable<TValue?> value)
    {
        Index = index;
        Value = value;
    }

    /// <summary>The index the condition reads.</summary>
    public LiveIndex<TRow, TValue> Index { get; }

    /// <summary>The value to match; the latest one applies.</summary>
    public IObservable<TValue?> Value { get; }
}

/// <summary>Index-backed queries over tables (spec §7.4).</summary>
public static class LiveIndexExtensions
{
    /// <summary>The rows of <paramref name="table"/> matching <paramref name="match"/>, read from the index.</summary>
    public static LiveStream<TRow, TKey> Where<TRow, TKey, TValue>(
        this ILiveTable<TRow, TKey> table, LiveIndexMatch<TRow, TValue> match)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(match);
        return new LiveStream<TRow, TKey>(LiveIndexHost<TRow, TKey, TValue>.For(table, match.Index, table.Connect).Lookup(match.Value), [table]);
    }
}

/// <summary>
/// The groups of one index over one table, built on first use and dropped with the last query. Shared by every query
/// on the index, so nothing one row or one query does can stop it for the others: a row whose value is null or whose
/// selector throws joins no group (a throw fails the queries on the index, as a throwing <c>Where</c> predicate fails
/// its query, until the row changes or leaves), and a query whose subscriber throws ends on its own.
/// </summary>
internal sealed class LiveIndexHost<TRow, TKey, TValue>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly ConditionalWeakTable<object, Dictionary<object, object>> Hosts = new();

    private readonly LiveScope _scope;
    private readonly Func<IObservable<IChangeSet<TRow, TKey>>> _connect;
    private readonly Func<TRow, TValue> _selector;
    private Built? _built;

    private LiveIndexHost(LiveScope scope, Func<IObservable<IChangeSet<TRow, TKey>>> connect, Func<TRow, TValue> selector)
    {
        _scope = scope;
        _connect = connect;
        _selector = selector;
    }

    /// <summary>Whether the groups are currently built (for tests).</summary>
    internal bool IsBuilt
    {
        get
        {
            using (_scope.Enter())
            {
                return _built is not null;
            }
        }
    }

    public static LiveIndexHost<TRow, TKey, TValue> For(object owner, LiveIndex<TRow, TValue> index, Func<IObservable<IChangeSet<TRow, TKey>>> connect)
    {
        var hosts = Hosts.GetValue(owner, static _ => []);
        lock (hosts)
        {
            if (!hosts.TryGetValue(index, out var host))
            {
                var scope = owner is ILiveScopedTable scoped ? scoped.Scope : new LiveScope();
                host = new LiveIndexHost<TRow, TKey, TValue>(scope, connect, index.Selector);
                hosts.Add(index, host);
            }

            return (LiveIndexHost<TRow, TKey, TValue>)host;
        }
    }

    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<TValue?> value) =>
        Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var built = Acquire();
            var subscriptions = new CompositeDisposable();
            var ended = 0;

            // This query's subscriber throwing must not reach the shared groups (it would stop them for every query):
            // the query ends instead (offered the error, though Rx has usually detached a subscriber that threw).
            void Fault(Exception error)
            {
                if (Interlocked.Exchange(ref ended, 1) == 0)
                {
                    subscriptions.Dispose();
                    try
                    {
                        observer.OnError(error);
                    }
#pragma warning disable CA1031 // The subscriber threw again; it is already detached.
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
                    subscriptions.Dispose();
                    try
                    {
                        observer.OnCompleted();
                    }
#pragma warning disable CA1031 // The subscriber threw; it is already detached.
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
#pragma warning disable CA1031 // This query's subscriber throwing must not reach the shared index; end only this query.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Fault(ex);
                }
            }

            try
            {
                using (_scope.Enter())
                {
                    // Subscribe Failure first so an already-faulted index reports OnError without a partial initial snapshot.
                    subscriptions.Add(built.Failure.Subscribe(
                        error =>
                        {
                            if (error is not null)
                            {
                                Fault(error);
                            }
                        },
                        Fault));

                    if (Volatile.Read(ref ended) == 0)
                    {
                        subscriptions.Add(built.Completed.Subscribe(_ => Complete(), Fault, Complete));
                    }

                    if (Volatile.Read(ref ended) == 0)
                    {
                        subscriptions.Add(FollowGroups(built, ScopedNotifications(value.DistinctUntilChanged(), built), DeliverNext, Fault));
                    }
                }
            }
            catch
            {
                subscriptions.Dispose();
                Release(built);
                throw;
            }

            return Disposable.Create(() =>
            {
                using (_scope.Enter())
                {
                    Interlocked.Exchange(ref ended, 1);
                    subscriptions.Dispose();
                    ReleaseUnderGate(built);
                }
            });
        });

    // Follows the group matching the latest value, switching between groups and processing upstream batches in a single
    // ChangeSet (removes + adds together) so subscribers never observe an artificial empty snapshot. A null value matches
    // nothing while keeping the query open for future values. All group state and watcher dispatch run under _scope.
    private IDisposable FollowGroups(
        Built built,
        IObservable<TValue?> values,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError)
    {
        var current = new Dictionary<TKey, TRow>();
        var watchedSlot = Slot.None;
        WatcherEntry? activeWatcher = null;
        var disposed = false;

        void DetachWatcher()
        {
            if (activeWatcher is not null)
            {
                built.RemoveWatcher(watchedSlot, activeWatcher);
                activeWatcher = null;
            }

            watchedSlot = Slot.None;
        }

        void ReconcileToSnapshot(Dictionary<TKey, TRow>? target)
        {
            if (disposed)
            {
                return;
            }

            ChangeSet<TRow, TKey>? output = null;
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
            }
            else
            {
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
                        if (!ReferenceEquals(existing, row))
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

            if (output is { Count: > 0 })
            {
                onNext(output);
            }
        }

        void OnSlotBatch(IReadOnlySet<TKey> touchedKeys, HashSet<TKey>? updatedKeys, HashSet<TKey>? refreshedKeys)
        {
            if (disposed || !watchedSlot.HasValue)
            {
                return;
            }

            var target = built.GetGroupOrNull(watchedSlot);
            ChangeSet<TRow, TKey>? output = null;
            foreach (var key in touchedKeys)
            {
                var inCurrent = current.TryGetValue(key, out var existing);
                TRow? next = default;
                var inTarget = target is not null && target.TryGetValue(key, out next);
                if (inCurrent && !inTarget)
                {
                    current.Remove(key);
                    (output ??= new ChangeSet<TRow, TKey>()).Add(
                        new Change<TRow, TKey>(ChangeReason.Remove, key, existing!));
                }
                else if (!inCurrent && inTarget)
                {
                    current[key] = next!;
                    (output ??= new ChangeSet<TRow, TKey>()).Add(
                        new Change<TRow, TKey>(ChangeReason.Add, key, next!));
                }
                else if (inCurrent && inTarget)
                {
                    if (!ReferenceEquals(existing, next) || updatedKeys?.Contains(key) == true)
                    {
                        current[key] = next!;
                        (output ??= new ChangeSet<TRow, TKey>()).Add(
                            new Change<TRow, TKey>(ChangeReason.Update, key, next!, DynamicData.Kernel.Optional.Some(existing!)));
                    }
                    else if (refreshedKeys?.Contains(key) == true)
                    {
                        (output ??= new ChangeSet<TRow, TKey>()).Add(
                            new Change<TRow, TKey>(ChangeReason.Refresh, key, next!));
                    }
                }
            }

            if (output is { Count: > 0 })
            {
                onNext(output);
            }
        }

        void OnValue(TValue? value)
        {
            using (_scope.Enter())
            {
                if (disposed)
                {
                    return;
                }

                DetachWatcher();
                if (value is null)
                {
                    ReconcileToSnapshot(target: null);
                    return;
                }

                var slot = Slot.Of(value);
                watchedSlot = slot;
                activeWatcher = built.AddWatcher(slot, OnSlotBatch);
                ReconcileToSnapshot(built.GetGroupOrNull(slot));
            }
        }

        // Do not forward values.OnCompleted: Is(constant) uses Observable.Return(constant), which completes immediately
        // while the query stays live until built.Completed fires on table/scope disposal.
        var valueSub = values.Subscribe(OnValue, onError);

        return Disposable.Create(() =>
        {
            using (_scope.Enter())
            {
                disposed = true;
                valueSub.Dispose();
                DetachWatcher();
                current.Clear();
            }
        });
    }

    private IObservable<T> ScopedNotifications<T>(IObservable<T> source, Built built) =>
        Observable.Create<T>(observer =>
        {
            var disposed = 0;
            void Schedule(Action action)
            {
                built.EnqueueValueChange(action);
                if (_scope.IsEntered)
                {
                    built.DrainValueChanges();
                }
                else
                {
                    _scope.Defer(built.DrainValueChanges);
                }
            }

            var sub = source.Subscribe(
                onNext: item => Schedule(() =>
                {
                    if (Volatile.Read(ref disposed) == 0)
                    {
                        observer.OnNext(item);
                    }
                }),
                onError: error => Schedule(() =>
                {
                    if (Volatile.Read(ref disposed) == 0)
                    {
                        observer.OnError(error);
                    }
                }),
                onCompleted: () => Schedule(() =>
                {
                    if (Volatile.Read(ref disposed) == 0)
                    {
                        observer.OnCompleted();
                    }
                }));

            return Disposable.Create(() =>
            {
                Volatile.Write(ref disposed, 1);
                sub.Dispose();
            });
        });

    private Built Acquire()
    {
        using (_scope.Enter())
        {
            if (_built is null || _built.IsTerminated)
            {
                var built = new Built();
                _built = built;
                built.References = 1;
                try
                {
                    built.Upstream = _connect().Subscribe(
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

    private void OnBatch(Built built, IChangeSet<TRow, TKey> changes)
    {
        using (_scope.Enter())
        {
            if (built.IsTerminated)
            {
                return;
            }

            built.Apply(changes, _selector);
        }
    }

    private void OnUpstreamEnded(Built built, Exception? error)
    {
        using (_scope.Enter())
        {
            if (built.IsTerminated)
            {
                return;
            }

            built.IsTerminated = true;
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

    private void Release(Built built)
    {
        using (_scope.Enter())
        {
            ReleaseUnderGate(built);
        }
    }

    private void ReleaseUnderGate(Built built)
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

    /// <summary>
    /// A group key: an indexed value, or <see cref="None"/> (no value, or a selector that threw), which no lookup can
    /// produce and so no lookup matches.
    /// </summary>
    private readonly record struct Slot(bool HasValue, TValue? Value)
    {
        public static Slot None => default;

        public static Slot Of(TValue value) => new(true, value);
    }

    private sealed class WatcherEntry(Action<IReadOnlySet<TKey>, HashSet<TKey>?, HashSet<TKey>?> callback)
    {
        public bool Active { get; set; } = true;

        public Action<IReadOnlySet<TKey>, HashSet<TKey>?, HashSet<TKey>?> Callback { get; } = callback;
    }

    /// <summary>The groups, watchers, and the rows whose selector currently throws.</summary>
    private sealed class Built : IDisposable
    {
        private readonly Dictionary<TKey, (Slot Slot, TRow Row)> _rows = [];
        private readonly Dictionary<Slot, Dictionary<TKey, TRow>> _groups = [];
        private readonly Dictionary<Slot, List<WatcherEntry>> _watchers = [];
        private readonly Dictionary<TKey, Exception> _failures = [];
        private readonly ConcurrentQueue<Action> _pendingValueChanges = new();

        public int References { get; set; }

        public bool IsTerminated { get; set; }

        public IDisposable? Upstream { get; set; }

        /// <summary>The first row failure while any row's selector throws, else null. Replays the current value.</summary>
        public System.Reactive.Subjects.BehaviorSubject<Exception?> Failure { get; } = new(null);

        /// <summary>Signals when the upstream table stream completes (table/scope disposal).</summary>
        public System.Reactive.Subjects.AsyncSubject<Unit> Completed { get; } = new();

        public Dictionary<TKey, TRow>? GetGroupOrNull(Slot slot) =>
            _groups.TryGetValue(slot, out var group) ? group : null;

        public WatcherEntry AddWatcher(Slot slot, Action<IReadOnlySet<TKey>, HashSet<TKey>?, HashSet<TKey>?> callback)
        {
            var entry = new WatcherEntry(callback);
            if (!_watchers.TryGetValue(slot, out var list))
            {
                list = [];
                _watchers.Add(slot, list);
            }

            list.Add(entry);
            return entry;
        }

        public void RemoveWatcher(Slot slot, WatcherEntry entry)
        {
            entry.Active = false;
            if (slot.HasValue && _watchers.TryGetValue(slot, out var list) && list.Remove(entry) && list.Count == 0)
            {
                _watchers.Remove(slot);
            }
        }

        public void EnqueueValueChange(Action work) => _pendingValueChanges.Enqueue(work);

        public void DrainValueChanges()
        {
            while (_pendingValueChanges.TryDequeue(out var work))
            {
                work();
            }
        }

        public void Apply(IChangeSet<TRow, TKey> changes, Func<TRow, TValue> selector)
        {
            DrainValueChanges();

            Dictionary<Slot, (HashSet<TKey> Touched, HashSet<TKey>? Updated, HashSet<TKey>? Refreshed)>? affected = null;

            void MarkTouched(Slot slot, TKey key, bool updated = false, bool refreshed = false)
            {
                if (!slot.HasValue || !_watchers.ContainsKey(slot))
                {
                    return;
                }

                affected ??= [];
                if (!affected.TryGetValue(slot, out var delta))
                {
                    delta = ([], null, null);
                }

                delta.Touched.Add(key);
                if (updated)
                {
                    (delta.Updated ??= []).Add(key);
                }

                if (refreshed)
                {
                    (delta.Refreshed ??= []).Add(key);
                }

                affected[slot] = delta;
            }

            void RemoveFromGroup(Slot slot, TKey key)
            {
                if (slot.HasValue && _groups.TryGetValue(slot, out var group) && group.Remove(key) && group.Count == 0)
                {
                    _groups.Remove(slot);
                }
            }

            void SetInGroup(Slot slot, TKey key, TRow row)
            {
                if (!slot.HasValue)
                {
                    return;
                }

                if (!_groups.TryGetValue(slot, out var group))
                {
                    group = [];
                    _groups.Add(slot, group);
                }

                group[key] = row;
            }

            foreach (var change in changes)
            {
                if (change.Reason == ChangeReason.Remove)
                {
                    _failures.Remove(change.Key);
                    if (_rows.Remove(change.Key, out var prev) && prev.Slot.HasValue)
                    {
                        RemoveFromGroup(prev.Slot, change.Key);
                        MarkTouched(prev.Slot, change.Key);
                    }

                    continue;
                }

                if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                {
                    Slot nextSlot;
                    try
                    {
                        nextSlot = selector(change.Current) is { } v ? Slot.Of(v) : Slot.None;
                        _failures.Remove(change.Key);
                    }
#pragma warning disable CA1031 // Reported to the queries on the index.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        nextSlot = Slot.None;
                        _failures[change.Key] = ex;
                    }

                    if (_rows.TryGetValue(change.Key, out var prev))
                    {
                        if (prev.Slot.Equals(nextSlot))
                        {
                            _rows[change.Key] = (nextSlot, change.Current);
                            SetInGroup(nextSlot, change.Key, change.Current);
                            MarkTouched(
                                nextSlot,
                                change.Key,
                                updated: change.Reason is ChangeReason.Update or ChangeReason.Add,
                                refreshed: change.Reason == ChangeReason.Refresh);
                        }
                        else
                        {
                            RemoveFromGroup(prev.Slot, change.Key);
                            MarkTouched(prev.Slot, change.Key);
                            _rows[change.Key] = (nextSlot, change.Current);
                            SetInGroup(nextSlot, change.Key, change.Current);
                            MarkTouched(nextSlot, change.Key);
                        }
                    }
                    else
                    {
                        _rows[change.Key] = (nextSlot, change.Current);
                        SetInGroup(nextSlot, change.Key, change.Current);
                        MarkTouched(nextSlot, change.Key);
                    }
                }
            }

            var first = _failures.Count == 0 ? null : _failures.Values.First();
            if (!IsTerminated && !ReferenceEquals(first, Failure.Value))
            {
                Failure.OnNext(first);
            }

            if (IsTerminated || affected is null)
            {
                return;
            }

            var deliveries = new List<(WatcherEntry[] Watchers, HashSet<TKey> Touched, HashSet<TKey>? Updated, HashSet<TKey>? Refreshed)>(affected.Count);
            foreach (var (slot, delta) in affected)
            {
                if (_watchers.TryGetValue(slot, out var list) && list.Count > 0)
                {
                    deliveries.Add((list.ToArray(), delta.Touched, delta.Updated, delta.Refreshed));
                }
            }

            foreach (var (watchers, touched, updated, refreshed) in deliveries)
            {
                foreach (var entry in watchers)
                {
                    if (IsTerminated)
                    {
                        return;
                    }

                    DrainValueChanges();
                    if (entry.Active)
                    {
                        entry.Callback(touched, updated, refreshed);
                    }
                }
            }
        }

        public void Dispose()
        {
            Upstream?.Dispose();
            _pendingValueChanges.Clear();
            _watchers.Clear();
            _groups.Clear();
            _rows.Clear();
            _failures.Clear();
            Failure.Dispose();
            Completed.Dispose();
        }
    }
}
