using System.Linq.Expressions;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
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
    /// <summary>
    /// Declares an in-memory index on the value <paramref name="selector"/> returns. The selector must be pure.
    /// For <see cref="LiveSyncMode.OnDemand"/> subset pushdown, create the index with
    /// <see cref="LiveIndex.By{TRow, TValue}(Expression{Func{TRow, TValue}})"/> instead.
    /// </summary>
    public LiveIndex(Func<TRow, TValue> selector)
        : this(selector, expression: null)
    {
    }

    private LiveIndex(Func<TRow, TValue> selector, Expression<Func<TRow, TValue>>? expression)
    {
        ArgumentNullException.ThrowIfNull(selector);
        Selector = selector;
        Expression = expression;
    }

    internal static LiveIndex<TRow, TValue> FromExpression(Expression<Func<TRow, TValue>> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return new LiveIndex<TRow, TValue>(expression.Compile(), expression);
    }

    /// <summary>The indexed value of a row.</summary>
    public Func<TRow, TValue> Selector { get; }

    /// <summary>
    /// The member-access expression when created via <see cref="LiveIndex.By{TRow, TValue}(Expression{Func{TRow, TValue}})"/>,
    /// enabling equality subset pushdown on <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/> tables,
    /// or <see langword="null"/> for a delegate-only index.
    /// </summary>
    public Expression<Func<TRow, TValue>>? Expression { get; }

    // The same index over TValue?, for lookups with a nullable value: made once, so queries share its groups.
    private object? _nullable;

    internal LiveIndex<TRow, TNullable> AsNullable<TNullable>(Func<LiveIndex<TRow, TNullable>> create) =>
        (LiveIndex<TRow, TNullable>)(Volatile.Read(ref _nullable) ?? Interlocked.CompareExchange(ref _nullable, create(), null) ?? _nullable);

    /// <summary>
    /// The condition "the indexed value equals <paramref name="value"/>", for <c>Where</c>. A <see langword="null"/>
    /// lookup value matches nothing (spec §7.4).
    /// </summary>
    public LiveIndexMatch<TRow, TValue> Is(TValue? value) =>
        new(this, Observable.Return(value));

    /// <summary>
    /// The condition "the indexed value equals the latest <paramref name="value"/>", for <c>Where</c>. A new value switches
    /// the query to its group in one step: the old group's rows are removed and the new group's added. On an on-demand
    /// table that step happens when the new group has loaded; until then the query keeps the old group's rows.
    /// </summary>
    public LiveIndexMatch<TRow, TValue> Is(IObservable<TValue?> value)
    {
        if (value is null)
        {
            // Is(null) on an index over a non-nullable value type binds here.
            throw new ArgumentNullException(nameof(value), "Pass a value or an observable of values. To match no rows, pass a typed null, such as (Guid?)null.");
        }

        return new LiveIndexMatch<TRow, TValue>(this, value);
    }
}

/// <summary>Factory entry points for expression-backed <see cref="LiveIndex{TRow, TValue}"/> instances.</summary>
public static class LiveIndex
{
    /// <summary>
    /// Declares an expression-backed equality index on <paramref name="selector"/>, enabling both $O(1)$ in-memory bucket
    /// lookups and automatic equality <see cref="LiveSubset"/> pushdown on <see cref="LiveSyncMode.OnDemand"/> and
    /// <see cref="LiveSyncMode.Progressive"/> tables.
    /// </summary>
    public static LiveIndex<TRow, TValue> By<TRow, TValue>(Expression<Func<TRow, TValue>> selector)
        where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(selector);
        return LiveIndex<TRow, TValue>.FromExpression(selector);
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
    /// <summary>
    /// The condition "the indexed value equals <paramref name="value"/>" for an index over a non-nullable value, such as
    /// a selection that may be empty: <see langword="null"/> matches nothing.
    /// </summary>
    public static LiveIndexMatch<TRow, TValue?> Is<TRow, TValue>(this LiveIndex<TRow, TValue> index, TValue? value)
        where TRow : notnull
        where TValue : struct =>
        Nullable(index).Is(value);

    /// <summary>
    /// The condition "the indexed value equals the latest <paramref name="value"/>" for an index over a non-nullable
    /// value: while it is <see langword="null"/>, nothing matches.
    /// </summary>
    public static LiveIndexMatch<TRow, TValue?> Is<TRow, TValue>(this LiveIndex<TRow, TValue> index, IObservable<TValue?> value)
        where TRow : notnull
        where TValue : struct =>
        Nullable(index).Is(value);

    private static LiveIndex<TRow, TValue?> Nullable<TRow, TValue>(LiveIndex<TRow, TValue> index)
        where TRow : notnull
        where TValue : struct
    {
        ArgumentNullException.ThrowIfNull(index);
        return index.AsNullable(() => index.Expression is { } selector
            ? LiveIndex<TRow, TValue?>.FromExpression(
                Expression.Lambda<Func<TRow, TValue?>>(Expression.Convert(selector.Body, typeof(TValue?)), selector.Parameters))
            : new LiveIndex<TRow, TValue?>(row => index.Selector(row)));
    }

