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
            var subscription = new SingleAssignmentDisposable();
            var ended = 0;

            // This query's subscriber throwing must not reach the shared groups (it would stop them for every query):
            // the query ends instead (offered the error, though Rx has usually detached a subscriber that threw).
            void Fault(Exception error)
            {
                if (Interlocked.Exchange(ref ended, 1) == 0)
                {
                    subscription.Dispose();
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

            try
            {
                using (_scope.Enter())
                {
                    var deliveringDepth = 0;
                    var rows = FollowGroups(built.Groups!, ScopedNotifications(value.DistinctUntilChanged(), () => deliveringDepth > 0))
                        .TakeUntil(built.Completed);
                    var failures = built.Failure
                        .Where(error => error is not null)
                        .Take(1)
                        .SelectMany(error => Observable.Throw<IChangeSet<TRow, TKey>>(error!));
                    var tracked = System.Reactive.Observer.Create<IChangeSet<TRow, TKey>>(
                        onNext: changes =>
                        {
                            deliveringDepth++;
                            try
                            {
                                observer.OnNext(changes);
                            }
                            finally
                            {
                                deliveringDepth--;
                            }
                        },
                        onError: observer.OnError,
                        onCompleted: observer.OnCompleted);
                    // Subscribe failures before rows so an already-faulted index reports OnError without a partial initial snapshot.
                    subscription.Disposable = failures.Merge(rows).SubscribeSafe(new GuardedObserver<IChangeSet<TRow, TKey>>(tracked, Fault));
                }
            }
            catch
            {
                Release(built);
                throw;
            }

            return Disposable.Create(() =>
            {
                using (_scope.Enter())
                {
                    subscription.Dispose();
                    ReleaseUnderGate(built);
                }
            });
        });

    // Follows the group matching the latest value, switching between groups in a single ChangeSet (old removes + new adds)
    // so subscribers never observe an artificial empty snapshot between two non-empty groups. A null value matches nothing
    // while keeping the query open for future values. Entering _scope around Watch / Connect / Dispose enforces a single
    // global lock order (LiveScope -> DynamicData group caches).
    private IObservable<IChangeSet<TRow, TKey>> FollowGroups(
        IObservableCache<IGroup<TRow, TKey, Slot>, Slot> groups,
        IObservable<TValue?> values) =>
        Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var current = new Dictionary<TKey, TRow>();
            var watchSub = new SerialDisposable();
            var groupSub = new SerialDisposable();
            var disposed = false;

            void ReconcileToSnapshot(IObservableCache<TRow, TKey>? target)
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
                            if (!target.Lookup(key).HasValue)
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

                    foreach (var pair in target.KeyValues)
                    {
                        if (current.TryGetValue(pair.Key, out var existing))
                        {
                            if (!ReferenceEquals(existing, pair.Value))
                            {
                                current[pair.Key] = pair.Value;
                                (output ??= new ChangeSet<TRow, TKey>()).Add(
                                    new Change<TRow, TKey>(ChangeReason.Update, pair.Key, pair.Value, DynamicData.Kernel.Optional.Some(existing)));
                            }
                        }
                        else
                        {
                            current[pair.Key] = pair.Value;
                            (output ??= new ChangeSet<TRow, TKey>()).Add(
                                new Change<TRow, TKey>(ChangeReason.Add, pair.Key, pair.Value));
                        }
                    }
                }

                if (output is { Count: > 0 })
                {
                    observer.OnNext(output);
                }
            }

            void ApplyGroupChanges(IChangeSet<TRow, TKey> changes)
            {
                if (disposed)
                {
                    return;
                }

                ChangeSet<TRow, TKey>? output = null;
                foreach (var change in changes)
                {
                    switch (change.Reason)
                    {
                        case ChangeReason.Add:
                        case ChangeReason.Update:
                            if (current.TryGetValue(change.Key, out var existing))
                            {
                                current[change.Key] = change.Current;
                                (output ??= new ChangeSet<TRow, TKey>()).Add(
                                    new Change<TRow, TKey>(ChangeReason.Update, change.Key, change.Current, DynamicData.Kernel.Optional.Some(existing)));
                            }
                            else
                            {
                                current[change.Key] = change.Current;
                                (output ??= new ChangeSet<TRow, TKey>()).Add(
                                    new Change<TRow, TKey>(ChangeReason.Add, change.Key, change.Current));
                            }

                            break;

                        case ChangeReason.Remove:
                            if (current.Remove(change.Key, out var removed))
                            {
                                (output ??= new ChangeSet<TRow, TKey>()).Add(
                                    new Change<TRow, TKey>(ChangeReason.Remove, change.Key, removed));
                            }

                            break;

                        case ChangeReason.Refresh:
                            if (current.ContainsKey(change.Key))
                            {
                                current[change.Key] = change.Current;
                                (output ??= new ChangeSet<TRow, TKey>()).Add(
                                    new Change<TRow, TKey>(ChangeReason.Refresh, change.Key, change.Current));
                            }

                            break;
                    }
                }

                if (output is { Count: > 0 })
                {
                    observer.OnNext(output);
                }
            }

            void AttachGroup(IGroup<TRow, TKey, Slot> group)
            {
                if (disposed)
                {
                    return;
                }

                var skippingInitial = true;
                groupSub.Disposable = group.Cache.Connect().Subscribe(
                    changes =>
                    {
                        if (!skippingInitial)
                        {
                            ApplyGroupChanges(changes);
                        }
                    },
                    observer.OnError);
                skippingInitial = false;
                ReconcileToSnapshot(group.Cache);
            }

            void OnValue(TValue? value)
            {
                using (_scope.Enter())
                {
                    if (disposed)
                    {
                        return;
                    }

                    groupSub.Disposable = Disposable.Empty;
                    watchSub.Disposable = Disposable.Empty;
                    if (value is null)
                    {
                        ReconcileToSnapshot(target: null);
                        return;
                    }

                    var attachedSynchronously = false;
                    var subscribingWatch = true;
                    watchSub.Disposable = groups.Watch(Slot.Of(value)).Subscribe(
                        change =>
                        {
                            using (_scope.Enter())
                            {
                                if (disposed)
                                {
                                    return;
                                }

                                if (change.Reason == ChangeReason.Remove)
                                {
                                    groupSub.Disposable = Disposable.Empty;
                                    ReconcileToSnapshot(target: null);
                                }
                                else
                                {
                                    if (subscribingWatch)
                                    {
                                        attachedSynchronously = true;
                                    }

                                    AttachGroup(change.Current);
                                }
                            }
                        },
                        observer.OnError);
                    subscribingWatch = false;
                    if (!disposed && !attachedSynchronously)
                    {
                        ReconcileToSnapshot(target: null);
                    }
                }
            }

            // Do not forward values.OnCompleted: Is(constant) uses Observable.Return(constant), which completes immediately
            // while the query stays live until built.Completed fires on table/scope disposal.
            var valueSub = values.Subscribe(OnValue, observer.OnError);

            return Disposable.Create(() =>
            {
                using (_scope.Enter())
                {
                    disposed = true;
                    valueSub.Dispose();
                    groupSub.Dispose();
                    watchSub.Dispose();
                    current.Clear();
                }
            });
        });

    private IObservable<T> ScopedNotifications<T>(IObservable<T> source, Func<bool> isDelivering) =>
        Observable.Create<T>(observer =>
        {
            var disposed = 0;
            var pendingDeferred = 0;
            void Schedule(Action action)
            {
                if (_scope.IsEntered && !isDelivering() && Volatile.Read(ref pendingDeferred) == 0)
                {
                    action();
                }
                else
                {
                    Interlocked.Increment(ref pendingDeferred);
                    _scope.Defer(() =>
                    {
                        try
                        {
                            action();
                        }
                        finally
                        {
                            Interlocked.Decrement(ref pendingDeferred);
                        }
                    });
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
                    built.Groups = _connect()
                        .Do(
                            built.Track(_selector),
                            ex => OnUpstreamEnded(built, ex),
                            () => OnUpstreamEnded(built, error: null))
                        .Group(row => SlotOf(row))
                        .AsObservableCache();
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

    // Never throws into the shared grouping: a null value or a throwing selector puts the row in no group.
    private Slot SlotOf(TRow row)
    {
        try
        {
            return _selector(row) is { } value ? Slot.Of(value) : Slot.None;
        }
#pragma warning disable CA1031 // Reported to the queries by Built.Track.
        catch (Exception)
#pragma warning restore CA1031
        {
            return Slot.None;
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

    /// <summary>The groups, and the rows whose selector currently throws.</summary>
    private sealed class Built : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<TKey, Exception> _failures = [];

        public int References { get; set; }

        public bool IsTerminated { get; set; }

        public IObservableCache<IGroup<TRow, TKey, Slot>, Slot>? Groups { get; set; }

        /// <summary>The first row failure while any row's selector throws, else null. Replays the current value.</summary>
        public System.Reactive.Subjects.BehaviorSubject<Exception?> Failure { get; } = new(null);

        /// <summary>Signals when the upstream table stream completes (table/scope disposal).</summary>
        public System.Reactive.Subjects.AsyncSubject<Unit> Completed { get; } = new();

        public Action<IChangeSet<TRow, TKey>> Track(Func<TRow, TValue> selector) => changes =>
        {
            Exception? first;
            lock (_gate)
            {
                foreach (var change in changes)
                {
                    if (change.Reason == ChangeReason.Remove)
                    {
                        _failures.Remove(change.Key);
                        continue;
                    }

                    if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                    {
                        try
                        {
                            _ = selector(change.Current);
                            _failures.Remove(change.Key);
                        }
#pragma warning disable CA1031 // Reported to the queries on the index.
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            _failures[change.Key] = ex;
                        }
                    }
                }

                first = _failures.Count == 0 ? null : _failures.Values.First();
            }

            if (!IsTerminated && !ReferenceEquals(first, Failure.Value))
            {
                Failure.OnNext(first);
            }
        };

        public void Dispose()
        {
            Groups?.Dispose();
            Failure.Dispose();
            Completed.Dispose();
        }
    }
}
