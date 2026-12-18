using System.Linq.Expressions;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using DynamicData;

namespace LiveSet;

/// <summary>
/// A source-tracked query rooted directly at an <see cref="ILiveTable{TRow, TKey}"/>, supporting expression-tree pushdown
/// (<c>Where</c>, <c>OrderBy</c>, <c>ThenBy</c>, <c>Limit</c>, <c>Offset</c>) into a <see cref="LiveSubset"/> for
/// <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/> tables while always enforcing the full C#
/// predicate, ordering, and slice in memory.
/// </summary>
/// <typeparam name="TRow">The table's row type.</typeparam>
/// <typeparam name="TKey">The table's key type.</typeparam>
public sealed class LiveTableQuery<TRow, TKey> : LiveStream<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly ILiveTable<TRow, TKey> _table;
    private readonly PreparedPredicate<TRow>? _where;
    private readonly Func<TRow, bool>? _inMemoryFilter;
    private readonly IObservable<Func<TRow, bool>>? _reactiveInMemoryFilter;
    private readonly IReadOnlyList<OrderSpec> _orders;
    private readonly int? _limit;
    private readonly int? _offset;

    internal LiveTableQuery(
        ILiveTable<TRow, TKey> table,
        PreparedPredicate<TRow>? where = null,
        Func<TRow, bool>? inMemoryFilter = null,
        IObservable<Func<TRow, bool>>? reactiveInMemoryFilter = null,
        IReadOnlyList<OrderSpec>? orders = null,
        int? limit = null,
        int? offset = null)
        : base(Observable.Empty<IChangeSet<TRow, TKey>>(), [table], BuildComparer(orders))
    {
        _table = table;
        _where = where;
        _inMemoryFilter = inMemoryFilter;
        _reactiveInMemoryFilter = reactiveInMemoryFilter;
        _orders = orders ?? [];
        _limit = limit;
        _offset = offset;

        if (_table is ILiveSubsetTable<TRow, TKey> subsetTable)
        {
            ValidateInitialTranslationIfPossible(subsetTable);
            if (subsetTable.SyncMode != LiveSyncMode.Eager)
            {
                var queryStatus = new SubsetQueryStatus(subsetTable);
                Sources = [queryStatus];
                Changes = Observable.Create<IChangeSet<TRow, TKey>>(observer => SubscribeSubsetPipeline(subsetTable, queryStatus, observer));
                return;
            }
        }

        Sources = [_table];
        Changes = BuildEagerPipeline();
    }

    /// <summary>Adds a conjunctive (<c>&amp;&amp;</c>) filter expression to this table query.</summary>
    public LiveTableQuery<TRow, TKey> Where(Expression<Func<TRow, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var nextWhere = _where is null ? PreparedPredicate<TRow>.From(predicate) : _where.And(predicate);
        return new LiveTableQuery<TRow, TKey>(_table, nextWhere, _inMemoryFilter, _reactiveInMemoryFilter, _orders, _limit, _offset);
    }

    /// <summary>Orders the query ascending by <paramref name="keySelector"/> (replacing any previous primary sort).</summary>
    public LiveTableQuery<TRow, TKey> OrderBy<TProp>(Expression<Func<TRow, TProp>> keySelector, IComparer<TProp>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return WithOrders([CreateOrderSpec(keySelector, LiveSortDirection.Ascending, comparer)]);
    }

    /// <summary>Orders the query descending by <paramref name="keySelector"/> (replacing any previous primary sort).</summary>
    public LiveTableQuery<TRow, TKey> OrderByDescending<TProp>(Expression<Func<TRow, TProp>> keySelector, IComparer<TProp>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return WithOrders([CreateOrderSpec(keySelector, LiveSortDirection.Descending, comparer)]);
    }

    /// <summary>Appends a secondary ascending sort key to this ordered query.</summary>
    public LiveTableQuery<TRow, TKey> ThenBy<TProp>(Expression<Func<TRow, TProp>> keySelector, IComparer<TProp>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return WithOrders([.. _orders, CreateOrderSpec(keySelector, LiveSortDirection.Ascending, comparer)]);
    }

    /// <summary>Appends a secondary descending sort key to this ordered query.</summary>
    public LiveTableQuery<TRow, TKey> ThenByDescending<TProp>(Expression<Func<TRow, TProp>> keySelector, IComparer<TProp>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return WithOrders([.. _orders, CreateOrderSpec(keySelector, LiveSortDirection.Descending, comparer)]);
    }

    /// <summary>Limits the query to the top <paramref name="count"/> rows.</summary>
    public LiveTableQuery<TRow, TKey> Limit(int count)
    {
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Query limit must be positive.");
        }

        return new LiveTableQuery<TRow, TKey>(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, _orders, count, _offset);
    }

    /// <summary>LINQ alias for <see cref="Limit"/>: limits the query to the top <paramref name="count"/> rows.</summary>
    public LiveTableQuery<TRow, TKey> Take(int count) => Limit(count);

    /// <summary>Skips the first <paramref name="count"/> ordered rows.</summary>
    public LiveTableQuery<TRow, TKey> Offset(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Query offset cannot be negative.");
        }

        return new LiveTableQuery<TRow, TKey>(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, _orders, _limit, count == 0 ? null : count);
    }

    /// <summary>LINQ alias for <see cref="Offset"/>: skips the first <paramref name="count"/> ordered rows.</summary>
    public LiveTableQuery<TRow, TKey> Skip(int count) => Offset(count);

    /// <summary>
    /// Translates this query's current parameter snapshot into the normalized <see cref="LiveSubset"/> IR that would be
    /// sent to an <see cref="ILiveSubsetLoader{TRow, TKey}"/>.
    /// </summary>
    public LiveSubset TranslateCurrentSubset()
    {
        var resolver = _table is ILiveSubsetTable<TRow, TKey> st ? st.ColumnResolver : LiveColumnResolver<TRow>.Default;
        var options = _table is ILiveSubsetTable<TRow, TKey> stOpt ? stOpt.SubsetOptions : null;
        var snap = _where is { CanCaptureInitialSynchronously: true } ? _where.CaptureInitialSnapshot() : [];
        return BuildSubsetAndFilter(snap, _inMemoryFilter, resolver, options).Subset;
    }

    private LiveTableQuery<TRow, TKey> WithOrders(IReadOnlyList<OrderSpec> orders) =>
        new(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, orders, _limit, _offset);

    private OrderSpec CreateOrderSpec<TProp>(
        Expression<Func<TRow, TProp>> keySelector,
        LiveSortDirection direction,
        IComparer<TProp>? comparer)
    {
        var compiled = keySelector.Compile();
        var resolver = _table is ILiveSubsetTable<TRow, TKey> st ? st.ColumnResolver : LiveColumnResolver<TRow>.Default;
        var hasCustomComparer = comparer is not null
            && !ReferenceEquals(comparer, Comparer<TProp>.Default);

        LiveSubsetTranslator.TryTranslateOrderClause(
            keySelector,
            direction,
            hasCustomComparer,
            resolver,
            out var clause,
            out var untranslated);

        Func<LiveOrder<TRow>?, LiveOrder<TRow>> apply = prev =>
        {
            if (prev is null)
            {
                return direction == LiveSortDirection.Descending
                    ? LiveOrder.ByDescending(compiled, comparer)
                    : LiveOrder.By(compiled, comparer);
            }

            return direction == LiveSortDirection.Descending
                ? prev.ThenByDescending(compiled, comparer)
                : prev.ThenBy(compiled, comparer);
        };

        return new OrderSpec(clause, untranslated, apply);
    }

    private static LiveOrder<TRow>? BuildComparer(IReadOnlyList<OrderSpec>? orders)
    {
        if (orders is not { Count: > 0 })
        {
            return null;
        }

        LiveOrder<TRow>? built = null;
        for (var i = 0; i < orders.Count; i++)
        {
            built = orders[i].ApplyComparer(built);
        }

        return built;
    }

    private void ValidateInitialTranslationIfPossible(ILiveSubsetTable<TRow, TKey> subsetTable)
    {
        var options = subsetTable.SubsetOptions;
        if (!options.Strict && options.OnUntranslated is null)
        {
            return;
        }

        // Only validate synchronously on construction when all parameters are synchronously readable (constants or ReactiveVars).
        if (_where is not null && !_where.CanCaptureInitialSynchronously)
        {
            return;
        }

        var snap = _where is not null ? _where.CaptureInitialSnapshot() : [];
        _ = BuildSubsetAndFilter(snap, _inMemoryFilter, subsetTable.ColumnResolver, options);
    }

    private (LiveSubset Subset, Func<TRow, bool>? Filter) BuildSubsetAndFilter(
        object?[] snapshot,
        Func<TRow, bool>? extraFilter,
        LiveColumnResolver<TRow> resolver,
        LiveSubsetOptions? options,
        int overlayKeyCount = 0)
    {
        LiveWhereNode? whereNode = null;
        Func<TRow, bool>? wherePred = null;
        var hasClientVisibility = _table is ILiveSubsetTable<TRow, TKey> { HasClientVisibilityFilter: true };
        var whereWasBroadened = hasClientVisibility || _inMemoryFilter is not null || _reactiveInMemoryFilter is not null;

        if (_where is not null)
        {
            var bound = _where.Bind(snapshot, resolver, options);
            whereNode = bound.Where;
            wherePred = bound.Predicate;
            if (bound.Untranslated.Count > 0)
            {
                whereWasBroadened = true;
            }
        }

        Func<TRow, bool>? combinedFilter;
        if (wherePred is not null && extraFilter is not null)
        {
            combinedFilter = row => wherePred(row) && extraFilter(row);
        }
        else
        {
            combinedFilter = wherePred ?? extraFilter;
        }

        // If an in-memory-only `.Filter(...)` was used without `.Where(...)`, whereNode stays null (LiveSubset.All),
        // without triggering strict mode (since `.Filter(...)` is explicitly client-side).
        List<LiveUntranslatedFragment>? orderUntranslated = null;
        List<LiveOrderClause>? pushedOrders = null;
        var allOrdersPushable = true;

        for (var i = 0; i < _orders.Count; i++)
        {
            var spec = _orders[i];
            if (spec.PushdownClause is not null)
            {
                (pushedOrders ??= []).Add(spec.PushdownClause);
            }
            else
            {
                allOrdersPushable = false;
                if (spec.Untranslated is not null)
                {
                    (orderUntranslated ??= []).Add(spec.Untranslated);
                }
            }
        }

        if (orderUntranslated is not null)
        {
            LiveSubsetTranslator.ReportUntranslated(orderUntranslated, options);
        }

        // Conservative slicing rule: only push Limit/Offset to the server when EVERY Where and OrderBy/ThenBy clause
        // was translated faithfully without broadening AND the table's primary key maps to a database-orderable column
        // for deterministic tie-breaking matching SliceWindow. Otherwise server-side Top-N could truncate rows before
        // client-side filtering or break equal sort-key ties differently from Comparer<TKey>.Default.
        var keyColumn = _table is ILiveSubsetTable<TRow, TKey> kt ? kt.KeyColumn : null;
        var hasSlice = _limit is not null || _offset is > 0;
        var canPushSlice = allOrdersPushable && !whereWasBroadened && (!hasSlice || keyColumn is not null);
        if (canPushSlice && hasSlice && keyColumn is not null)
        {
            var alreadyIncludesKey = false;
            if (pushedOrders is not null)
            {
                for (var i = 0; i < pushedOrders.Count; i++)
                {
                    if (string.Equals(pushedOrders[i].Column, keyColumn, StringComparison.Ordinal))
                    {
                        alreadyIncludesKey = true;
                        break;
                    }
                }
            }

            if (!alreadyIncludesKey)
            {
                (pushedOrders ??= []).Add(new LiveOrderClause(keyColumn, LiveSortDirection.Ascending));
            }
        }

        var pushOrder = allOrdersPushable ? pushedOrders : null;
        int? pushLimit;
        int? pushOffset;
        if (!canPushSlice)
        {
            pushLimit = null;
            pushOffset = null;
        }
        else if (hasSlice && overlayKeyCount > 0)
        {
            // While P optimistic mutations are active on this table, at most P untouched server rows can be displaced
            // from the (Offset, Limit) window. Locally widen to the contiguous prefix [0 .. Offset + Limit + P) so
            // pending deletes, sort-key demotions, and inserts backfill immediately in memory, reverting to the tight
            // (Offset, Limit) slice once pending mutations settle.
            if (_limit is { } lim)
            {
                var widened = (long)(_offset ?? 0) + lim + overlayKeyCount;
                pushLimit = widened <= int.MaxValue ? (int)widened : null;
            }
            else
            {
                pushLimit = null;
            }

            pushOffset = null;
        }
        else
        {
            pushLimit = _limit;
            pushOffset = _offset;
        }

        return (new LiveSubset(whereNode, pushOrder, pushLimit, pushOffset), combinedFilter);
    }

    private IObservable<IChangeSet<TRow, TKey>> BuildEagerPipeline()
    {
        var stream = _table.Connect();
        var resolver = _table is ILiveSubsetTable<TRow, TKey> st ? st.ColumnResolver : LiveColumnResolver<TRow>.Default;
        var options = _table is ILiveSubsetTable<TRow, TKey> stOpt ? stOpt.SubsetOptions : null;

        if (_where is not null)
        {
            if (!_where.IsReactive)
            {
                var bound = _where.Bind([], resolver, reportAlreadyDone(options));
                stream = stream.Filter(bound.Predicate);
            }
            else
            {
                var first = _where.CanCaptureInitialSynchronously;
                stream = stream.Filter(_where.ObserveParameters().Select(snap =>
                {
                    var opt = first ? null : options;
                    first = false;
                    return _where.Bind(snap, resolver, opt).Predicate;
                }));
            }
        }

        if (_inMemoryFilter is not null)
        {
            stream = stream.Filter(_inMemoryFilter);
        }

        if (_reactiveInMemoryFilter is not null)
        {
            stream = stream.Filter(_reactiveInMemoryFilter);
        }

        if (_limit is not null || _offset is > 0)
        {
            var keySelector = _table is ILiveSubsetTable<TRow, TKey> ks ? ks.KeySelector : null;
            var rowComparer = _table is ILiveSubsetTable<TRow, TKey> rc ? rc.RowComparer : EqualityComparer<TRow>.Default;
            stream = ApplyWindowOperator(stream, Order, _offset ?? 0, _limit, keySelector, rowComparer);
        }

        return stream;

        // Avoid double-reporting OnUntranslated on the initial static bind when ValidateInitialTranslationIfPossible already ran.
        static LiveSubsetOptions? reportAlreadyDone(LiveSubsetOptions? opt) =>
            opt is { Strict: true } ? new LiveSubsetOptions { Strict = true } : null;
    }

    private IDisposable SubscribeSubsetPipeline(
        ILiveSubsetTable<TRow, TKey> table,
        SubsetQueryStatus queryStatus,
        IObserver<IChangeSet<TRow, TKey>> observer)
    {
        var hold = table.HoldTable();
        var scope = table.Scope;
        var keyComparer = EqualityComparer<TKey>.Default;
        var rowComparer = table.RowComparer;
        var keySelector = table.KeySelector;
        var resolver = table.ColumnResolver;
        var options = table.SubsetOptions;
        var hasWindow = _limit is not null || _offset is > 0;

        var deliveryLock = new Lock();
        var queue = new Queue<(ChangeSet<TRow, TKey>? Changes, Exception? Error, bool Completed)>();
        var delivering = false;
        var deliveringThreadId = 0;
        var stopped = false;

        var upstreamRows = new Dictionary<TKey, TRow>(keyComparer);
        var emitted = new Dictionary<TKey, TRow>(keyComparer);

        IDisposable? rowsSub = null;
        IDisposable? overlaySub = null;
        IDisposable? paramsSub = null;
        IDisposable? activeLease = null;
        LiveSubset? activeSubset = null;
        Func<TRow, bool>? activeFilter = null;
        var hasActiveFilter = false;

        object?[]? lastParamSnapshot = null;
        Func<TRow, bool>? lastDynamicFilter = null;
        var hasParamState = false;

        IDisposable? pendingLease = null;
        LiveSubset? pendingSubset = null;
        Func<TRow, bool>? pendingFilter = null;

        var initialLoadDone = false;
        var skipInitialReport = _where is null || _where.CanCaptureInitialSynchronously;

        queryStatus.OnSubscriptionAdded();

        void EnqueueChanges(ChangeSet<TRow, TKey> cs)
        {
            lock (deliveryLock)
            {
                if (!stopped)
                {
                    queue.Enqueue((cs, null, false));
                }
            }
        }

        void EnqueueError(Exception ex)
        {
            queryStatus.SetLocalError(ex);
            lock (deliveryLock)
            {
                if (!stopped)
                {
                    queue.Enqueue((null, ex, false));
                }
            }
        }

        void EnqueueCompleted()
        {
            lock (deliveryLock)
            {
                if (!stopped)
                {
                    queue.Enqueue((null, null, true));
                }
            }
        }

        void ReconcileUnderGate()
        {
            if (Volatile.Read(ref stopped) || !hasActiveFilter)
            {
                return;
            }

            Dictionary<TKey, TRow> target;
            if (!hasWindow)
            {
                target = new Dictionary<TKey, TRow>(keyComparer);
                foreach (var (k, row) in upstreamRows)
                {
                    if (activeFilter is null || activeFilter(row))
                    {
                        target[k] = row;
                    }
                }
            }
            else
            {
                var retained = (!table.IsEagerSyncedUnderGate && activeSubset?.Offset is > 0)
                    ? table.GetSubsetRetainedKeysUnderGate(activeSubset!)
                    : null;
                var serverAppliedOffset = retained is not null;
                var matching = new List<(TKey Key, TRow Row)>();
                foreach (var (k, row) in upstreamRows)
                {
                    if (retained is not null && !retained.Contains(k))
                    {
                        continue;
                    }

                    if (activeFilter is null || activeFilter(row))
                    {
                        matching.Add((k, row));
                    }
                }

                var effectiveOffset = serverAppliedOffset ? 0 : (_offset ?? 0);
                target = SliceWindow(matching, Order, effectiveOffset, _limit, keyComparer);
            }

            var diff = DiffSnapshots(emitted, target, rowComparer);
            if (diff is { Count: > 0 })
            {
                EnqueueChanges(diff);
            }
        }

        void Drain()
        {
            var currentThread = Environment.CurrentManagedThreadId;
            var isRootDrain = false;
            lock (deliveryLock)
            {
                if (stopped || queue.Count == 0)
                {
                    return;
                }

                if (delivering)
                {
                    if (deliveringThreadId != currentThread)
                    {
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
                    lock (deliveryLock)
                    {
                        if (stopped || queue.Count == 0)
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
                            stopped = true;
                            terminal = true;
                            queue.Clear();
                        }
                    }

                    if (terminal)
                    {
                        CleanupSubscriptions();
                        if (item.Error is not null)
                        {
                            observer.OnError(item.Error);
                        }
                        else
                        {
                            observer.OnCompleted();
                        }

                        return;
                    }

                    if (item.Changes is { Count: > 0 })
                    {
                        observer.OnNext(item.Changes);
                    }
                }
            }
            finally
            {
                if (isRootDrain)
                {
                    lock (deliveryLock)
                    {
                        delivering = false;
                        deliveringThreadId = 0;
                    }
                }
            }
        }

        void OnTerminalError(Exception ex)
        {
            using (scope.Enter())
            {
                EnqueueError(ex);
                Drain();
            }
        }

        void OnSubsetError(Exception ex)
        {
            // Surface on queryStatus (and table.Error) without tearing down Rx observer unless strict translation failed.
            queryStatus.SetLocalError(ex);
        }

        void ApplyParameterState(object?[] snap, Func<TRow, bool>? dynamicFilter, bool isOverlayRefresh = false)
        {
            using (scope.Enter())
            {
                if (Volatile.Read(ref stopped))
                {
                    return;
                }

                lastParamSnapshot = snap;
                lastDynamicFilter = dynamicFilter;
                hasParamState = true;

                LiveSubset nextSubset;
                Func<TRow, bool>? nextFilter;
                try
                {
                    LiveSubsetOptions? opt;
                    if (isOverlayRefresh)
                    {
                        opt = null;
                    }
                    else
                    {
                        opt = skipInitialReport ? (options.Strict ? new LiveSubsetOptions { Strict = true } : null) : options;
                        skipInitialReport = false;
                    }

                    var overlayCount = hasWindow ? table.ActiveOverlayKeyCountUnderGate : 0;
                    (nextSubset, nextFilter) = BuildSubsetAndFilter(snap, dynamicFilter, resolver, opt, overlayCount);
                }
                catch (Exception ex)
                {
                    EnqueueError(ex);
                    goto DrainAfterGate;
                }

                // Cancel any superseded in-flight pending lease.
                if (pendingLease is { } superseded)
                {
                    pendingLease = null;
                    pendingSubset = null;
                    pendingFilter = null;
                    superseded.Dispose();
                }

                if (!initialLoadDone)
                {
                    var prev = activeLease;
                    activeLease = null;
                    prev?.Dispose();

                    activeSubset = nextSubset;
                    activeFilter = nextFilter;
                    hasActiveFilter = true;

                    IDisposable? acquired = null;
                    acquired = table.AcquireSubsetUnderGate(
                        nextSubset,
                        nextFilter,
                        onLoaded: () =>
                        {
                            using (scope.Enter())
                            {
                                if (Volatile.Read(ref stopped) || (acquired is not null && !ReferenceEquals(activeLease, acquired)))
                                {
                                    return;
                                }

                                initialLoadDone = true;
                                ReconcileUnderGate();
                                Drain();
                            }

                            queryStatus.MarkLoaded();
                        },
                        onError: OnSubsetError,
                        out var alreadyLoaded);

                    activeLease = acquired;
                    ReconcileUnderGate();
                    if (alreadyLoaded)
                    {
                        initialLoadDone = true;
                    }
                }
                else if (Equals(nextSubset, activeSubset))
                {
                    activeFilter = nextFilter;
                    hasActiveFilter = true;
                    ReconcileUnderGate();
                }
                else
                {
                    // Stale-while-revalidate: keep activeLease and activeFilter displayed while nextSubset loads!
                    IDisposable? candidate = null;
                    var capturedSubset = nextSubset;
                    var capturedFilter = nextFilter;
                    candidate = table.AcquireSubsetUnderGate(
                        capturedSubset,
                        capturedFilter,
                        onLoaded: () =>
                        {
                            using (scope.Enter())
                            {
                                if (Volatile.Read(ref stopped) || candidate is null)
                                {
                                    return;
                                }

                                if (ReferenceEquals(pendingLease, candidate))
                                {
                                    var old = activeLease;
                                    activeLease = candidate;
                                    activeSubset = pendingSubset;
                                    activeFilter = pendingFilter;
                                    hasActiveFilter = true;
                                    pendingLease = null;
                                    pendingSubset = null;
                                    pendingFilter = null;

                                    ReconcileUnderGate();
                                    old?.Dispose();
                                }
                                else if (ReferenceEquals(activeLease, candidate))
                                {
                                    ReconcileUnderGate();
                                }
                                else
                                {
                                    return;
                                }

                                Drain();
                            }
                        },
                        onError: OnSubsetError,
                        out var alreadyLoaded);

                    if (alreadyLoaded)
                    {
                        var old = activeLease;
                        activeLease = candidate;
                        activeSubset = capturedSubset;
                        activeFilter = capturedFilter;
                        hasActiveFilter = true;
                        ReconcileUnderGate();
                        old?.Dispose();
                    }
                    else
                    {
                        pendingLease = candidate;
                        pendingSubset = capturedSubset;
                        pendingFilter = capturedFilter;
                    }
                }

            DrainAfterGate:
                Drain();
            }

            if (initialLoadDone)
            {
                queryStatus.MarkLoaded();
            }
        }

        void CleanupSubscriptions()
        {
            paramsSub?.Dispose();
            paramsSub = null;
            overlaySub?.Dispose();
            overlaySub = null;
            rowsSub?.Dispose();
            rowsSub = null;

            IDisposable? p;
            IDisposable? a;
            using (scope.Enter())
            {
                p = pendingLease;
                pendingLease = null;
                a = activeLease;
                activeLease = null;
                upstreamRows.Clear();
                emitted.Clear();
            }

            p?.Dispose();
            a?.Dispose();
            hold.Dispose();
            queryStatus.OnSubscriptionRemoved();
        }

        try
        {
            using (scope.Enter())
            {
                rowsSub = table.SubscribeEffectiveRowsUnderGate(new RowsObserver(
                    changes =>
                    {
                        using (scope.Enter())
                        {
                            if (Volatile.Read(ref stopped))
                            {
                                return;
                            }

                            foreach (var c in changes)
                            {
                                if (c.Reason == ChangeReason.Remove)
                                {
                                    upstreamRows.Remove(c.Key);
                                }
                                else
                                {
                                    upstreamRows[c.Key] = c.Current;
                                }
                            }

                            ReconcileUnderGate();
                            Drain();
                        }
                    },
                    OnTerminalError,
                    () =>
                    {
                        using (scope.Enter())
                        {
                            EnqueueCompleted();
                            Drain();
                        }
                    }));

                if (hasWindow)
                {
                    overlaySub = table.SubscribeOverlayKeyCountUnderGate(_ =>
                    {
                        if (hasParamState && !Volatile.Read(ref stopped))
                        {
                            ApplyParameterState(lastParamSnapshot!, lastDynamicFilter, isOverlayRefresh: true);
                        }
                    });
                }
            }

            if (_where is not null && _reactiveInMemoryFilter is not null)
            {
                paramsSub = _where.ObserveParameters()
                    .CombineLatest(_reactiveInMemoryFilter, (snap, rf) =>
                    {
                        var combined = _inMemoryFilter is null ? rf : row => _inMemoryFilter(row) && rf(row);
                        return (snap, (Func<TRow, bool>?)combined);
                    })
                    .Subscribe(pair => ApplyParameterState(pair.snap, pair.Item2), OnTerminalError);
            }
            else if (_where is not null)
            {
                paramsSub = _where.ObserveParameters()
                    .Subscribe(snap => ApplyParameterState(snap, _inMemoryFilter), OnTerminalError);
            }
            else if (_reactiveInMemoryFilter is not null)
            {
                paramsSub = _reactiveInMemoryFilter
                    .Subscribe(
                        rf =>
                        {
                            var combined = _inMemoryFilter is null ? rf : row => _inMemoryFilter(row) && rf(row);
                            ApplyParameterState([], combined);
                        },
                        OnTerminalError);
            }
            else
            {
                ApplyParameterState([], _inMemoryFilter);
            }
        }
        catch
        {
            lock (deliveryLock)
            {
                stopped = true;
                queue.Clear();
            }

            CleanupSubscriptions();
            throw;
        }

        return Disposable.Create(() =>
        {
            lock (deliveryLock)
            {
                if (stopped)
                {
                    return;
                }

                stopped = true;
                queue.Clear();
            }

            CleanupSubscriptions();
        });
    }

    private static Dictionary<TKey, TRow> SliceWindow(
        List<(TKey Key, TRow Row)> items,
        IComparer<TRow>? order,
        int offset,
        int? limit,
        EqualityComparer<TKey> keyComparer)
    {
        if (items.Count == 0 || offset >= items.Count)
        {
            return new Dictionary<TKey, TRow>(keyComparer);
        }

        var keyTieBreaker = Comparer<TKey>.Default;
        items.Sort((a, b) =>
        {
            var c = order?.Compare(a.Row, b.Row) ?? 0;
            if (c != 0)
            {
                return c;
            }

            try
            {
                return keyTieBreaker.Compare(a.Key, b.Key);
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                return 0;
            }
        });

        var end = limit is { } max ? Math.Min(items.Count, offset + max) : items.Count;
        var result = new Dictionary<TKey, TRow>(Math.Max(0, end - offset), keyComparer);
        for (var i = offset; i < end; i++)
        {
            result[items[i].Key] = items[i].Row;
        }

        return result;
    }

    private static ChangeSet<TRow, TKey>? DiffSnapshots(
        Dictionary<TKey, TRow> current,
        Dictionary<TKey, TRow> target,
        IEqualityComparer<TRow> rowComparer)
    {
        ChangeSet<TRow, TKey>? output = null;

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
                output = new ChangeSet<TRow, TKey>();
                foreach (var key in removed)
                {
                    if (current.Remove(key, out var prev))
                    {
                        output.Add(new Change<TRow, TKey>(ChangeReason.Remove, key, prev));
                    }
                }
            }
        }

        foreach (var (key, next) in target)
        {
            if (current.TryGetValue(key, out var existing))
            {
                if (!rowComparer.Equals(existing, next))
                {
                    current[key] = next;
                    (output ??= new ChangeSet<TRow, TKey>()).Add(
                        new Change<TRow, TKey>(ChangeReason.Update, key, next, DynamicData.Kernel.Optional.Some(existing)));
                }
            }
            else
            {
                current[key] = next;
                (output ??= new ChangeSet<TRow, TKey>()).Add(new Change<TRow, TKey>(ChangeReason.Add, key, next));
            }
        }

        return output;
    }

    private static IObservable<IChangeSet<TRow, TKey>> ApplyWindowOperator(
        IObservable<IChangeSet<TRow, TKey>> source,
        IComparer<TRow>? order,
        int offset,
        int? limit,
        Func<TRow, TKey>? keySelector,
        IEqualityComparer<TRow> rowComparer)
    {
        var keyComparer = EqualityComparer<TKey>.Default;
        return Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var gate = new Lock();
            var all = new Dictionary<TKey, TRow>(keyComparer);
            var emitted = new Dictionary<TKey, TRow>(keyComparer);

            return source.Subscribe(
                changes =>
                {
                    ChangeSet<TRow, TKey>? diff;
                    lock (gate)
                    {
                        foreach (var c in changes)
                        {
                            if (c.Reason == ChangeReason.Remove)
                            {
                                all.Remove(c.Key);
                            }
                            else
                            {
                                all[c.Key] = c.Current;
                            }
                        }

                        var list = new List<(TKey Key, TRow Row)>(all.Count);
                        foreach (var (k, r) in all)
                        {
                            list.Add((k, r));
                        }

                        var target = SliceWindow(list, order, offset, limit, keyComparer);
                        diff = DiffSnapshots(emitted, target, rowComparer);
                    }

                    if (diff is { Count: > 0 })
                    {
                        observer.OnNext(diff);
                    }
                },
                observer.OnError,
                observer.OnCompleted);
        });
    }

    internal sealed record OrderSpec(
        LiveOrderClause? PushdownClause,
        LiveUntranslatedFragment? Untranslated,
        Func<LiveOrder<TRow>?, LiveOrder<TRow>> ApplyComparer);

    private sealed class RowsObserver(
        Action<IChangeSet<TRow, TKey>> onNext,
        Action<Exception> onError,
        Action onCompleted) : IObserver<IChangeSet<TRow, TKey>>
    {
        public void OnNext(IChangeSet<TRow, TKey> value) => onNext(value);

        public void OnError(Exception error) => onError(error);

        public void OnCompleted() => onCompleted();
    }

    /// <summary>Per-query <see cref="ILiveStatus"/> tracking when this query's initial subset snapshot has landed.</summary>
    internal sealed class SubsetQueryStatus(ILiveSubsetTable<TRow, TKey> table) : ILiveStatus
    {
        private readonly Lock _gate = new();
        private readonly List<IObserver<bool>> _loadedObservers = [];
        private readonly List<IObserver<Exception?>> _errorObservers = [];
        private bool _loaded = table.SyncMode == LiveSyncMode.Progressive && table.IsSynced;
        private Exception? _localError;
        private int _activeSubscriptions;

        public bool IsSynced
        {
            get
            {
                bool loaded;
                lock (_gate)
                {
                    loaded = _loaded;
                }

                return loaded || (table.SyncMode == LiveSyncMode.Progressive && table.IsSynced);
            }
        }

        public IObservable<bool> IsSyncedChanged =>
            table.SyncMode == LiveSyncMode.Progressive
                ? ObserveLoaded().CombineLatest(table.IsSyncedChanged, static (q, t) => q || t).DistinctUntilChanged()
                : ObserveLoaded();

        public Exception? Error
        {
            get
            {
                Exception? local;
                lock (_gate)
                {
                    local = _localError;
                }

                return local ?? table.Error;
            }
        }

        public IObservable<Exception?> ErrorChanged =>
            ObserveLocalError().CombineLatest(table.ErrorChanged, static (local, tbl) => local ?? tbl)
                .DistinctUntilChanged((IEqualityComparer<Exception?>)ReferenceEqualityComparer.Instance);

        public int PendingCount => table.PendingCount;

        public IObservable<int> PendingCountChanged => table.PendingCountChanged;

        public void MarkLoaded() => SetLoaded(true);

        public void SetLocalError(Exception? error)
        {
            IObserver<Exception?>[] observers;
            lock (_gate)
            {
                if (ReferenceEquals(_localError, error))
                {
                    return;
                }

                _localError = error;
                observers = [.. _errorObservers];
            }

            foreach (var o in observers)
            {
                o.OnNext(error);
            }
        }

        public void OnSubscriptionAdded()
        {
            lock (_gate)
            {
                _activeSubscriptions++;
            }
        }

        public void OnSubscriptionRemoved()
        {
            var reset = false;
            lock (_gate)
            {
                if (_activeSubscriptions > 0 && --_activeSubscriptions == 0)
                {
                    reset = !(table.SyncMode == LiveSyncMode.Progressive && table.IsSynced);
                }
            }

            if (reset)
            {
                SetLoaded(false);
                SetLocalError(null);
            }
        }

        private void SetLoaded(bool value)
        {
            IObserver<bool>[] observers;
            lock (_gate)
            {
                if (_loaded == value)
                {
                    return;
                }

                _loaded = value;
                observers = [.. _loadedObservers];
            }

            foreach (var o in observers)
            {
                o.OnNext(value);
            }
        }

        private IObservable<bool> ObserveLoaded() => Observable.Create<bool>(observer =>
        {
            bool initial;
            lock (_gate)
            {
                initial = _loaded;
                _loadedObservers.Add(observer);
            }

            observer.OnNext(initial);
            return Disposable.Create(() =>
            {
                lock (_gate)
                {
                    _loadedObservers.Remove(observer);
                }
            });
        });

        private IObservable<Exception?> ObserveLocalError() => Observable.Create<Exception?>(observer =>
        {
            Exception? initial;
            lock (_gate)
            {
                initial = _localError;
                _errorObservers.Add(observer);
            }

            observer.OnNext(initial);
            return Disposable.Create(() =>
            {
                lock (_gate)
                {
                    _errorObservers.Remove(observer);
                }
            });
        });
    }
}