    /// <summary>
    /// The rows of <paramref name="table"/> matching <paramref name="match"/>, read from the index. On
    /// <see cref="LiveSyncMode.OnDemand"/> tables, requires an expression-backed index created with
    /// <see cref="LiveIndex.By{TRow, TValue}(Expression{Func{TRow, TValue}})"/> so equality subsets can be pushed down;
    /// throws <see cref="InvalidOperationException"/> if a delegate-only <see cref="LiveIndex{TRow, TValue}"/> is used on
    /// an <see cref="LiveSyncMode.OnDemand"/> table.
    /// </summary>
    public static LiveIndexQuery<TRow, TKey> Where<TRow, TKey, TValue>(
        this ILiveTable<TRow, TKey> table, LiveIndexMatch<TRow, TValue> match)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(match);
        var rowComparer = (table as ILiveSubsetTable<TRow, TKey>)?.RowComparer ?? EqualityComparer<TRow>.Default;
        if (table is ILiveSubsetTable<TRow, TKey> subsetTable && subsetTable.SyncMode != LiveSyncMode.Eager)
        {
            if (match.Index.Expression is not { } selectorExpr)
            {
                if (subsetTable.SyncMode == LiveSyncMode.OnDemand)
                {
                    throw new InvalidOperationException(
                        $"A delegate-based LiveIndex<{typeof(TRow).Name}, {typeof(TValue).Name}> operates only on in-memory rows and cannot load subsets on an OnDemand table. Declare the index with LiveIndex.By(row => row.Property) or query with table.Where(row => ...) so equality subsets can be pushed down.");
                }

                return new LiveIndexQuery<TRow, TKey>(
                    LiveIndexHost<TRow, TKey, TValue>.For(table, match.Index, table.Connect).Lookup(match.Value),
                    [table],
                    rowComparer);
            }

            LiveSubsetTranslator.ValidateIndexSelector(selectorExpr, subsetTable.ColumnResolver, subsetTable.SubsetOptions);
            var loaded = BuildSubsetIndexedStream(table, subsetTable, match, selectorExpr);
            return new LiveIndexQuery<TRow, TKey>(loaded.Changes, loaded.Sources, rowComparer);
        }

