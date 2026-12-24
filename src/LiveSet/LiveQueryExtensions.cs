using System.ComponentModel;
using System.Globalization;
using System.Linq.Expressions;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// Relational and LINQ-style query operators for LiveSet tables, <see cref="LiveStream{T, TKey}"/> and raw
/// DynamicData change sets (spec §7).
/// </summary>
public static class LiveQueryExtensions
{
    // ---- core change-set operators ------------------------------------------------------------------------------

    /// <summary>Suppresses updates whose new value equals the previous one (spec §7.1).</summary>
    public static IObservable<IChangeSet<T, TKey>> DistinctRecords<T, TKey>(
        this IObservable<IChangeSet<T, TKey>> source, IEqualityComparer<T>? comparer = null)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        var c = comparer ?? EqualityComparer<T>.Default;
        return source.IgnoreUpdateWhen((current, previous) => c.Equals(current, previous));
    }

    /// <summary>Filters by a predicate over the row and a reactive parameter; re-evaluates when the parameter changes.</summary>
    public static IObservable<IChangeSet<T, TKey>> Filter<T, TKey, TVar>(
        this IObservable<IChangeSet<T, TKey>> source, IObservable<TVar> variable, Func<T, TVar, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(variable.Select(v => (Func<T, bool>)(row => predicate(row, v))));
    }

    /// <summary>Filters by a predicate over the row and two reactive parameters.</summary>
    public static IObservable<IChangeSet<T, TKey>> Filter<T, TKey, T1, T2>(
        this IObservable<IChangeSet<T, TKey>> source,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Func<T, T1, T2, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(variables.First);
        ArgumentNullException.ThrowIfNull(variables.Second);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(variables.First.CombineLatest(variables.Second, (a, b) => (Func<T, bool>)(row => predicate(row, a, b))));
    }

    /// <summary>Filters by a predicate over the row and three reactive parameters.</summary>
    public static IObservable<IChangeSet<T, TKey>> Filter<T, TKey, T1, T2, T3>(
        this IObservable<IChangeSet<T, TKey>> source,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Func<T, T1, T2, T3, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(variables.First);
        ArgumentNullException.ThrowIfNull(variables.Second);
        ArgumentNullException.ThrowIfNull(variables.Third);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(variables.First.CombineLatest(variables.Second, variables.Third, (a, b, c) => (Func<T, bool>)(row => predicate(row, a, b, c))));
    }

    // ---- stream entry points & single-key watch -----------------------------------------------------------------

    /// <summary>Starts a source-tracked query over <paramref name="table"/>'s effective rows.</summary>
    public static LiveTableQuery<TRow, TKey> Query<TRow, TKey>(this ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return new LiveTableQuery<TRow, TKey>(table);
    }

    /// <summary>
    /// Starts a source-tracked query over <paramref name="table"/> driven directly by a pre-built <see cref="LiveSubset"/>
    /// AST (filtering, ordering, and <c>Limit</c>/<c>Offset</c> slicing), with an optional additional in-memory
    /// <paramref name="filter"/> and optional explicit sort <paramref name="order"/> override.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Query<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        LiveSubset subset,
        Func<TRow, bool>? filter = null,
        IComparer<TRow>? order = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(subset);
        return new LiveTableQuery<TRow, TKey>(table, inMemoryFilter: filter, directSubset: subset, explicitOrder: order);
    }

    /// <summary>
    /// Starts a reactive source-tracked query over <paramref name="table"/> driven by a stream of <see cref="LiveSubset"/>
    /// specifications (such as a dynamic filter builder or SDUI query state), keeping previous rows displayed while a new
    /// subset loads.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Query<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        IObservable<LiveSubset> subsets,
        Func<TRow, bool>? filter = null,
        IComparer<TRow>? order = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(subsets);
        return new LiveTableQuery<TRow, TKey>(table, inMemoryFilter: filter, reactiveSubset: subsets, explicitOrder: order);
    }

    /// <summary>Starts a source-tracked query over <paramref name="table"/>'s effective rows with optimistic metadata.</summary>
    public static LiveStream<LiveItem<TRow>, TKey> QueryWithMetadata<TRow, TKey>(this ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table is ILiveSubsetTable<TRow, TKey> subsetTable && subsetTable.SyncMode != LiveSyncMode.Eager)
        {
            var status = new LiveTableQuery<TRow, TKey>.SubsetQueryStatus(subsetTable);
            var stream = Observable.Create<IChangeSet<LiveItem<TRow>, TKey>>(observer =>
            {
                status.OnSubscriptionAdded();
                var hold = subsetTable.HoldTable();
                IDisposable? lease;
                using (subsetTable.Scope.Enter())
                {
                    lease = subsetTable.AcquireSubsetUnderGate(
                        LiveSubset.All,
                        onLoaded: status.MarkLoaded,
                        onError: status.SetLocalError,
                        out var loaded);
                    if (loaded)
                    {
                        status.MarkLoaded();
                    }
                }

                var sub = table.ConnectWithMetadata().Subscribe(observer);
                return Disposable.Create(() =>
                {
                    sub.Dispose();
                    lease.Dispose();
                    hold.Dispose();
                    status.OnSubscriptionRemoved();
                });
            });
            return new LiveStream<LiveItem<TRow>, TKey>(stream, [status]);
        }

        return new LiveStream<LiveItem<TRow>, TKey>(table.ConnectWithMetadata(), [table]);
    }

    /// <summary>
    /// Wraps a raw DynamicData or ReactiveUI change-set pipeline back into a <see cref="LiveStream{T, TKey}"/> backed by
    /// <paramref name="sources"/>, preserving <c>LiveQuery</c>'s automatic loading/error tracking and <c>limit</c>.
    /// </summary>
    public static LiveStream<T, TKey> ToLiveStream<T, TKey>(
        this IObservable<IChangeSet<T, TKey>> source,
        params IReadOnlyList<ILiveStatus> sources)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sources);
        return new LiveStream<T, TKey>(source, sources);
    }

    /// <summary>
    /// Observes a single row by <paramref name="key"/>: replays its current state immediately on subscribe
    /// (<see cref="Optional{T}.None"/> when absent) and emits whenever the row is inserted, updated or deleted.
    /// </summary>
    public static IObservable<Optional<TRow>> Watch<TRow, TKey>(
        this IObservable<IChangeSet<TRow, TKey>> source, TKey key, IEqualityComparer<TRow>? comparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(key);
        var keyComparer = EqualityComparer<TKey>.Default;
        var rowComparer = comparer ?? EqualityComparer<TRow>.Default;
        return Observable.Create<Optional<TRow>>(observer =>
        {
            var gate = new Lock();
            var emittedInitial = false;
            var stopped = false;
            var current = Optional<TRow>.None;

            var sub = source.Subscribe(
                changes =>
                {
                    Optional<TRow> toEmit;
                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        var next = current;
                        var touched = false;
                        foreach (var change in changes)
                        {
                            if (!keyComparer.Equals(change.Key, key))
                            {
                                continue;
                            }

                            touched = true;
                            next = change.Reason == ChangeReason.Remove
                                ? Optional<TRow>.None
                                : Optional.Some(change.Current);
                        }

                        if (!touched)
                        {
                            return;
                        }

                        if (emittedInitial && OptionalEquals(current, next, rowComparer))
                        {
                            return;
                        }

                        emittedInitial = true;
                        current = next;
                        toEmit = next;
                    }

                    observer.OnNext(toEmit);
                },
                error =>
                {
                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        stopped = true;
                    }

                    observer.OnError(error);
                },
                () =>
                {
                    var emitNone = false;
                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        if (!emittedInitial)
                        {
                            emittedInitial = true;
                            emitNone = true;
                        }

                        stopped = true;
                    }

                    if (emitNone)
                    {
                        observer.OnNext(Optional<TRow>.None);
                    }

                    observer.OnCompleted();
                });

            var sendInitialNone = false;
            lock (gate)
            {
                if (!stopped && !emittedInitial)
                {
                    emittedInitial = true;
                    sendInitialNone = true;
                }
            }

            if (sendInitialNone)
            {
                observer.OnNext(Optional<TRow>.None);
            }

            return Disposable.Create(() =>
            {
                lock (gate)
                {
                    stopped = true;
                }

                sub.Dispose();
            });
        });
    }

    /// <summary>Observes <paramref name="key"/> in <paramref name="table"/> (replays <see cref="Optional{T}.None"/> immediately if absent).</summary>
    public static IObservable<Optional<TRow>> Watch<TRow, TKey>(
        this ILiveTable<TRow, TKey> table, TKey key, IEqualityComparer<TRow>? comparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(key);
        return table is ILiveSubsetTable<TRow, TKey> { SyncMode: not LiveSyncMode.Eager } subsetTable
            ? BuildSingleKeyQuery(subsetTable, key).Changes.Watch(key, comparer)
            : table.Connect().Watch(key, comparer);
    }

    internal static LiveTableQuery<TRow, TKey> BuildSingleKeyQuery<TRow, TKey>(
        ILiveSubsetTable<TRow, TKey> subsetTable,
        TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        if (subsetTable.EqualityKeyColumns is { Count: > 0 } columns)
        {
            var parts = columns.Select((column, i) => LiveWhereNode.Compare(
                column, LiveComparisonOperator.Equal, columns.Count == 1 ? key : ((ITuple)key)[i], columnCanBeNull: false));
            return subsetTable.Query(new LiveSubset(where: LiveWhereNode.And([.. parts])));
        }

        LiveSubsetTranslator.ReportUntranslated(
            [new LiveUntranslatedFragment(Expression.Parameter(typeof(TKey), "Watch(key)"), KeyPropertySource.WhyNoLookup(typeof(TKey)))],
            subsetTable.SubsetOptions);
        return subsetTable.Query();
    }

    // ---- LINQ-style Where / Select on change sets, streams and tables -------------------------------------------

    /// <summary>Filters rows by <paramref name="predicate"/> (LINQ alias for <c>Filter</c>).</summary>
    public static IObservable<IChangeSet<T, TKey>> Where<T, TKey>(
        this IObservable<IChangeSet<T, TKey>> source, Func<T, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(predicate);
    }

    /// <summary>Filters rows by <paramref name="predicate"/> and a reactive parameter.</summary>
    public static IObservable<IChangeSet<T, TKey>> Where<T, TKey, TVar>(
        this IObservable<IChangeSet<T, TKey>> source, IObservable<TVar> variable, Func<T, TVar, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        source.Filter(variable, predicate);

    /// <summary>Filters rows by <paramref name="predicate"/> and two reactive parameters.</summary>
    public static IObservable<IChangeSet<T, TKey>> Where<T, TKey, T1, T2>(
        this IObservable<IChangeSet<T, TKey>> source,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Func<T, T1, T2, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        source.Filter(variables, predicate);

    /// <summary>Filters rows by <paramref name="predicate"/> and three reactive parameters.</summary>
    public static IObservable<IChangeSet<T, TKey>> Where<T, TKey, T1, T2, T3>(
        this IObservable<IChangeSet<T, TKey>> source,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Func<T, T1, T2, T3, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        source.Filter(variables, predicate);

    /// <summary>Projects each row with <paramref name="selector"/>, preserving its key (LINQ alias for <c>Transform</c>).</summary>
    public static IObservable<IChangeSet<TResult, TKey>> Select<T, TKey, TResult>(
        this IObservable<IChangeSet<T, TKey>> source, Func<T, TResult> selector)
        where T : notnull
        where TKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        return source.Transform(selector);
    }

    private const string StreamOrderBy =
        "This query has no order of its own (it comes from a join or a projection). Pass order: and limit: "
        + "to LiveQuery, or start from an expression: table.Where(row => row.Key == value).OrderBy(...).";

    /// <summary>Not supported: here so that the compiler says what to use instead.</summary>
    [Obsolete(StreamOrderBy, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static LiveStream<T, TKey> OrderBy<T, TKey, TProp>(this LiveStream<T, TKey> stream, Func<T, TProp> keySelector)
        where T : notnull
        where TKey : notnull =>
        throw new NotSupportedException(StreamOrderBy);

    /// <summary>Not supported: here so that the compiler says what to use instead.</summary>
    [Obsolete(StreamOrderBy, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static LiveStream<T, TKey> OrderByDescending<T, TKey, TProp>(this LiveStream<T, TKey> stream, Func<T, TProp> keySelector)
        where T : notnull
        where TKey : notnull =>
        throw new NotSupportedException(StreamOrderBy);

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> by <paramref name="predicate"/>, keeping its tracked sources.</summary>
    public static LiveStream<T, TKey> Where<T, TKey>(this LiveStream<T, TKey> stream, Func<T, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream.WithFilteredChanges(stream.Changes.Where(predicate));
    }

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> by <paramref name="predicate"/> and a reactive parameter.</summary>
    public static LiveStream<T, TKey> Where<T, TKey, TVar>(
        this LiveStream<T, TKey> stream, IObservable<TVar> variable, Func<T, TVar, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream.WithFilteredChanges(stream.Changes.Filter(variable, predicate));
    }

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> by <paramref name="predicate"/> and two reactive parameters.</summary>
    public static LiveStream<T, TKey> Where<T, TKey, T1, T2>(
        this LiveStream<T, TKey> stream,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Func<T, T1, T2, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream.WithFilteredChanges(stream.Changes.Filter(variables, predicate));
    }

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> by <paramref name="predicate"/> and three reactive parameters.</summary>
    public static LiveStream<T, TKey> Where<T, TKey, T1, T2, T3>(
        this LiveStream<T, TKey> stream,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Func<T, T1, T2, T3, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream.WithFilteredChanges(stream.Changes.Filter(variables, predicate));
    }

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> in memory by <paramref name="predicate"/>.</summary>
    public static LiveStream<T, TKey> Filter<T, TKey>(this LiveStream<T, TKey> stream, Func<T, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        stream.Where(predicate);

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> by a reactive parameter (<c>Filter</c> alias).</summary>
    public static LiveStream<T, TKey> Filter<T, TKey, TVar>(
        this LiveStream<T, TKey> stream, IObservable<TVar> variable, Func<T, TVar, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        stream.Where(variable, predicate);

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> in memory by two reactive parameters.</summary>
    public static LiveStream<T, TKey> Filter<T, TKey, T1, T2>(
        this LiveStream<T, TKey> stream,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Func<T, T1, T2, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        stream.Where(variables, predicate);

    /// <summary>Filters a <see cref="LiveStream{T, TKey}"/> in memory by three reactive parameters.</summary>
    public static LiveStream<T, TKey> Filter<T, TKey, T1, T2, T3>(
        this LiveStream<T, TKey> stream,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Func<T, T1, T2, T3, bool> predicate)
        where T : notnull
        where TKey : notnull =>
        stream.Where(variables, predicate);

    /// <summary>Projects each row of <paramref name="stream"/> with <paramref name="selector"/>, keeping its key and tracked sources.</summary>
    public static LiveStream<TResult, TKey> Select<T, TKey, TResult>(
        this LiveStream<T, TKey> stream, Func<T, TResult> selector)
        where T : notnull
        where TKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new LiveStream<TResult, TKey>(stream.Changes.Select(selector), stream.Sources);
    }

    // ---- Table-head Filter (in-memory delegate) vs Where (pushdown expression) ----------------------------------

    /// <summary>
    /// Filters <paramref name="table"/> strictly in memory with a compiled C# delegate (supports any C# syntax; does not
    /// push down a <c>Where</c> clause to the sync source).
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Filter<TRow, TKey>(this ILiveTable<TRow, TKey> table, Func<TRow, bool> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveTableQuery<TRow, TKey>(table, inMemoryFilter: predicate);
    }

    /// <summary>Filters <paramref name="table"/> strictly in memory by <paramref name="predicate"/> and a reactive parameter.</summary>
    public static LiveTableQuery<TRow, TKey> Filter<TRow, TKey, TVar>(
        this ILiveTable<TRow, TKey> table, IObservable<TVar> variable, Func<TRow, TVar, bool> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveTableQuery<TRow, TKey>(
            table,
            reactiveInMemoryFilter: variable.Select(v => (Func<TRow, bool>)(row => predicate(row, v))));
    }

    /// <summary>Filters <paramref name="table"/> strictly in memory by <paramref name="predicate"/> and two reactive parameters.</summary>
    public static LiveTableQuery<TRow, TKey> Filter<TRow, TKey, T1, T2>(
        this ILiveTable<TRow, TKey> table,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Func<TRow, T1, T2, bool> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(variables.First);
        ArgumentNullException.ThrowIfNull(variables.Second);
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveTableQuery<TRow, TKey>(
            table,
            reactiveInMemoryFilter: variables.First.InScope(table.ReactiveInputScope()).CombineLatest(variables.Second.InScope(table.ReactiveInputScope()), (a, b) => (Func<TRow, bool>)(row => predicate(row, a, b))));
    }

    /// <summary>Filters <paramref name="table"/> strictly in memory by <paramref name="predicate"/> and three reactive parameters.</summary>
    public static LiveTableQuery<TRow, TKey> Filter<TRow, TKey, T1, T2, T3>(
        this ILiveTable<TRow, TKey> table,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Func<TRow, T1, T2, T3, bool> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(variables.First);
        ArgumentNullException.ThrowIfNull(variables.Second);
        ArgumentNullException.ThrowIfNull(variables.Third);
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveTableQuery<TRow, TKey>(
            table,
            reactiveInMemoryFilter: variables.First.InScope(table.ReactiveInputScope()).CombineLatest(variables.Second.InScope(table.ReactiveInputScope()), variables.Third.InScope(table.ReactiveInputScope()), (a, b, c) => (Func<TRow, bool>)(row => predicate(row, a, b, c))));
    }

    /// <summary>
    /// Starts a query over <paramref name="table"/> filtered by <paramref name="predicate"/>. Translatable fragments are
    /// pushed down as a <see cref="LiveSubset"/> on <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/>
    /// tables, captured <see cref="ReactiveVar{T}"/> values re-request subsets reactively, and the full predicate always runs in memory.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Where<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        Expression<Func<TRow, bool>> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveTableQuery<TRow, TKey>(table, where: PreparedPredicate<TRow>.From(predicate));
    }

    /// <summary>
    /// Starts a reactive query over <paramref name="table"/> driven by a stream of runtime-constructed
    /// <see cref="Expression{TDelegate}"/> predicates (a <see langword="null"/> emission matches all rows), pushing
    /// translatable fragments down as a <see cref="LiveSubset"/> on <see cref="LiveSyncMode.OnDemand"/> and
    /// <see cref="LiveSyncMode.Progressive"/> tables with stale-while-revalidate continuity while always enforcing the
    /// full predicate in memory.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Where<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        IObservable<Expression<Func<TRow, bool>>?> predicates)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(predicates);
        return new LiveTableQuery<TRow, TKey>(table, reactiveWhere: predicates);
    }

    /// <summary>
    /// Starts a reactive query over <paramref name="table"/> filtered by <paramref name="predicate"/> and <paramref name="variable"/>,
    /// pushing translatable fragments down to <see cref="LiveSubset"/> and keeping previous rows displayed while a new subset loads.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Where<TRow, TKey, TVar>(
        this ILiveTable<TRow, TKey> table,
        IObservable<TVar> variable,
        Expression<Func<TRow, TVar, bool>> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveTableQuery<TRow, TKey>(table, where: PreparedPredicate<TRow>.From(variable, predicate));
    }

    /// <summary>
    /// Starts a reactive query over <paramref name="table"/> filtered by <paramref name="predicate"/> and two reactive parameters.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Where<TRow, TKey, T1, T2>(
        this ILiveTable<TRow, TKey> table,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Expression<Func<TRow, T1, T2, bool>> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return new LiveTableQuery<TRow, TKey>(table, where: PreparedPredicate<TRow>.From(variables, predicate));
    }

    /// <summary>
    /// Starts a reactive query over <paramref name="table"/> filtered by <paramref name="predicate"/> and three reactive parameters.
    /// </summary>
    public static LiveTableQuery<TRow, TKey> Where<TRow, TKey, T1, T2, T3>(
        this ILiveTable<TRow, TKey> table,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Expression<Func<TRow, T1, T2, T3, bool>> predicate)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return new LiveTableQuery<TRow, TKey>(table, where: PreparedPredicate<TRow>.From(variables, predicate));
    }

    /// <summary>Starts an ascending ordered query over <paramref name="table"/>.</summary>
    public static LiveTableQuery<TRow, TKey> OrderBy<TRow, TKey, TProp>(
        this ILiveTable<TRow, TKey> table,
        Expression<Func<TRow, TProp>> keySelector,
        IComparer<TProp>? comparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Query().OrderBy(keySelector, comparer);
    }

    /// <summary>Starts a descending ordered query over <paramref name="table"/>.</summary>
    public static LiveTableQuery<TRow, TKey> OrderByDescending<TRow, TKey, TProp>(
        this ILiveTable<TRow, TKey> table,
        Expression<Func<TRow, TProp>> keySelector,
        IComparer<TProp>? comparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Query().OrderByDescending(keySelector, comparer);
    }

    /// <summary>Starts a query over <paramref name="table"/> limited to <paramref name="count"/> rows.</summary>
    public static LiveTableQuery<TRow, TKey> Limit<TRow, TKey>(this ILiveTable<TRow, TKey> table, int count)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Query().Limit(count);
    }

    /// <summary>LINQ alias for <see cref="Limit{TRow, TKey}"/>.</summary>
    public static LiveTableQuery<TRow, TKey> Take<TRow, TKey>(this ILiveTable<TRow, TKey> table, int count)
        where TRow : notnull
        where TKey : notnull =>
        table.Limit(count);

    /// <summary>Starts a query over <paramref name="table"/> skipping the first <paramref name="count"/> rows.</summary>
    public static LiveTableQuery<TRow, TKey> Offset<TRow, TKey>(this ILiveTable<TRow, TKey> table, int count)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Query().Offset(count);
    }

    /// <summary>LINQ alias for <see cref="Offset{TRow, TKey}"/>.</summary>
    public static LiveTableQuery<TRow, TKey> Skip<TRow, TKey>(this ILiveTable<TRow, TKey> table, int count)
        where TRow : notnull
        where TKey : notnull =>
        table.Offset(count);

    /// <summary>Projects each row of <paramref name="table"/> into a <see cref="LiveStream{T, TKey}"/>.</summary>
    public static LiveStream<TResult, TKey> Select<TRow, TKey, TResult>(
        this ILiveTable<TRow, TKey> table, Func<TRow, TResult> selector)
        where TRow : notnull
        where TKey : notnull
        where TResult : notnull =>
        table.Query().Select(selector);

    // ---- incremental O(1) many-to-one LeftJoin & InnerJoin ------------------------------------------------------

    /// <summary>
    /// Incremental many-to-one left join: every row in <paramref name="left"/> is projected with its matching row in
    /// <paramref name="right"/> (or <see langword="null"/> when unmatched or when <paramref name="foreignKeySelector"/>
    /// returns <see langword="null"/>), keeping <typeparamref name="TLeftKey"/>.
    /// </summary>
    public static IObservable<IChangeSet<TResult, TLeftKey>> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return ManyToOneJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
            left,
            right,
            row =>
            {
                var fk = foreignKeySelector(row);
                return fk is null ? (false, default!) : (true, fk);
            },
            (l, r) => resultSelector(l, r.HasValue ? r.Value : null),
            innerOnly: false);
    }

    /// <summary>
    /// Incremental many-to-one left join over a nullable value-type foreign key (such as <c>Guid?</c> or <c>int?</c>).
    /// </summary>
    public static IObservable<IChangeSet<TResult, TLeftKey>> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return ManyToOneJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
            left,
            right,
            row => foreignKeySelector(row) is { } fk ? (true, fk) : (false, default),
            (l, r) => resultSelector(l, r.HasValue ? r.Value : null),
            innerOnly: false);
    }

    /// <summary>
    /// Incremental many-to-one left join that passes <see cref="Optional{T}"/> to <paramref name="resultSelector"/>,
    /// supporting both class and value-type parent rows.
    /// </summary>
    public static IObservable<IChangeSet<TResult, TLeftKey>> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return ManyToOneJoin(
            left,
            right,
            row =>
            {
                var fk = foreignKeySelector(row);
                return fk is null ? (false, default!) : (true, fk);
            },
            resultSelector,
            innerOnly: false);
    }

    /// <summary>
    /// Incremental many-to-one left join over a nullable value-type foreign key (such as <c>Guid?</c> or <c>int?</c>) that
    /// passes <see cref="Optional{T}"/> to <paramref name="resultSelector"/>.
    /// </summary>
    public static IObservable<IChangeSet<TResult, TLeftKey>> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return ManyToOneJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
            left,
            right,
            row => foreignKeySelector(row) is { } fk ? (true, fk) : (false, default),
            resultSelector,
            innerOnly: false);
    }

    /// <summary>
    /// Incremental many-to-one inner join: emits only rows in <paramref name="left"/> whose foreign key matches a row
    /// currently present in <paramref name="right"/>, keeping <typeparamref name="TLeftKey"/>.
    /// </summary>
    public static IObservable<IChangeSet<TResult, TLeftKey>> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return ManyToOneJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
            left,
            right,
            row =>
            {
                var fk = foreignKeySelector(row);
                return fk is null ? (false, default!) : (true, fk);
            },
            (l, r) => resultSelector(l, r.Value),
            innerOnly: true);
    }

    /// <summary>
    /// Incremental many-to-one inner join over a nullable value-type foreign key (such as <c>Guid?</c> or <c>int?</c>).
    /// </summary>
    public static IObservable<IChangeSet<TResult, TLeftKey>> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return ManyToOneJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
            left,
            right,
            row => foreignKeySelector(row) is { } fk ? (true, fk) : (false, default),
            (l, r) => resultSelector(l, r.Value),
            innerOnly: true);
    }

    // ---- LeftJoin / LeftJoinOptional / InnerJoin on LiveStream & ILiveTable (merging tracked sources automatically) ----

    /// <summary>
    /// Left-joins <paramref name="left"/> to <paramref name="right"/>, tracking both sets of sources and automatically
    /// pushing batched <c>IN (...)</c> primary-key subsets down to <see cref="LiveSyncMode.OnDemand"/> and
    /// <see cref="LiveSyncMode.Progressive"/> parent tables.
    /// </summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (right is ILiveSubsetTable<TRight, TRightKey> { SyncMode: not LiveSyncMode.Eager } rightSubset)
        {
            return JoinWithSubsetTable<TLeft, TLeftKey, TRight, TRightKey, TResult>(
                left,
                rightSubset,
                row =>
                {
                    var fk = foreignKeySelector(row);
                    return fk is null ? (false, default!) : (true, fk);
                },
                (l, r) => resultSelector(l, r.HasValue ? r.Value : null),
                innerOnly: false);
        }

        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoin(right.Connect(), foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [right]));
    }

    /// <summary>
    /// Left-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key, automatically
    /// pushing batched <c>IN (...)</c> primary-key subsets down to <see cref="LiveSyncMode.OnDemand"/> and
    /// <see cref="LiveSyncMode.Progressive"/> parent tables.
    /// </summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (right is ILiveSubsetTable<TRight, TRightKey> { SyncMode: not LiveSyncMode.Eager } rightSubset)
        {
            return JoinWithSubsetTable<TLeft, TLeftKey, TRight, TRightKey, TResult>(
                left,
                rightSubset,
                row => foreignKeySelector(row) is { } fk ? (true, fk) : (false, default),
                (l, r) => resultSelector(l, r.HasValue ? r.Value : null),
                innerOnly: false);
        }

        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoin(right.Connect(), foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [right]));
    }

    /// <summary>
    /// Left-joins <paramref name="left"/> to <paramref name="right"/> passing <see cref="Optional{T}"/> (supporting both
    /// class and value-type parent rows), automatically pushing batched <c>IN (...)</c> primary-key subsets down to
    /// <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/> parent tables.
    /// </summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (right is ILiveSubsetTable<TRight, TRightKey> { SyncMode: not LiveSyncMode.Eager } rightSubset)
        {
            return JoinWithSubsetTable(
                left,
                rightSubset,
                row =>
                {
                    var fk = foreignKeySelector(row);
                    return fk is null ? (false, default!) : (true, fk);
                },
                resultSelector,
                innerOnly: false);
        }

        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoinOptional(right.Connect(), foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [right]));
    }

    /// <summary>
    /// Left-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key passing
    /// <see cref="Optional{T}"/>, automatically pushing batched <c>IN (...)</c> primary-key subsets down to
    /// <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/> parent tables.
    /// </summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (right is ILiveSubsetTable<TRight, TRightKey> { SyncMode: not LiveSyncMode.Eager } rightSubset)
        {
            return JoinWithSubsetTable(
                left,
                rightSubset,
                row => foreignKeySelector(row) is { } fk ? (true, fk) : (false, default),
                resultSelector,
                innerOnly: false);
        }

        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoinOptional(right.Connect(), foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [right]));
    }

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/> passing <see cref="Optional{T}"/>, tracking both sets of sources.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoinOptional(right.Changes, foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, right.Sources));
    }

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key passing <see cref="Optional{T}"/>.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoinOptional(right.Changes, foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, right.Sources));
    }

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/>, tracking both sets of sources.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoin(right.Changes, foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, right.Sources));
    }

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new LiveStream<TResult, TLeftKey>(
            left.Changes.LeftJoin(right.Changes, foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, right.Sources));
    }

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/>, tracking both tables.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : notnull
        where TResult : notnull =>
        left.Query().LeftJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : struct
        where TResult : notnull =>
        left.Query().LeftJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/> passing <see cref="Optional{T}"/>, tracking both tables.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull =>
        left.Query().LeftJoinOptional(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key passing <see cref="Optional{T}"/>.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull =>
        left.Query().LeftJoinOptional(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins the rows of <paramref name="left"/> to a query, for example <c>projects.Where(...)</c>.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : notnull
        where TResult : notnull =>
        left.Query().LeftJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins the rows of <paramref name="left"/> to a query over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight?, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : class
        where TRightKey : struct
        where TResult : notnull =>
        left.Query().LeftJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins the rows of <paramref name="left"/> to a query passing <see cref="Optional{T}"/>, for example <c>projects.Where(...)</c>.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull =>
        left.Query().LeftJoinOptional(right, foreignKeySelector, resultSelector);

    /// <summary>Left-joins the rows of <paramref name="left"/> to a query passing <see cref="Optional{T}"/> over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> LeftJoinOptional<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, Optional<TRight>, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull =>
        left.Query().LeftJoinOptional(right, foreignKeySelector, resultSelector);

    /// <summary>
    /// Inner-joins <paramref name="left"/> to <paramref name="right"/>, tracking both sets of sources and automatically
    /// pushing batched <c>IN (...)</c> primary-key subsets down to <see cref="LiveSyncMode.OnDemand"/> and
    /// <see cref="LiveSyncMode.Progressive"/> parent tables.
    /// </summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (right is ILiveSubsetTable<TRight, TRightKey> { SyncMode: not LiveSyncMode.Eager } rightSubset)
        {
            return JoinWithSubsetTable<TLeft, TLeftKey, TRight, TRightKey, TResult>(
                left,
                rightSubset,
                row =>
                {
                    var fk = foreignKeySelector(row);
                    return fk is null ? (false, default!) : (true, fk);
                },
                (l, r) => resultSelector(l, r.Value),
                innerOnly: true);
        }

        return new LiveStream<TResult, TLeftKey>(
            left.Changes.InnerJoin(right.Connect(), foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [right]));
    }

    /// <summary>
    /// Inner-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key,
    /// automatically pushing batched <c>IN (...)</c> primary-key subsets down to <see cref="LiveSyncMode.OnDemand"/> and
    /// <see cref="LiveSyncMode.Progressive"/> parent tables.
    /// </summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(foreignKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (right is ILiveSubsetTable<TRight, TRightKey> { SyncMode: not LiveSyncMode.Eager } rightSubset)
        {
            return JoinWithSubsetTable<TLeft, TLeftKey, TRight, TRightKey, TResult>(
                left,
                rightSubset,
                row => foreignKeySelector(row) is { } fk ? (true, fk) : (false, default),
                (l, r) => resultSelector(l, r.Value),
                innerOnly: true);
        }

        return new LiveStream<TResult, TLeftKey>(
            left.Changes.InnerJoin(right.Connect(), foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [right]));
    }

    /// <summary>Inner-joins <paramref name="left"/> to <paramref name="right"/>, tracking both sets of sources.</summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new LiveStream<TResult, TLeftKey>(
            left.Changes.InnerJoin(right.Changes, foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, right.Sources));
    }

    /// <summary>Inner-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this LiveStream<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new LiveStream<TResult, TLeftKey>(
            left.Changes.InnerJoin(right.Changes, foreignKeySelector, resultSelector),
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, right.Sources));
    }

    /// <summary>Inner-joins <paramref name="left"/> to <paramref name="right"/>, tracking both tables.</summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull =>
        left.Query().InnerJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Inner-joins <paramref name="left"/> to <paramref name="right"/> over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        ILiveTable<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull =>
        left.Query().InnerJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Inner-joins the rows of <paramref name="left"/> to a query, for example <c>projects.Where(...)</c>.</summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull =>
        left.Query().InnerJoin(right, foreignKeySelector, resultSelector);

    /// <summary>Inner-joins the rows of <paramref name="left"/> to a query over a nullable value-type foreign key.</summary>
    public static LiveStream<TResult, TLeftKey> InnerJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        this ILiveTable<TLeft, TLeftKey> left,
        LiveStream<TRight, TRightKey> right,
        Func<TLeft, TRightKey?> foreignKeySelector,
        Func<TLeft, TRight, TResult> resultSelector)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : struct
        where TResult : notnull =>
        left.Query().InnerJoin(right, foreignKeySelector, resultSelector);

    // ---- internal join engine -----------------------------------------------------------------------------------

    private readonly record struct JoinSubsetLease(IDisposable Handle, LiveSubset Subset);

    private abstract record JoinFkLeasePhase
    {
        public sealed record WaitingInitialLeft : JoinFkLeasePhase;

        public sealed record InitialLoading(JoinSubsetLease Current, JoinSubsetLease? Retained = null) : JoinFkLeasePhase;

        public sealed record Active(JoinSubsetLease? Current, JoinSubsetLease? Revalidating = null) : JoinFkLeasePhase;

        public sealed record Stopped : JoinFkLeasePhase;
    }

    private sealed class JoinLeaseHandleBox
    {
        public IDisposable? Handle { get; set; }
    }

    private sealed class JoinFkPushdownSession<TRight, TRightKey> : IDisposable
        where TRight : notnull
        where TRightKey : notnull
    {
        private readonly ILiveSubsetTable<TRight, TRightKey> _rightTable;
        private readonly string _keyColumn;
        private readonly LiveTableQuery<TRight, TRightKey>.SubsetQueryStatus _rightStatus;
        private readonly Action<Exception> _onTerminalError;
        private readonly IDisposable _tableHold;
        private JoinFkLeasePhase _leasePhase = new JoinFkLeasePhase.WaitingInitialLeft();
        private long _appliedGeneration;
        private bool _leftSourcesSynced;
        private int _disposed;

        public JoinFkPushdownSession(
            ILiveSubsetTable<TRight, TRightKey> rightTable,
            string keyColumn,
            LiveTableQuery<TRight, TRightKey>.SubsetQueryStatus rightStatus,
            Action<Exception> onTerminalError)
        {
            _rightTable = rightTable;
            _keyColumn = keyColumn;
            _rightStatus = rightStatus;
            _onTerminalError = onTerminalError;
            _rightStatus.OnSubscriptionAdded();
            _tableHold = _rightTable.HoldTable();
        }

        public void SetLeftSourcesSynced(bool allSynced, long generation, TRightKey[]? currentFks)
        {
            var markLoaded = false;
            using (_rightTable.Scope.Enter())
            {
                if (_leasePhase is JoinFkLeasePhase.Stopped)
                {
                    return;
                }

                _leftSourcesSynced = allSynced;
                if (allSynced
                    && (currentFks is null || currentFks.Length == 0)
                    && generation >= _appliedGeneration
                    && _leasePhase is JoinFkLeasePhase.WaitingInitialLeft)
                {
                    _appliedGeneration = generation;
                    _leasePhase = new JoinFkLeasePhase.Active(null);
                    markLoaded = true;
                }
            }

            if (markLoaded)
            {
                _rightStatus.MarkLoaded();
            }
        }

        public void UpdateForeignKeys(long generation, TRightKey[]? foreignKeys)
        {
            var desiredSubset = foreignKeys is { Length: > 0 }
                ? BuildForeignKeySubset(_keyColumn, foreignKeys)
                : null;

            var markLoaded = false;
            using (_rightTable.Scope.Enter())
            {
                if (_leasePhase is JoinFkLeasePhase.Stopped || generation < _appliedGeneration)
                {
                    return;
                }

                _appliedGeneration = generation;
                if (desiredSubset is null)
                {
                    switch (_leasePhase)
                    {
                        case JoinFkLeasePhase.WaitingInitialLeft:
                            if (_leftSourcesSynced)
                            {
                                _leasePhase = new JoinFkLeasePhase.Active(null);
                                markLoaded = true;
                            }

                            break;

                        case JoinFkLeasePhase.InitialLoading init:
                            if (_leftSourcesSynced)
                            {
                                _leasePhase = new JoinFkLeasePhase.Active(null);
                                markLoaded = true;
                            }
                            else
                            {
                                _leasePhase = new JoinFkLeasePhase.WaitingInitialLeft();
                            }

                            init.Current.Handle.Dispose();
                            init.Retained?.Handle.Dispose();
                            break;

                        case JoinFkLeasePhase.Active active:
                            _leasePhase = new JoinFkLeasePhase.Active(null);
                            active.Revalidating?.Handle.Dispose();
                            active.Current?.Handle.Dispose();
                            markLoaded = true;
                            break;
                    }
                }
                else
                {
                    switch (_leasePhase)
                    {
                        case JoinFkLeasePhase.WaitingInitialLeft:
                        {
                            var lease = AcquireLeaseUnderGate(desiredSubset, out var alreadyLoaded);
                            _leasePhase = alreadyLoaded
                                ? new JoinFkLeasePhase.Active(lease)
                                : new JoinFkLeasePhase.InitialLoading(lease);
                            markLoaded = alreadyLoaded;
                            break;
                        }

                        case JoinFkLeasePhase.InitialLoading init:
                        {
                            if (init.Current.Subset == desiredSubset)
                            {
                                break;
                            }

                            if (init.Retained is { } retainedMatch && retainedMatch.Subset == desiredSubset)
                            {
                                var staleCurrent = init.Current.Handle;
                                if (_rightTable.GetSubsetRetainedKeysUnderGate(retainedMatch.Subset) is not null)
                                {
                                    _leasePhase = new JoinFkLeasePhase.Active(retainedMatch);
                                    markLoaded = true;
                                }
                                else
                                {
                                    _leasePhase = new JoinFkLeasePhase.InitialLoading(retainedMatch);
                                }

                                staleCurrent.Dispose();
                                break;
                            }

                            var candidate = AcquireLeaseUnderGate(desiredSubset, out var alreadyLoaded);
                            if (alreadyLoaded)
                            {
                                var oldCurrent = init.Current.Handle;
                                var oldRetained = init.Retained?.Handle;
                                _leasePhase = new JoinFkLeasePhase.Active(candidate);
                                oldCurrent.Dispose();
                                oldRetained?.Dispose();
                                markLoaded = true;
                            }
                            else if (_rightTable.GetSubsetRetainedKeysUnderGate(init.Current.Subset) is not null)
                            {
                                // OnSubsetSnapshot already populated init.Current's rows (re-entrant callback before NotifySnapshot):
                                // promote init.Current to Active.Current while candidate revalidates, so overlapping parent keys stay retained.
                                var oldRetained = init.Retained?.Handle;
                                _leasePhase = new JoinFkLeasePhase.Active(init.Current, candidate);
                                oldRetained?.Dispose();
                                markLoaded = true;
                            }
                            else if (init.Retained is { } existingRetained)
                            {
                                // init.Current has not loaded any rows yet; cancel it and keep the earlier retained lease alive.
                                var unloadedCurrent = init.Current.Handle;
                                _leasePhase = new JoinFkLeasePhase.InitialLoading(candidate, existingRetained);
                                unloadedCurrent.Dispose();
                            }
                            else
                            {
                                // Retain init.Current until candidate's snapshot lands so overlapping parent keys are never evicted mid-flight.
                                _leasePhase = new JoinFkLeasePhase.InitialLoading(candidate, Retained: init.Current);
                            }

                            break;
                        }

                        case JoinFkLeasePhase.Active active:
                        {
                            if (active.Current is { } current && current.Subset == desiredSubset)
                            {
                                if (active.Revalidating is { } staleRevalidating)
                                {
                                    _leasePhase = new JoinFkLeasePhase.Active(current);
                                    staleRevalidating.Handle.Dispose();
                                }

                                break;
                            }

                            if (active.Revalidating is { } revalidating && revalidating.Subset == desiredSubset)
                            {
                                break;
                            }

                            var candidate = AcquireLeaseUnderGate(desiredSubset, out var alreadyLoaded);
                            var previousRevalidating = active.Revalidating?.Handle;
                            if (alreadyLoaded)
                            {
                                var oldCurrent = active.Current?.Handle;
                                _leasePhase = new JoinFkLeasePhase.Active(candidate);
                                previousRevalidating?.Dispose();
                                oldCurrent?.Dispose();
                                markLoaded = true;
                            }
                            else
                            {
                                _leasePhase = new JoinFkLeasePhase.Active(active.Current, candidate);
                                previousRevalidating?.Dispose();
                            }

                            break;
                        }
                    }
                }
            }

            if (markLoaded)
            {
                _rightStatus.MarkLoaded();
            }
        }

        private JoinSubsetLease AcquireLeaseUnderGate(LiveSubset subset, out bool alreadyLoaded)
        {
            var box = new JoinLeaseHandleBox();
            var handle = _rightTable.AcquireSubsetUnderGate(
                subset,
                onLoaded: () =>
                {
                    var markLoadedNow = false;
                    using (_rightTable.Scope.Enter())
                    {
                        if (_leasePhase is JoinFkLeasePhase.InitialLoading init
                            && ReferenceEquals(init.Current.Handle, box.Handle))
                        {
                            var oldRetained = init.Retained?.Handle;
                            _leasePhase = new JoinFkLeasePhase.Active(init.Current);
                            oldRetained?.Dispose();
                            markLoadedNow = true;
                        }
                        else if (_leasePhase is JoinFkLeasePhase.Active { Revalidating: { } rev } activeNow
                                 && ReferenceEquals(rev.Handle, box.Handle))
                        {
                            var old = activeNow.Current?.Handle;
                            _leasePhase = new JoinFkLeasePhase.Active(rev);
                            old?.Dispose();
                            markLoadedNow = true;
                        }
                    }

                    if (markLoadedNow)
                    {
                        _rightStatus.MarkLoaded();
                    }
                },
                onError: ex =>
                {
                    if (ex is NotSupportedException)
                    {
                        _onTerminalError(ex);
                        return;
                    }

                    _rightStatus.SetLocalError(ex);
                },
                out alreadyLoaded);
            box.Handle = handle;
            return new JoinSubsetLease(handle, subset);
        }

        private static LiveSubset BuildForeignKeySubset(string keyColumn, TRightKey[] keys)
        {
            if (keys.Length > 1)
            {
                Array.Sort(keys, static (a, b) =>
                {
                    try
                    {
                        return Comparer<TRightKey>.Default.Compare(a, b);
                    }
#pragma warning disable CA1031
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        var sa = Convert.ToString(a, CultureInfo.InvariantCulture) ?? string.Empty;
                        var sb = Convert.ToString(b, CultureInfo.InvariantCulture) ?? string.Empty;
                        return string.CompareOrdinal(sa, sb);
                    }
                });
            }

            var boxed = new object[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                boxed[i] = keys[i];
            }

            return new LiveSubset(where: LiveWhereNode.In(keyColumn, boxed));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            IDisposable? current = null;
            IDisposable? revalidating = null;
            using (_rightTable.Scope.Enter())
            {
                switch (_leasePhase)
                {
                    case JoinFkLeasePhase.InitialLoading init:
                        current = init.Current.Handle;
                        revalidating = init.Retained?.Handle;
                        break;
                    case JoinFkLeasePhase.Active active:
                        current = active.Current?.Handle;
                        revalidating = active.Revalidating?.Handle;
                        break;
                }

                _leasePhase = new JoinFkLeasePhase.Stopped();
            }

            revalidating?.Dispose();
            current?.Dispose();
            _tableHold.Dispose();
            _rightStatus.OnSubscriptionRemoved();
        }
    }

    private static LiveStream<TResult, TLeftKey> JoinWithSubsetTable<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        LiveStream<TLeft, TLeftKey> left,
        ILiveSubsetTable<TRight, TRightKey> rightSubset,
        Func<TLeft, (bool HasKey, TRightKey Key)> foreignKey,
        Func<TLeft, Optional<TRight>, TResult> project,
        bool innerOnly)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        if (rightSubset.EqualityKeyColumns is not [var keyColumn])
        {
            LiveSubsetTranslator.ReportUntranslated(
                [new LiveUntranslatedFragment(
                    Expression.Constant(typeof(TRight).Name),
                    $"Primary key of '{typeof(TRight).Name}' cannot be pushed down as an IN (...) subset: {KeyPropertySource.WhyNoList(typeof(TRightKey), rightSubset.EqualityKeyColumns.Count > 0)}")],
                rightSubset.SubsetOptions);
            var fallbackRight = rightSubset.Query();
            return new LiveStream<TResult, TLeftKey>(
                ManyToOneJoin(left.Changes, fallbackRight.Changes, foreignKey, project, innerOnly),
                LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, fallbackRight.Sources));
        }

        var rightStatus = new LiveTableQuery<TRight, TRightKey>.SubsetQueryStatus(rightSubset);
        var changes = ManyToOneJoin(
            left.Changes,
            rightSubset.Connect(),
            foreignKey,
            project,
            innerOnly,
            onTerminalError => new JoinFkPushdownSession<TRight, TRightKey>(rightSubset, keyColumn, rightStatus, onTerminalError),
            left.Sources);

        return new LiveStream<TResult, TLeftKey>(
            changes,
            LiveStream<TResult, TLeftKey>.MergeSources(left.Sources, [rightStatus]));
    }

    private static bool OptionalEquals<T>(Optional<T> a, Optional<T> b, IEqualityComparer<T> comparer)
        where T : notnull
    {
        if (a.HasValue != b.HasValue)
        {
            return false;
        }

        return !a.HasValue || comparer.Equals(a.Value, b.Value);
    }

    private static IObservable<IChangeSet<TResult, TLeftKey>> ManyToOneJoin<TLeft, TLeftKey, TRight, TRightKey, TResult>(
        IObservable<IChangeSet<TLeft, TLeftKey>> left,
        IObservable<IChangeSet<TRight, TRightKey>> right,
        Func<TLeft, (bool HasKey, TRightKey Key)> foreignKey,
        Func<TLeft, Optional<TRight>, TResult> project,
        bool innerOnly,
        Func<Action<Exception>, JoinFkPushdownSession<TRight, TRightKey>>? pushdownFactory = null,
        IReadOnlyList<ILiveStatus>? leftSources = null)
        where TLeft : notnull
        where TLeftKey : notnull
        where TRight : notnull
        where TRightKey : notnull
        where TResult : notnull
    {
        var leftKeyComparer = EqualityComparer<TLeftKey>.Default;
        var rightKeyComparer = EqualityComparer<TRightKey>.Default;

        return Observable.Create<IChangeSet<TResult, TLeftKey>>(observer =>
        {
            var gate = new Lock();
            var lefts = new Dictionary<TLeftKey, (TLeft Row, bool HasFk, TRightKey Fk)>(leftKeyComparer);
            var childrenByParent = new Dictionary<TRightKey, HashSet<TLeftKey>>(rightKeyComparer);
            var rights = new Dictionary<TRightKey, TRight>(rightKeyComparer);
            var emitted = new Dictionary<TLeftKey, TResult>(leftKeyComparer);
            var pendingLeftCounts = new Dictionary<TLeftKey, int>(leftKeyComparer);
            long fkGeneration = 0;
            var leftCompleted = false;
            var rightCompleted = false;
            var stopped = false;
            var unsubscribed = false;
            var draining = false;
            var queue = new Queue<(ChangeSet<TResult, TLeftKey>? Next, Exception? Error, bool Completed)>();
            var subscriptions = new CompositeDisposable();

            bool RemoveReverseLink(TLeftKey leftKey, TRightKey parentKey)
            {
                if (childrenByParent.TryGetValue(parentKey, out var set) && set.Remove(leftKey) && set.Count == 0)
                {
                    childrenByParent.Remove(parentKey);
                    return true;
                }

                return false;
            }

            bool AddReverseLink(TLeftKey leftKey, TRightKey parentKey)
            {
                if (!childrenByParent.TryGetValue(parentKey, out var set))
                {
                    set = new HashSet<TLeftKey>(leftKeyComparer);
                    childrenByParent[parentKey] = set;
                    set.Add(leftKey);
                    return true;
                }

                set.Add(leftKey);
                return false;
            }

            void EmitForChild(ChangeSet<TResult, TLeftKey> output, TLeftKey leftKey, TLeft row, bool hasFk, TRightKey fk)
            {
                TRight? rightRow = default;
                var matched = hasFk && rights.TryGetValue(fk, out rightRow);
                if (innerOnly && !matched)
                {
                    if (emitted.Remove(leftKey, out var previous))
                    {
                        output.Add(new Change<TResult, TLeftKey>(ChangeReason.Remove, leftKey, previous));
                    }

                    return;
                }

                var result = project(row, matched ? Optional.Some(rightRow!) : Optional<TRight>.None);
                if (emitted.TryGetValue(leftKey, out var existing))
                {
                    emitted[leftKey] = result;
                    output.Add(new Change<TResult, TLeftKey>(ChangeReason.Update, leftKey, result, Optional.Some(existing)));
                }
                else
                {
                    emitted[leftKey] = result;
                    output.Add(new Change<TResult, TLeftKey>(ChangeReason.Add, leftKey, result));
                }
            }

            void EnqueueUnderGate(ChangeSet<TResult, TLeftKey>? next, Exception? error, bool completed, out bool shouldDrain)
            {
                queue.Enqueue((next, error, completed));
                if (draining)
                {
                    shouldDrain = false;
                    return;
                }

                draining = true;
                shouldDrain = true;
            }

            void Drain()
            {
                try
                {
                    while (true)
                    {
                        (ChangeSet<TResult, TLeftKey>? Next, Exception? Error, bool Completed) item;
                        lock (gate)
                        {
                            if (unsubscribed || queue.Count == 0)
                            {
                                draining = false;
                                return;
                            }

                            item = queue.Dequeue();
                        }

                        if (item.Error is not null)
                        {
                            subscriptions.Dispose();
                            observer.OnError(item.Error);
                            lock (gate)
                            {
                                queue.Clear();
                                draining = false;
                            }

                            return;
                        }

                        if (item.Completed)
                        {
                            observer.OnCompleted();
                            lock (gate)
                            {
                                queue.Clear();
                                draining = false;
                            }

                            return;
                        }

                        if (item.Next is { Count: > 0 })
                        {
                            observer.OnNext(item.Next);
                        }
                    }
                }
                catch
                {
                    lock (gate)
                    {
                        stopped = true;
                        queue.Clear();
                        draining = false;
                    }

                    subscriptions.Dispose();
                    throw;
                }
            }

            void Fail(Exception error)
            {
                bool shouldDrain;
                lock (gate)
                {
                    if (stopped)
                    {
                        return;
                    }

                    stopped = true;
                    EnqueueUnderGate(null, error, false, out shouldDrain);
                }

                if (shouldDrain)
                {
                    Drain();
                }
            }

            JoinFkPushdownSession<TRight, TRightKey>? pushdown = null;
            if (pushdownFactory is not null)
            {
                pushdown = pushdownFactory(Fail);
                subscriptions.Add(pushdown);
            }

            // Subscribe the right (lookup/parent) side first so synchronous initial replays populate `rights` before
            // `left` replays its rows — avoiding an intermediate unmatched-then-updated double emission on startup.
            subscriptions.Add(right.Subscribe(
                changes =>
                {
                    var shouldDrain = false;
                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        ChangeSet<TResult, TLeftKey>? output = null;
                        try
                        {
                            HashSet<TLeftKey>? affected = null;
                            foreach (var change in changes)
                            {
                                switch (change.Reason)
                                {
                                    case ChangeReason.Add:
                                    case ChangeReason.Update:
                                    case ChangeReason.Refresh:
                                        rights[change.Key] = change.Current;
                                        if (childrenByParent.TryGetValue(change.Key, out var matching))
                                        {
                                            (affected ??= new HashSet<TLeftKey>(leftKeyComparer)).UnionWith(matching);
                                        }

                                        break;

                                    case ChangeReason.Remove:
                                        if (rights.Remove(change.Key) && childrenByParent.TryGetValue(change.Key, out var orphaned))
                                        {
                                            (affected ??= new HashSet<TLeftKey>(leftKeyComparer)).UnionWith(orphaned);
                                        }

                                        break;

                                    default:
                                        break;
                                }
                            }

                            if (affected is not null)
                            {
                                foreach (var leftKey in affected)
                                {
                                    if (pendingLeftCounts.ContainsKey(leftKey))
                                    {
                                        continue;
                                    }

                                    if (lefts.TryGetValue(leftKey, out var entry))
                                    {
                                        output ??= new ChangeSet<TResult, TLeftKey>();
                                        EmitForChild(output, leftKey, entry.Row, entry.HasFk, entry.Fk);
                                    }
                                }
                            }

                            if (output is { Count: > 0 })
                            {
                                EnqueueUnderGate(output, null, false, out shouldDrain);
                            }
                        }
                        catch (Exception ex)
                        {
                            stopped = true;
                            EnqueueUnderGate(null, ex, false, out shouldDrain);
                        }
                    }

                    if (shouldDrain)
                    {
                        Drain();
                    }
                },
                Fail,
                () =>
                {
                    var shouldDrain = false;
                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        rightCompleted = true;
                        if (leftCompleted)
                        {
                            stopped = true;
                            EnqueueUnderGate(null, null, true, out shouldDrain);
                        }
                    }

                    if (shouldDrain)
                    {
                        Drain();
                    }
                }));

            subscriptions.Add(left.Subscribe(
                changes =>
                {
                    var shouldDrain = false;
                    var needsFkPushdown = false;
                    long pushdownGen = 0;
                    TRightKey[]? snapshotFks = null;
                    List<TLeftKey>? deferredKeys = null;

                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        ChangeSet<TResult, TLeftKey>? output = null;
                        try
                        {
                            if (pushdown is null)
                            {
                                foreach (var change in changes)
                                {
                                    switch (change.Reason)
                                    {
                                        case ChangeReason.Add:
                                        case ChangeReason.Update:
                                        case ChangeReason.Refresh:
                                            var (hasFk, fk) = foreignKey(change.Current);
                                            if (lefts.TryGetValue(change.Key, out var prevLeft))
                                            {
                                                if (prevLeft.HasFk && (!hasFk || !rightKeyComparer.Equals(prevLeft.Fk, fk)))
                                                {
                                                    RemoveReverseLink(change.Key, prevLeft.Fk);
                                                }

                                                if (hasFk && (!prevLeft.HasFk || !rightKeyComparer.Equals(prevLeft.Fk, fk)))
                                                {
                                                    AddReverseLink(change.Key, fk);
                                                }
                                            }
                                            else if (hasFk)
                                            {
                                                AddReverseLink(change.Key, fk);
                                            }

                                            lefts[change.Key] = (change.Current, hasFk, fk);
                                            output ??= new ChangeSet<TResult, TLeftKey>();
                                            EmitForChild(output, change.Key, change.Current, hasFk, fk);
                                            break;

                                        case ChangeReason.Remove:
                                            if (lefts.Remove(change.Key, out var removedLeft))
                                            {
                                                if (removedLeft.HasFk)
                                                {
                                                    RemoveReverseLink(change.Key, removedLeft.Fk);
                                                }

                                                if (emitted.Remove(change.Key, out var removedResult))
                                                {
                                                    output ??= new ChangeSet<TResult, TLeftKey>();
                                                    output.Add(new Change<TResult, TLeftKey>(ChangeReason.Remove, change.Key, removedResult));
                                                }
                                            }

                                            break;

                                        default:
                                            break;
                                    }
                                }
                            }
                            else
                            {
                                var fkSetChanged = false;
                                var batchKeys = new List<TLeftKey>();
                                var seenKeys = new HashSet<TLeftKey>(leftKeyComparer);
                                foreach (var change in changes)
                                {
                                    switch (change.Reason)
                                    {
                                        case ChangeReason.Add:
                                        case ChangeReason.Update:
                                        case ChangeReason.Refresh:
                                            var (hasFk, fk) = foreignKey(change.Current);
                                            if (lefts.TryGetValue(change.Key, out var prevLeft))
                                            {
                                                if (prevLeft.HasFk && (!hasFk || !rightKeyComparer.Equals(prevLeft.Fk, fk)))
                                                {
                                                    fkSetChanged |= RemoveReverseLink(change.Key, prevLeft.Fk);
                                                }

                                                if (hasFk && (!prevLeft.HasFk || !rightKeyComparer.Equals(prevLeft.Fk, fk)))
                                                {
                                                    fkSetChanged |= AddReverseLink(change.Key, fk);
                                                }
                                            }
                                            else if (hasFk)
                                            {
                                                fkSetChanged |= AddReverseLink(change.Key, fk);
                                            }

                                            lefts[change.Key] = (change.Current, hasFk, fk);
                                            if (seenKeys.Add(change.Key))
                                            {
                                                batchKeys.Add(change.Key);
                                            }

                                            break;

                                        case ChangeReason.Remove:
                                            if (lefts.Remove(change.Key, out var removedLeft))
                                            {
                                                if (removedLeft.HasFk)
                                                {
                                                    fkSetChanged |= RemoveReverseLink(change.Key, removedLeft.Fk);
                                                }

                                                if (seenKeys.Add(change.Key))
                                                {
                                                    batchKeys.Add(change.Key);
                                                }
                                            }

                                            break;

                                        default:
                                            break;
                                    }
                                }

                                if (fkSetChanged)
                                {
                                    needsFkPushdown = true;
                                    pushdownGen = ++fkGeneration;
                                    snapshotFks = childrenByParent.Count > 0 ? [.. childrenByParent.Keys] : null;
                                    deferredKeys = batchKeys;
                                    foreach (var k in batchKeys)
                                    {
                                        pendingLeftCounts[k] = pendingLeftCounts.GetValueOrDefault(k) + 1;
                                    }
                                }
                                else
                                {
                                    foreach (var k in batchKeys)
                                    {
                                        if (pendingLeftCounts.ContainsKey(k))
                                        {
                                            continue;
                                        }

                                        if (lefts.TryGetValue(k, out var curLeft))
                                        {
                                            output ??= new ChangeSet<TResult, TLeftKey>();
                                            EmitForChild(output, k, curLeft.Row, curLeft.HasFk, curLeft.Fk);
                                        }
                                        else if (emitted.Remove(k, out var removedResult))
                                        {
                                            output ??= new ChangeSet<TResult, TLeftKey>();
                                            output.Add(new Change<TResult, TLeftKey>(ChangeReason.Remove, k, removedResult));
                                        }
                                    }
                                }
                            }

                            if (output is { Count: > 0 })
                            {
                                EnqueueUnderGate(output, null, false, out shouldDrain);
                            }
                        }
                        catch (Exception ex)
                        {
                            if (deferredKeys is not null)
                            {
                                foreach (var k in deferredKeys)
                                {
                                    if (pendingLeftCounts.TryGetValue(k, out var c) && c > 1)
                                    {
                                        pendingLeftCounts[k] = c - 1;
                                    }
                                    else
                                    {
                                        pendingLeftCounts.Remove(k);
                                    }
                                }
                            }

                            needsFkPushdown = false;
                            stopped = true;
                            EnqueueUnderGate(null, ex, false, out shouldDrain);
                        }
                    }

                    if (needsFkPushdown)
                    {
                        try
                        {
                            pushdown!.UpdateForeignKeys(pushdownGen, snapshotFks);
                        }
                        catch (Exception ex)
                        {
                            Fail(ex);
                            return;
                        }

                        lock (gate)
                        {
                            if (stopped)
                            {
                                return;
                            }

                            ChangeSet<TResult, TLeftKey>? output = null;
                            try
                            {
                                foreach (var k in deferredKeys!)
                                {
                                    if (!pendingLeftCounts.TryGetValue(k, out var count))
                                    {
                                        continue;
                                    }

                                    if (count > 1)
                                    {
                                        pendingLeftCounts[k] = count - 1;
                                        continue;
                                    }

                                    pendingLeftCounts.Remove(k);
                                    if (lefts.TryGetValue(k, out var curLeft))
                                    {
                                        output ??= new ChangeSet<TResult, TLeftKey>();
                                        EmitForChild(output, k, curLeft.Row, curLeft.HasFk, curLeft.Fk);
                                    }
                                    else if (emitted.Remove(k, out var removedResult))
                                    {
                                        output ??= new ChangeSet<TResult, TLeftKey>();
                                        output.Add(new Change<TResult, TLeftKey>(ChangeReason.Remove, k, removedResult));
                                    }
                                }

                                if (output is { Count: > 0 })
                                {
                                    EnqueueUnderGate(output, null, false, out shouldDrain);
                                }
                            }
                            catch (Exception ex)
                            {
                                stopped = true;
                                EnqueueUnderGate(null, ex, false, out shouldDrain);
                            }
                        }
                    }

                    if (shouldDrain)
                    {
                        Drain();
                    }
                },
                Fail,
                () =>
                {
                    var shouldDrain = false;
                    lock (gate)
                    {
                        if (stopped)
                        {
                            return;
                        }

                        leftCompleted = true;
                        if (rightCompleted)
                        {
                            stopped = true;
                            EnqueueUnderGate(null, null, true, out shouldDrain);
                        }
                    }

                    if (shouldDrain)
                    {
                        Drain();
                    }
                }));

            if (pushdown is not null)
            {
                var leftAllSyncedObservable = leftSources is null or { Count: 0 }
                    ? Observable.Return(true)
                    : leftSources.Count == 1
                        ? leftSources[0].IsSyncedChanged
                        : leftSources.Select(static s => s.IsSyncedChanged).CombineLatest(static list => list.All(static x => x)).DistinctUntilChanged();

                subscriptions.Add(leftAllSyncedObservable.Subscribe(
                    allSynced =>
                    {
                        long gen;
                        TRightKey[]? currentFks;
                        lock (gate)
                        {
                            if (stopped)
                            {
                                return;
                            }

                            gen = fkGeneration;
                            currentFks = childrenByParent.Count > 0 ? [.. childrenByParent.Keys] : null;
                        }

                        pushdown.SetLeftSourcesSynced(allSynced, gen, currentFks);
                    },
                    Fail));
            }

            return Disposable.Create(() =>
            {
                lock (gate)
                {
                    stopped = true;
                    unsubscribed = true;
                    queue.Clear();
                }

                subscriptions.Dispose();
            });
        });
    }
}