        return new LiveIndexQuery<TRow, TKey>(
            LiveIndexHost<TRow, TKey, TValue>.For(table, match.Index, table.Connect).Lookup(match.Value), [table], rowComparer);
    }

    private readonly record struct IndexSubsetLease<TValue>(IDisposable? Handle, LiveSubset? Subset, TValue? LookupValue);

    private abstract record IndexLeasePhase<TValue>
    {
        public sealed record Unbound : IndexLeasePhase<TValue>;

        public sealed record InitialLoading(IndexSubsetLease<TValue> Pending) : IndexLeasePhase<TValue>;

        public sealed record Active(IndexSubsetLease<TValue> Current, IndexSubsetLease<TValue>? Revalidating = null) : IndexLeasePhase<TValue>;

        public sealed record Stopped : IndexLeasePhase<TValue>;
    }

    private static LiveStream<TRow, TKey> BuildSubsetIndexedStream<TRow, TKey, TValue>(
        ILiveTable<TRow, TKey> table,
        ILiveSubsetTable<TRow, TKey> subsetTable,
        LiveIndexMatch<TRow, TValue> match,
        Expression<Func<TRow, TValue>> selectorExpr)
        where TRow : notnull
        where TKey : notnull
    {
        var queryStatus = new LiveTableQuery<TRow, TKey>.SubsetQueryStatus(subsetTable);
        var host = LiveIndexHost<TRow, TKey, TValue>.For(table, match.Index, table.Connect);

        var changes = Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            queryStatus.OnSubscriptionAdded();
            var hold = subsetTable.HoldTable();
            var scope = subsetTable.Scope;
            IndexLeasePhase<TValue> phase = new IndexLeasePhase<TValue>.Unbound();
            var effectiveValues = new ReplaySubject<TValue?>(1);
            var indexSub = host.Lookup(effectiveValues).Subscribe(observer);
            var reportedSelectorWarning = subsetTable.SubsetOptions.Strict || subsetTable.SubsetOptions.OnUntranslated is not null;

            void OnValueEmitted(TValue? nextValue)
            {
                IDisposable? toDispose = null;
                var publishValue = false;
                TValue? valueToPublish = default;
                var markLoaded = false;

                try
                {
                    if (nextValue is null)
                    {
                        using (scope.Enter())
                        {
                            switch (phase)
                            {
                                case IndexLeasePhase<TValue>.Stopped:
                                    return;
                                case IndexLeasePhase<TValue>.Unbound:
                                    phase = new IndexLeasePhase<TValue>.Active(new IndexSubsetLease<TValue>(null, null, default));
                                    break;
                                case IndexLeasePhase<TValue>.InitialLoading init:
                                    toDispose = init.Pending.Handle;
                                    phase = new IndexLeasePhase<TValue>.Active(new IndexSubsetLease<TValue>(null, null, default));
                                    break;
                                case IndexLeasePhase<TValue>.Active active:
                                    toDispose = CombineDisposables(active.Current.Handle, active.Revalidating?.Handle);
                                    phase = new IndexLeasePhase<TValue>.Active(new IndexSubsetLease<TValue>(null, null, default));
                                    break;
                            }

                            publishValue = true;
                            valueToPublish = default;
                            markLoaded = true;
                        }
                    }
                    else
                    {
                        var targetSubset = LiveSubsetTranslator.BuildIndexSubset(
                            selectorExpr,
                            nextValue,
                            subsetTable.ColumnResolver,
                            subsetTable.SubsetOptions,
                            reportUntranslated: !reportedSelectorWarning);
                        reportedSelectorWarning = true;

                        using (scope.Enter())
                        {
                            if (phase is IndexLeasePhase<TValue>.Stopped)
                            {
                                return;
                            }

                            if (phase is IndexLeasePhase<TValue>.Active activeExisting
                                && Equals(activeExisting.Current.Subset, targetSubset))
                            {
                                toDispose = activeExisting.Revalidating?.Handle;
                                phase = new IndexLeasePhase<TValue>.Active(activeExisting.Current with { LookupValue = nextValue });
                                publishValue = !EqualityComparer<TValue?>.Default.Equals(activeExisting.Current.LookupValue, nextValue);
                                valueToPublish = nextValue;
                            }
                            else
                            {
                                AcquireAndTransitionUnderScope(targetSubset, nextValue, ref toDispose, ref publishValue, ref valueToPublish, ref markLoaded);
                            }
                        }
                    }
                }
#pragma warning disable CA1031
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    toDispose?.Dispose();
                    queryStatus.SetLocalError(ex);
                    observer.OnError(ex);
                    return;
                }

                toDispose?.Dispose();
                if (publishValue)
                {
                    effectiveValues.OnNext(valueToPublish);
                }

                if (markLoaded)
                {
                    queryStatus.MarkLoaded();
                }
            }

            void AcquireAndTransitionUnderScope(
                LiveSubset targetSubset,
                TValue? nextValue,
                ref IDisposable? toDispose,
                ref bool publishValue,
                ref TValue? valueToPublish,
                ref bool markLoaded)
            {
                // Already inside scope.Enter(): any cross-thread async onLoaded waits until this section exits
                // (after slotBox.Handle is assigned), while synchronous alreadyLoaded is handled directly below.
                var slotBox = new LeaseCallbackBox();
                var leaseHandle = subsetTable.AcquireSubsetUnderGate(
                    targetSubset,
                    onLoaded: () => OnSubsetLoaded(slotBox),
                    onError: queryStatus.SetLocalError,
                    out var alreadyLoaded);

                var candidate = new IndexSubsetLease<TValue>(leaseHandle, targetSubset, nextValue);
                slotBox.Handle = leaseHandle;

                if (alreadyLoaded)
                {
                    switch (phase)
                    {
                        case IndexLeasePhase<TValue>.InitialLoading init:
                            toDispose = init.Pending.Handle;
                            break;
                        case IndexLeasePhase<TValue>.Active active:
                            toDispose = CombineDisposables(active.Current.Handle, active.Revalidating?.Handle);
                            break;
                    }

                    phase = new IndexLeasePhase<TValue>.Active(candidate);
                    publishValue = true;
                    valueToPublish = nextValue;
                    markLoaded = true;
                    return;
                }

                switch (phase)
                {
                    case IndexLeasePhase<TValue>.Unbound:
                        phase = new IndexLeasePhase<TValue>.InitialLoading(candidate);
                        publishValue = true;
                        valueToPublish = nextValue;
                        break;
                    case IndexLeasePhase<TValue>.InitialLoading init:
                        toDispose = init.Pending.Handle;
                        phase = new IndexLeasePhase<TValue>.InitialLoading(candidate);
                        publishValue = true;
                        valueToPublish = nextValue;
                        break;
                    case IndexLeasePhase<TValue>.Active active:
                        // Stale-while-revalidate: keep displaying active.Current until candidate finishes loading.
                        toDispose = active.Revalidating?.Handle;
                        phase = active with { Revalidating = candidate };
                        break;
                }
            }

            void OnSubsetLoaded(LeaseCallbackBox box)
            {
                IDisposable? toDispose = null;
                var publishValue = false;
                TValue? valueToPublish = default;
                var markLoaded = false;

                using (scope.Enter())
                {
                    var handle = box.Handle;
                    if (handle is null)
                    {
                        return;
                    }

                    switch (phase)
                    {
                        case IndexLeasePhase<TValue>.InitialLoading init when ReferenceEquals(init.Pending.Handle, handle):
                            phase = new IndexLeasePhase<TValue>.Active(init.Pending);
                            markLoaded = true;
                            break;
                        case IndexLeasePhase<TValue>.Active { Revalidating: { } rev } active when ReferenceEquals(rev.Handle, handle):
                            toDispose = active.Current.Handle;
                            phase = new IndexLeasePhase<TValue>.Active(rev);
                            publishValue = true;
                            valueToPublish = rev.LookupValue;
                            markLoaded = true;
                            break;
                    }
                }

                toDispose?.Dispose();
                if (publishValue)
                {
                    effectiveValues.OnNext(valueToPublish);
                }

                if (markLoaded)
                {
                    queryStatus.MarkLoaded();
                }
            }

            var valueSub = match.Value.Subscribe(
                OnValueEmitted,
                ex =>
                {
                    queryStatus.SetLocalError(ex);
                    observer.OnError(ex);
                });

            return Disposable.Create(() =>
            {
                IDisposable? leasesToRelease = null;
                using (scope.Enter())
                {
                    switch (phase)
                    {
                        case IndexLeasePhase<TValue>.InitialLoading init:
                            leasesToRelease = init.Pending.Handle;
                            break;
                        case IndexLeasePhase<TValue>.Active active:
                            leasesToRelease = CombineDisposables(active.Current.Handle, active.Revalidating?.Handle);
                            break;
                    }

                    phase = new IndexLeasePhase<TValue>.Stopped();
                }

                valueSub.Dispose();
                indexSub.Dispose();
                effectiveValues.Dispose();
                leasesToRelease?.Dispose();
                hold.Dispose();
                queryStatus.OnSubscriptionRemoved();
            });
        });

        return new LiveStream<TRow, TKey>(changes, [queryStatus]);
    }

    private sealed class LeaseCallbackBox
    {
        public IDisposable? Handle { get; set; }
    }

    private static IDisposable? CombineDisposables(IDisposable? first, IDisposable? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        return Disposable.Create(() =>
        {
            first.Dispose();
            second.Dispose();
        });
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
        LookupSlots(value.Select(static v => v is not null ? Slot.Of(v) : Slot.None));

    internal IObservable<IChangeSet<TRow, TKey>> LookupQueries(IObservable<SlotQuery> queries) =>
        Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var built = Acquire();
            IDisposable? subscription = null;
            var ended = 0;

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
                subscription = FollowSlotQueries(built, queries, DeliverNext, Fault, Complete);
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

    internal IObservable<IChangeSet<TRow, TKey>> LookupSlots(IObservable<Slot> slots) =>
        Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var built = Acquire();
            IDisposable? subscription = null;
            var ended = 0;

            // This query's subscriber throwing must not reach the shared groups (it would stop them for every query):
            // the query ends instead (offered the error, though Rx has usually detached a subscriber that threw).
            void Fault(Exception error)
            {
                if (Interlocked.Exchange(ref ended, 1) == 0)
                {
                    subscription?.Dispose();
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
                    subscription?.Dispose();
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
                subscription = FollowGroups(built, slots, DeliverNext, Fault, Complete);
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

    // Follows the group matching the latest value, switching between groups and processing upstream batches in a single
    // ChangeSet (removes + adds together) so subscribers never observe an artificial empty snapshot. Value switches run on
    // the setter's stack without taking _scope (avoiding AB-BA deadlocks with scope-held code), and all Next/Error/Completed
    // notifications are serialized and drained outside locks so downstream callbacks may freely call Lookup or mutate ReactiveVars.
    private static IDisposable FollowGroups(
        Built built,
        IObservable<Slot> slots,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var valueComparer = EqualityComparer<TValue>.Default;
        var current = new Dictionary<TKey, TRow>();
        var queue = new Queue<(ChangeSet<TRow, TKey>? Changes, Exception? Error, bool Completed)>();
        var watchedSlot = Slot.None;
        var hasSeenValue = false;
        WatcherEntry? activeWatcher = null;
        var delivering = false;
        var deliveringThreadId = 0;
        var disposed = false;
        var subscriptions = new CompositeDisposable();

        void ReconcileToSnapshotUnderGate(Dictionary<TKey, TRow>? target)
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
                queue.Enqueue((output, null, false));
            }
        }

        void Drain()
        {
            var currentThread = Environment.CurrentManagedThreadId;
            var isRootDrain = false;
            lock (queryGate)
            {
                if (disposed || queue.Count == 0)
                {
                    return;
                }

                if (delivering)
                {
                    if (deliveringThreadId != currentThread)
                    {
                        // Rx IObserver<T> contract (§4.2/§6.7): OnNext calls on one observer must never overlap across
                        // threads (overlapping OnNext would race on downstream Dictionaries / DynamicData caches and could
                        // apply a Remove before an in-flight Add, leaving ghost rows). Unlike DynamicData.Filter — which
                        // holds its lock across OnNext and therefore deadlocks if Where's own OnNext blocks waiting on a
                        // cross-thread ReactiveVar setter — returning here lets the setter return deadlock-free while the
                        // active OnNext thread drains the queued group switch immediately upon finishing its current frame.
                        return;
                    }
                }
                else
                {
                    delivering = true;
                    deliveringThreadId = currentThread;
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
                        if (disposed || queue.Count == 0)
                        {
                            if (isRootDrain)
                            {
                                delivering = false;
                                deliveringThreadId = 0;
                                isRootDrain = false;
                            }

                            return;
                        }

                        item = queue.Dequeue();
                        if (item.Error is not null || item.Completed)
                        {
                            terminal = true;
                            disposed = true;
                            queue.Clear();
                            built.DetachWatcher(watchedSlot, activeWatcher);
                            activeWatcher = null;
                            watchedSlot = Slot.None;
                            current.Clear();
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
                        delivering = false;
                        deliveringThreadId = 0;
                    }
                }
            }
        }

        void OnSlotBatch(
            WatcherEntry watcher,
            long batchVersion,
            Dictionary<TKey, TRow>? target,
            IReadOnlySet<TKey> touchedKeys,
            HashSet<TKey>? updatedKeys,
            HashSet<TKey>? refreshedKeys)
        {
            lock (queryGate)
            {
                if (disposed || !watchedSlot.HasGroup || !ReferenceEquals(watcher, activeWatcher) || batchVersion <= watcher.AttachedAtVersion)
                {
                    return;
                }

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

                if (output is not { Count: > 0 })
                {
                    return;
                }

                queue.Enqueue((output, null, false));
            }

            Drain();
        }

        void OnSlot(Slot nextSlot)
        {
            lock (queryGate)
            {
                if (disposed)
                {
                    return;
                }

                if (hasSeenValue &&
                    watchedSlot.Kind == nextSlot.Kind &&
                    (nextSlot.Kind != SlotKind.Value || valueComparer.Equals(watchedSlot.Value!, nextSlot.Value!)))
                {
                    return;
                }

                hasSeenValue = true;
                var snapshot = built.SwitchWatcherAndSnapshot(
                    watchedSlot,
                    activeWatcher,
                    nextSlot,
                    OnSlotBatch,
                    out var nextWatcher);
                watchedSlot = nextSlot;
                activeWatcher = nextWatcher;
                ReconcileToSnapshotUnderGate(snapshot);
            }

            Drain();
        }

        void EnqueueError(Exception error)
        {
            lock (queryGate)
            {
                if (disposed)
                {
                    return;
                }

                queue.Enqueue((null, error, false));
            }

            Drain();
        }

        void EnqueueCompleted()
        {
            lock (queryGate)
            {
                if (disposed)
                {
                    return;
                }

                queue.Enqueue((null, null, true));
            }

            Drain();
        }

        // Subscribe Failure first so an already-faulted index reports OnError without a partial initial snapshot.
        subscriptions.Add(built.Failure.Subscribe(
            error =>
            {
                if (error is not null)
                {
                    EnqueueError(error);
                }
            },
            EnqueueError));

        bool skipValues;
        lock (queryGate)
        {
            skipValues = disposed;
        }

        if (!skipValues)
        {
            subscriptions.Add(built.Completed.Subscribe(_ => EnqueueCompleted(), EnqueueError, EnqueueCompleted));
        }

        lock (queryGate)
        {
            skipValues = disposed;
        }

        if (!skipValues)
        {
            // Do not forward slots.OnCompleted: Is(constant) uses Observable.Return(constant), which completes immediately
            // while the query stays live until built.Completed fires on table/scope disposal.
            subscriptions.Add(slots.Subscribe(OnSlot, EnqueueError));
        }

        return Disposable.Create(() =>
        {
            lock (queryGate)
            {
                disposed = true;
                queue.Clear();
                built.DetachWatcher(watchedSlot, activeWatcher);
                activeWatcher = null;
                watchedSlot = Slot.None;
                current.Clear();
            }

            subscriptions.Dispose();
        });
    }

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

    internal enum SlotKind : byte
    {
        None = 0,
        Null = 1,
        Value = 2,
    }

    /// <summary>
    /// A group key: an indexed non-null <see cref="SlotKind.Value"/>, <see cref="SlotKind.Null"/> (when the selector
    /// returned <see langword="null"/>, matchable by <c>Where(r =&gt; r.Prop == null)</c> while ignored by <c>index.Is(null)</c>),
    /// or <see cref="None"/> (a selector that threw, or an explicit <c>index.Is(null)</c> lookup, which matches no group).
    /// </summary>
    internal readonly record struct Slot(SlotKind Kind, TValue? Value)
    {
        public static Slot None => default;

        public static Slot Null => new(SlotKind.Null, default);

        public static Slot Of(TValue value) => new(SlotKind.Value, value);

        public bool HasGroup => Kind != SlotKind.None;
    }

    internal readonly record struct SlotQuery(Slot[] Slots)
    {
        public static SlotQuery Empty { get; } = new([]);

        public static SlotQuery OfSingle(Slot slot) => slot.HasGroup ? new([slot]) : Empty;

        public bool EquivalentTo(SlotQuery other)
        {
            var a = Slots;
            var b = other.Slots;
            if (ReferenceEquals(a, b))
            {
                return true;
            }

            if (a is null || b is null || a.Length != b.Length)
            {
                return false;
            }

            for (var i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static IDisposable FollowSlotQueries(
        Built built,
        IObservable<SlotQuery> queries,
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted)
    {
        var queryGate = new Lock();
        var current = new Dictionary<TKey, TRow>();
        var subscriptions = new CompositeDisposable();
        var hasQuery = false;
        var activeQuery = SlotQuery.Empty;
        MultiWatcherEntry? activeWatcher = null;

        var delivery = new LiveIndexDeliveryQueue<TRow, TKey>(
            queryGate,
            () =>
            {
                built.DetachMultiWatcher(activeWatcher);
                activeWatcher = null;
                hasQuery = false;
                activeQuery = SlotQuery.Empty;
                current.Clear();
            },
            subscriptions,
            onNext,
            onError,
            onCompleted);

        void OnDelta(MultiWatcherEntry watcher, long batchVersion, List<LiveIndexRowDelta<TRow, TKey>> deltas)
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

        void OnQuery(SlotQuery nextQuery)
        {
            lock (queryGate)
            {
                if (delivery.IsDisposed)
                {
                    return;
                }

                if (hasQuery && activeQuery.EquivalentTo(nextQuery))
                {
                    return;
                }

                var snapshot = built.SwitchMultiWatcherAndSnapshot(activeWatcher, nextQuery.Slots, OnDelta, out var nextWatcher);
                hasQuery = true;
                activeQuery = nextQuery;
                activeWatcher = nextWatcher;

                ChangeSet<TRow, TKey>? output = null;
                if (snapshot is null || snapshot.Count == 0)
                {
                    if (current.Count > 0)
                    {
                        output = new ChangeSet<TRow, TKey>(current.Count);
                        foreach (var (k, prev) in current)
                        {
                            output.Add(new Change<TRow, TKey>(ChangeReason.Remove, k, prev));
                        }

                        current.Clear();
                    }
                }
                else
                {
                    if (current.Count > 0)
                    {
                        List<TKey>? removed = null;
                        foreach (var k in current.Keys)
                        {
                            if (!snapshot.ContainsKey(k))
                            {
                                (removed ??= []).Add(k);
                            }
                        }

                        if (removed is not null)
                        {
                            output ??= new ChangeSet<TRow, TKey>();
                            foreach (var k in removed)
                            {
                                if (current.Remove(k, out var prev))
                                {
                                    output.Add(new Change<TRow, TKey>(ChangeReason.Remove, k, prev));
                                }
                            }
                        }
                    }

                    foreach (var (k, row) in snapshot)
                    {
                        if (current.TryGetValue(k, out var existing))
                        {
                            if (!ReferenceEquals(existing, row))
                            {
                                current[k] = row;
                                (output ??= new ChangeSet<TRow, TKey>()).Add(
                                    new Change<TRow, TKey>(ChangeReason.Update, k, row, DynamicData.Kernel.Optional.Some(existing)));
                            }
                        }
                        else
                        {
                            current[k] = row;
                            (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Add, k, row));
                        }
                    }
                }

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

    private sealed class MultiWatcherEntry(
        long attachedAtVersion,
        HashSet<Slot> slots,
        Action<MultiWatcherEntry, long, List<LiveIndexRowDelta<TRow, TKey>>> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public HashSet<Slot> Slots { get; } = slots;

        public Action<MultiWatcherEntry, long, List<LiveIndexRowDelta<TRow, TKey>>> Callback { get; } = callback;

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    private sealed class WatcherEntry(
        long attachedAtVersion,
        Action<WatcherEntry, long, Dictionary<TKey, TRow>?, IReadOnlySet<TKey>, HashSet<TKey>?, HashSet<TKey>?> callback)
    {
        private bool _active = true;

        public bool IsActive => Volatile.Read(ref _active);

        public long AttachedAtVersion { get; } = attachedAtVersion;

        public Action<WatcherEntry, long, Dictionary<TKey, TRow>?, IReadOnlySet<TKey>, HashSet<TKey>?, HashSet<TKey>?> Callback { get; } = callback;

        public void Deactivate() => Volatile.Write(ref _active, false);
    }

    /// <summary>The groups, watchers, and the rows whose selector currently throws.</summary>
    private sealed class Built : IDisposable
    {
        private readonly Lock _dataGate = new();
        private readonly Dictionary<TKey, (Slot Slot, TRow Row)> _rows = [];
        private readonly Dictionary<Slot, Dictionary<TKey, TRow>> _groups = [];
        private readonly Dictionary<Slot, List<WatcherEntry>> _watchers = [];
        private readonly List<MultiWatcherEntry> _multiWatchers = [];
        private readonly Dictionary<TKey, Exception> _failures = [];
        private long _version;
        private bool _terminated;

        public int References { get; set; }

        public bool IsTerminated => Volatile.Read(ref _terminated);

        public IDisposable? Upstream { get; set; }

        /// <summary>The first row failure while any row's selector throws, else null. Replays the current value.</summary>
        public System.Reactive.Subjects.BehaviorSubject<Exception?> Failure { get; } = new(null);

        /// <summary>Signals when the upstream table stream completes (table/scope disposal).</summary>
        public System.Reactive.Subjects.AsyncSubject<Unit> Completed { get; } = new();

        public bool TryTerminate()
        {
            lock (_dataGate)
            {
                if (_terminated)
                {
                    return false;
                }

                Volatile.Write(ref _terminated, true);
                return true;
            }
        }

        public Dictionary<TKey, TRow>? SwitchWatcherAndSnapshot(
            Slot previousSlot,
            WatcherEntry? previousWatcher,
            Slot nextSlot,
            Action<WatcherEntry, long, Dictionary<TKey, TRow>?, IReadOnlySet<TKey>, HashSet<TKey>?, HashSet<TKey>?> callback,
            out WatcherEntry? nextWatcher)
        {
            lock (_dataGate)
            {
                DetachWatcherCore(previousSlot, previousWatcher);
                if (!nextSlot.HasGroup || IsTerminated)
                {
                    nextWatcher = null;
                    return null;
                }

                var entry = new WatcherEntry(_version, callback);
                if (!_watchers.TryGetValue(nextSlot, out var list))
                {
                    list = [];
                    _watchers.Add(nextSlot, list);
                }

                list.Add(entry);
                nextWatcher = entry;
                return _groups.TryGetValue(nextSlot, out var group) && group.Count > 0
                    ? new Dictionary<TKey, TRow>(group)
                    : null;
            }
        }

        public void DetachWatcher(Slot slot, WatcherEntry? entry)
        {
            if (entry is null)
            {
                return;
            }

            lock (_dataGate)
            {
                DetachWatcherCore(slot, entry);
            }
        }

        private void DetachWatcherCore(Slot slot, WatcherEntry? entry)
        {
            if (entry is null)
            {
                return;
            }

            entry.Deactivate();
            if (slot.HasGroup && _watchers.TryGetValue(slot, out var list) && list.Remove(entry) && list.Count == 0)
            {
                _watchers.Remove(slot);
            }
        }

        public Dictionary<TKey, TRow>? SwitchMultiWatcherAndSnapshot(
            MultiWatcherEntry? previousWatcher,
            Slot[] nextSlots,
            Action<MultiWatcherEntry, long, List<LiveIndexRowDelta<TRow, TKey>>> callback,
            out MultiWatcherEntry? nextWatcher)
        {
            lock (_dataGate)
            {
                DetachMultiWatcherCore(previousWatcher);
                if (IsTerminated || nextSlots is not { Length: > 0 })
                {
                    nextWatcher = null;
                    return null;
                }

                var set = new HashSet<Slot>(nextSlots.Length);
                for (var i = 0; i < nextSlots.Length; i++)
                {
                    if (nextSlots[i].HasGroup)
                    {
                        set.Add(nextSlots[i]);
                    }
                }

                if (set.Count == 0)
                {
                    nextWatcher = null;
                    return null;
                }

                var entry = new MultiWatcherEntry(_version, set, callback);
                _multiWatchers.Add(entry);
                nextWatcher = entry;

                Dictionary<TKey, TRow>? result = null;
                foreach (var s in set)
                {
                    if (_groups.TryGetValue(s, out var group) && group.Count > 0)
                    {
                        result ??= new Dictionary<TKey, TRow>(group.Count);
                        foreach (var (k, r) in group)
                        {
                            result[k] = r;
                        }
                    }
                }

                return result;
            }
        }

        public void DetachMultiWatcher(MultiWatcherEntry? entry)
        {
            if (entry is null)
            {
                return;
            }

            lock (_dataGate)
            {
                DetachMultiWatcherCore(entry);
            }
        }

        private void DetachMultiWatcherCore(MultiWatcherEntry? entry)
        {
            if (entry is null)
            {
                return;
            }

            entry.Deactivate();
            _multiWatchers.Remove(entry);
        }

        public void Apply(IChangeSet<TRow, TKey> changes, Func<TRow, TValue> selector)
        {
            Exception? firstFailure;
            bool publishFailure;
            long batchVersion;
            List<(WatcherEntry[] Watchers, Dictionary<TKey, TRow>? Present, HashSet<TKey> Touched, HashSet<TKey>? Updated, HashSet<TKey>? Refreshed)>? deliveries = null;
            List<(MultiWatcherEntry Watcher, List<LiveIndexRowDelta<TRow, TKey>> Deltas)>? multiDeliveries = null;

            lock (_dataGate)
            {
                if (IsTerminated)
                {
                    return;
                }

                batchVersion = ++_version;
                Dictionary<Slot, (HashSet<TKey> Touched, HashSet<TKey>? Updated, HashSet<TKey>? Refreshed)>? affected = null;
                Dictionary<MultiWatcherEntry, List<LiveIndexRowDelta<TRow, TKey>>>? perMulti = null;

                void NotifyMulti(TKey key, Slot prevSlot, Slot nextSlot, TRow? nextRow, ChangeReason reason)
                {
                    for (var i = 0; i < _multiWatchers.Count; i++)
                    {
                        var mw = _multiWatchers[i];
                        var wasIn = prevSlot.HasGroup && mw.Slots.Contains(prevSlot);
                        var isIn = nextSlot.HasGroup && mw.Slots.Contains(nextSlot);
                        if (!wasIn && !isIn)
                        {
                            continue;
                        }

                        perMulti ??= new(ReferenceEqualityComparer.Instance);
                        if (!perMulti.TryGetValue(mw, out var list))
                        {
                            list = [];
                            perMulti.Add(mw, list);
                        }

                        list.Add(new LiveIndexRowDelta<TRow, TKey>(key, isIn, isIn ? nextRow : default, reason));
                    }
                }

                void MarkTouched(Slot slot, TKey key, bool updated = false, bool refreshed = false)
                {
                    if (!slot.HasGroup || !_watchers.ContainsKey(slot))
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
                    if (slot.HasGroup && _groups.TryGetValue(slot, out var group) && group.Remove(key) && group.Count == 0)
                    {
                        _groups.Remove(slot);
                    }
                }

                void SetInGroup(Slot slot, TKey key, TRow row)
                {
                    if (!slot.HasGroup)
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
                        if (_rows.Remove(change.Key, out var prev) && prev.Slot.HasGroup)
                        {
                            RemoveFromGroup(prev.Slot, change.Key);
                            MarkTouched(prev.Slot, change.Key);
                            if (_multiWatchers.Count > 0)
                            {
                                NotifyMulti(change.Key, prev.Slot, Slot.None, default, ChangeReason.Remove);
                            }
                        }

                        continue;
                    }

                    if (change.Reason is ChangeReason.Add or ChangeReason.Update or ChangeReason.Refresh)
                    {
                        Slot nextSlot;
                        try
                        {
                            nextSlot = selector(change.Current) is { } v ? Slot.Of(v) : Slot.Null;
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

                            if (_multiWatchers.Count > 0)
                            {
                                NotifyMulti(change.Key, prev.Slot, nextSlot, nextSlot.HasGroup ? change.Current : default, change.Reason);
                            }
                        }
                        else
                        {
                            _rows[change.Key] = (nextSlot, change.Current);
                            SetInGroup(nextSlot, change.Key, change.Current);
                            MarkTouched(nextSlot, change.Key);
                            if (_multiWatchers.Count > 0)
                            {
                                NotifyMulti(change.Key, Slot.None, nextSlot, nextSlot.HasGroup ? change.Current : default, change.Reason);
                            }
                        }
                    }
                }

                firstFailure = _failures.Count == 0 ? null : _failures.Values.First();
                publishFailure = !ReferenceEquals(firstFailure, Failure.Value);

                if (affected is not null)
                {
                    deliveries = new(affected.Count);
                    foreach (var (slot, delta) in affected)
                    {
                        if (_watchers.TryGetValue(slot, out var list) && list.Count > 0)
                        {
                            // Only the rows that changed: copying the group would make every change cost its size.
                            Dictionary<TKey, TRow>? present = null;
                            if (_groups.TryGetValue(slot, out var group))
                            {
                                foreach (var key in delta.Touched)
                                {
                                    if (group.TryGetValue(key, out var row))
                                    {
                                        (present ??= [])[key] = row;
                                    }
                                }
                            }

                            deliveries.Add((list.ToArray(), present, delta.Touched, delta.Updated, delta.Refreshed));
                        }
                    }
                }

                if (perMulti is { Count: > 0 })
                {
                    multiDeliveries = new(perMulti.Count);
                    foreach (var (mw, list) in perMulti)
                    {
                        multiDeliveries.Add((mw, list));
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

            if (deliveries is not null)
            {
                foreach (var (watchers, present, touched, updated, refreshed) in deliveries)
                {
                    foreach (var entry in watchers)
                    {
                        if (IsTerminated)
                        {
                            return;
                        }

                        if (entry.IsActive)
                        {
                            entry.Callback(entry, batchVersion, present, touched, updated, refreshed);
                        }
                    }
                }
            }

            if (multiDeliveries is not null)
            {
                for (var i = 0; i < multiDeliveries.Count; i++)
                {
                    if (IsTerminated)
                    {
                        return;
                    }

                    var (mw, deltas) = multiDeliveries[i];
                    if (mw.IsActive)
                    {
                        mw.Callback(mw, batchVersion, deltas);
                    }
                }
            }
        }

        public void Dispose()
        {
            Upstream?.Dispose();
            lock (_dataGate)
            {
                Volatile.Write(ref _terminated, true);
                _watchers.Clear();
                _multiWatchers.Clear();
                _groups.Clear();
                _rows.Clear();
                _failures.Clear();
            }

            Failure.Dispose();
            Completed.Dispose();
        }
    }
}

internal interface IRegisteredTableIndex<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    PropertyInfo Property { get; }

    object IndexInstance { get; }

    bool SupportsAutomaticRouting { get; }

    bool IsBuiltOn(ILiveTable<TRow, TKey> table);

    bool TryPlanWhere(ColumnClauseGroup group, out RegisteredIndexWherePlan plan);

    bool TryPlanOrderedWindow(
        LiveSortDirection direction,
        object? customOrderComparer,
        ColumnClauseGroup? sameColumnWhere,
        out object windowPlan);

    IObservable<IChangeSet<TRow, TKey>> LookupConstant(ILiveTable<TRow, TKey> table, object lookupToken);

    IObservable<IChangeSet<TRow, TKey>> LookupReactive(ILiveTable<TRow, TKey> table, IObservable<object> lookupTokens);

    IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(
        ILiveTable<TRow, TKey> table,
        IObservable<OrderedWindowRequest<TRow>> requests);
}

internal sealed class RegisteredTableIndex<TRow, TKey, TValue>(
    PropertyInfo property,
    LiveIndex<TRow, TValue> index) : IRegisteredTableIndex<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Type _underlyingType = Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue);
    private readonly bool _canHoldNull = default(TValue) is null;

    public PropertyInfo Property { get; } = property;

    public LiveIndex<TRow, TValue> Index { get; } = index;

    public object IndexInstance => Index;

    public bool SupportsAutomaticRouting =>
        _underlyingType != typeof(float) && _underlyingType != typeof(double);

    public bool IsBuiltOn(ILiveTable<TRow, TKey> table) =>
        LiveIndexHost<TRow, TKey, TValue>.For(table, Index, table.Connect).IsBuilt;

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
                        _canHoldNull
                            ? LiveIndexHost<TRow, TKey, TValue>.SlotQuery.OfSingle(LiveIndexHost<TRow, TKey, TValue>.Slot.Null)
                            : LiveIndexHost<TRow, TKey, TValue>.SlotQuery.Empty,
                        IndexPlanPriority.ExactPoint,
                        CoveredClauseCount: 1,
                        IsExact: true);
                    return true;

                case InMemoryClauseKind.Comparison when c.ComparisonOperator == LiveComparisonOperator.Equal:
                    if (c.Value is null)
                    {
                        plan = new RegisteredIndexWherePlan(
                            _canHoldNull
                                ? LiveIndexHost<TRow, TKey, TValue>.SlotQuery.OfSingle(LiveIndexHost<TRow, TKey, TValue>.Slot.Null)
                                : LiveIndexHost<TRow, TKey, TValue>.SlotQuery.Empty,
                            IndexPlanPriority.ExactPoint,
                            CoveredClauseCount: 1,
                            IsExact: true);
                        return true;
                    }

                    if (RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.Value, _underlyingType, out var singleVal))
                    {
                        plan = new RegisteredIndexWherePlan(
                            LiveIndexHost<TRow, TKey, TValue>.SlotQuery.OfSingle(LiveIndexHost<TRow, TKey, TValue>.Slot.Of(singleVal)),
                            IndexPlanPriority.ExactPoint,
                            CoveredClauseCount: 1,
                            IsExact: true);
                        return true;
                    }

                    break;

                case InMemoryClauseKind.In when c.InValues is not null:
                {
                    var slots = new List<LiveIndexHost<TRow, TKey, TValue>.Slot>(c.InValues.Count);
                    var allBound = true;
                    for (var j = 0; j < c.InValues.Count; j++)
                    {
                        if (!RegisteredIndexScalarBinder.TryBindNonNullScalar<TValue>(c.InValues[j], _underlyingType, out var v))
                        {
                            allBound = false;
                            break;
                        }

                        var s = LiveIndexHost<TRow, TKey, TValue>.Slot.Of(v);
                        if (!slots.Contains(s))
                        {
                            slots.Add(s);
                        }
                    }

                    if (!allBound)
                    {
                        break;
                    }

                    var sq = slots.Count == 0
                        ? LiveIndexHost<TRow, TKey, TValue>.SlotQuery.Empty
                        : new LiveIndexHost<TRow, TKey, TValue>.SlotQuery([.. slots]);
                    var prio = slots.Count <= 1 ? IndexPlanPriority.ExactPoint : IndexPlanPriority.ExactMultiPoint;
                    plan = new RegisteredIndexWherePlan(sq, prio, CoveredClauseCount: 1, IsExact: true);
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
        return false;
    }

    public IObservable<IChangeSet<TRow, TKey>> LookupConstant(ILiveTable<TRow, TKey> table, object lookupToken)
    {
        var sq = (LiveIndexHost<TRow, TKey, TValue>.SlotQuery)lookupToken;
        var host = LiveIndexHost<TRow, TKey, TValue>.For(table, Index, table.Connect);
        if (sq.Slots.Length == 1)
        {
            return host.LookupSlots(Observable.Return(sq.Slots[0]));
        }

        if (sq.Slots.Length == 0)
        {
            return host.LookupSlots(Observable.Return(LiveIndexHost<TRow, TKey, TValue>.Slot.None));
        }

        return host.LookupQueries(Observable.Return(sq));
    }

    public IObservable<IChangeSet<TRow, TKey>> LookupReactive(ILiveTable<TRow, TKey> table, IObservable<object> lookupTokens)
    {
        var host = LiveIndexHost<TRow, TKey, TValue>.For(table, Index, table.Connect);
        return host.LookupQueries(lookupTokens.Select(static tok => (LiveIndexHost<TRow, TKey, TValue>.SlotQuery)tok));
    }

    public IObservable<IChangeSet<TRow, TKey>> WatchOrderedWindow(
        ILiveTable<TRow, TKey> table,
        IObservable<OrderedWindowRequest<TRow>> requests) =>
        throw new NotSupportedException();
}
