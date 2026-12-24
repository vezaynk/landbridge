using System.Linq.Expressions;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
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
    private readonly IObservable<Expression<Func<TRow, bool>>?>? _reactiveWhere;
    private readonly Func<TRow, bool>? _inMemoryFilter;
    private readonly IObservable<Func<TRow, bool>>? _reactiveInMemoryFilter;
    private readonly IReadOnlyList<OrderSpec> _orders;
    private readonly int? _limit;
    private readonly int? _offset;
    private readonly LiveSubset? _directSubset;
    private readonly IObservable<LiveSubset>? _reactiveSubset;
    private readonly IComparer<TRow>? _explicitOrder;
    private readonly ReactiveOrderReplay? _reactiveOrder;
    private IReadOnlyList<LiveOrderClause>? _lastPublishedOrderClauses;

    internal LiveTableQuery(
        ILiveTable<TRow, TKey> table,
        PreparedPredicate<TRow>? where = null,
        Func<TRow, bool>? inMemoryFilter = null,
        IObservable<Func<TRow, bool>>? reactiveInMemoryFilter = null,
        IReadOnlyList<OrderSpec>? orders = null,
        int? limit = null,
        int? offset = null,
        LiveSubset? directSubset = null,
        IObservable<LiveSubset>? reactiveSubset = null,
        IComparer<TRow>? explicitOrder = null,
        IObservable<Expression<Func<TRow, bool>>?>? reactiveWhere = null)
        : base(Observable.Empty<IChangeSet<TRow, TKey>>(), [table], BuildEffectiveOrder(table, orders, directSubset, explicitOrder))
    {
        _table = table;
        _where = where;
        _reactiveWhere = reactiveWhere;
        _inMemoryFilter = inMemoryFilter;
        _reactiveInMemoryFilter = reactiveInMemoryFilter;
        _orders = orders ?? [];
        _limit = limit;
        _offset = offset;
        _directSubset = directSubset;
        _reactiveSubset = reactiveSubset;
        _explicitOrder = explicitOrder;

        if (_reactiveSubset is not null && _explicitOrder is null && _orders.Count == 0)
        {
            _reactiveOrder = new ReactiveOrderReplay();
            DynamicOrderGetter = () => _reactiveOrder.Current;
            OrderChanges = _reactiveOrder;
        }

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

    /// <summary>The gate every reactive input of this query enters before any of the query's own locks.</summary>
    private LiveScope? QueryScope => _table.ReactiveInputScope();

    /// <summary>Adds a conjunctive (<c>&amp;&amp;</c>) filter expression to this table query.</summary>
    public LiveTableQuery<TRow, TKey> Where(Expression<Func<TRow, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var nextWhere = _where is null ? PreparedPredicate<TRow>.From(predicate) : _where.And(predicate);
        return new LiveTableQuery<TRow, TKey>(_table, nextWhere, _inMemoryFilter, _reactiveInMemoryFilter, _orders, _limit, _offset, _directSubset, _reactiveSubset, _explicitOrder, _reactiveWhere);
    }

    /// <summary>
    /// Adds a reactive stream of runtime-built <see cref="Expression{TDelegate}"/> filter predicates to this table query
    /// (a <see langword="null"/> emission matches all rows), pushing translatable fragments down to <see cref="LiveSubset"/>
    /// with stale-while-revalidate switching while enforcing the full predicate in memory.
    /// </summary>
    public LiveTableQuery<TRow, TKey> Where(IObservable<Expression<Func<TRow, bool>>?> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        var nextReactiveWhere = _reactiveWhere is null
            ? predicates
            : _reactiveWhere.InScope(QueryScope).CombineLatest(predicates.InScope(QueryScope), CombineNullablePredicates);
        return new LiveTableQuery<TRow, TKey>(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, _orders, _limit, _offset, _directSubset, _reactiveSubset, _explicitOrder, nextReactiveWhere);
    }

    /// <summary>
    /// Adds a client-side C# delegate filter to this table query without changing the pushed-down <see cref="LiveSubset"/>
    /// cache key, automatically withholding server <c>Limit</c>/<c>Offset</c> slicing so client filtering runs before Top-N.
    /// </summary>
    public LiveTableQuery<TRow, TKey> Filter(Func<TRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var nextFilter = _inMemoryFilter is null ? predicate : row => _inMemoryFilter(row) && predicate(row);
        return new LiveTableQuery<TRow, TKey>(_table, _where, nextFilter, _reactiveInMemoryFilter, _orders, _limit, _offset, _directSubset, _reactiveSubset, _explicitOrder, _reactiveWhere);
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

        return new LiveTableQuery<TRow, TKey>(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, _orders, count, _offset, _directSubset, _reactiveSubset, _explicitOrder, _reactiveWhere);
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

        return new LiveTableQuery<TRow, TKey>(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, _orders, _limit, count == 0 ? null : count, _directSubset, _reactiveSubset, _explicitOrder, _reactiveWhere);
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
        TryCaptureInitialDynamicWhere(out var dynPrep, out var dynSnap);
        return BuildSubsetAndFilter(snap, _inMemoryFilter, resolver, options, directSubset: _directSubset, dynamicWhere: dynPrep, dynamicWhereSnap: dynSnap).Subset;
    }

    private LiveTableQuery<TRow, TKey> WithOrders(IReadOnlyList<OrderSpec> orders) =>
        new(_table, _where, _inMemoryFilter, _reactiveInMemoryFilter, orders, _limit, _offset, _directSubset, _reactiveSubset, _explicitOrder, _reactiveWhere);

    private static Expression<Func<TRow, bool>>? CombineNullablePredicates(
        Expression<Func<TRow, bool>>? first,
        Expression<Func<TRow, bool>>? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        var param = first.Parameters[0];
        var reboundSecond = LiveSubsetTranslator.ReplaceParameter(second.Body, second.Parameters[0], param);
        return Expression.Lambda<Func<TRow, bool>>(Expression.AndAlso(first.Body, reboundSecond), param);
    }

    private bool TryCaptureInitialDynamicWhere(out PreparedPredicate<TRow>? prepared, out object?[] snapshot)
    {
        prepared = null;
        snapshot = [];
        if (_reactiveWhere is null)
        {
            return true;
        }

        Expression<Func<TRow, bool>>? initialExpr = null;
        var hasValue = false;
        if (_reactiveWhere is IReactiveVar rv)
        {
            if (rv.BoxedValue is null)
            {
                return true;
            }

            if (rv.BoxedValue is not Expression<Func<TRow, bool>> rvExpr)
            {
                return false;
            }

            initialExpr = rvExpr;
            hasValue = true;
        }
        else
        {
            IDisposable? probeSub = null;
            try
            {
                probeSub = _reactiveWhere.Subscribe(
                    expr =>
                    {
                        initialExpr = expr;
                        hasValue = true;
                    },
                    _ => { });
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                return false;
            }
            finally
            {
                probeSub?.Dispose();
            }
        }

        if (!hasValue)
        {
            return false;
        }

        if (initialExpr is null)
        {
            return true;
        }

        var prep = PreparedPredicate<TRow>.From(initialExpr);
        if (!prep.CanCaptureInitialSynchronously)
        {
            return false;
        }

        prepared = prep;
        snapshot = prep.CaptureInitialSnapshot();
        return true;
    }

    private IObservable<(PreparedPredicate<TRow>? Prepared, object?[] Snapshot)> ObserveDynamicWhere()
    {
        if (_reactiveWhere is null)
        {
            return Observable.Return(((PreparedPredicate<TRow>?)null, Array.Empty<object?>()));
        }

        return _reactiveWhere
            .InScope(QueryScope)
            .Select(expr =>
            {
                if (expr is null)
                {
                    return Observable.Return(((PreparedPredicate<TRow>?)null, Array.Empty<object?>()));
                }

                var prepared = PreparedPredicate<TRow>.From(expr);
                return prepared.ObserveParameters(QueryScope).Select(snap => ((PreparedPredicate<TRow>?)prepared, snap));
            })
            .Switch();
    }

    private OrderSpec CreateOrderSpec<TProp>(
        Expression<Func<TRow, TProp>> keySelector,
        LiveSortDirection direction,
        IComparer<TProp>? comparer)
    {
        var compiled = keySelector.Compile();
        var resolver = _table is ILiveSubsetTable<TRow, TKey> st ? st.ColumnResolver : LiveColumnResolver<TRow>.Default;
        var trustSourceOrdering = _table is ILiveSubsetTable<TRow, TKey> stOpt && stOpt.SubsetOptions.TrustSourceOrdering;
        var hasCustomComparer = comparer is not null
            && !ReferenceEquals(comparer, Comparer<TProp>.Default);

        LiveOrderClause? inMemoryOrderClause = null;
        if (resolver.TryResolveColumnAccess(keySelector.Body, keySelector.Parameters[0], out var resolvedOrderColumn, out _, out _))
        {
            inMemoryOrderClause = new LiveOrderClause(resolvedOrderColumn, direction);
        }

        LiveSubsetTranslator.TryTranslateOrderClause(
            keySelector,
            direction,
            hasCustomComparer,
            resolver,
            trustSourceOrdering,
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

        return new OrderSpec(clause, untranslated, apply, inMemoryOrderClause, hasCustomComparer ? comparer : null);
    }

    private static IComparer<TRow>? BuildEffectiveOrder(
        ILiveTable<TRow, TKey> table,
        IReadOnlyList<OrderSpec>? orders,
        LiveSubset? directSubset,
        IComparer<TRow>? explicitOrder)
    {
        if (explicitOrder is not null)
        {
            return explicitOrder;
        }

        if (orders is { Count: > 0 })
        {
            return BuildComparer(orders);
        }

        if (directSubset is { OrderBy.Count: > 0 })
        {
            var resolver = table is ILiveSubsetTable<TRow, TKey> st ? st.ColumnResolver : LiveColumnResolver<TRow>.Default;
            var clauses = directSubset.OrderBy;
            return new LiveOrder<TRow>((a, b) => LiveSubsetEvaluator.CompareOrder(a, b, clauses, resolver, out _));
        }

        return null;
    }

    private void PublishActiveReactiveOrder(LiveSubset? subset, LiveColumnResolver<TRow> resolver)
    {
        if (_reactiveOrder is null)
        {
            return;
        }

        var clauses = subset?.OrderBy;
        if (clauses is not { Count: > 0 })
        {
            if (_lastPublishedOrderClauses is not null)
            {
                _lastPublishedOrderClauses = null;
                _reactiveOrder.Publish(null);
            }

            return;
        }

        if (_lastPublishedOrderClauses is not null && OrderClausesEqual(_lastPublishedOrderClauses, clauses))
        {
            return;
        }

        _lastPublishedOrderClauses = clauses;
        _reactiveOrder.Publish(new LiveOrder<TRow>((a, b) => LiveSubsetEvaluator.CompareOrder(a, b, clauses, resolver, out _)));
    }

    private sealed class ReactiveOrderReplay : IObservable<IComparer<TRow>?>
    {
        private readonly Lock _gate = new();
        private readonly List<IObserver<IComparer<TRow>?>> _observers = [];
        private IComparer<TRow>? _current;

        public IComparer<TRow>? Current
        {
            get
            {
                lock (_gate)
                {
                    return _current;
                }
            }
        }

        public void Publish(IComparer<TRow>? next)
        {
            IObserver<IComparer<TRow>?>[] snapshot;
            lock (_gate)
            {
                _current = next;
                if (_observers.Count == 0)
                {
                    return;
                }

                snapshot = [.. _observers];
            }

            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].OnNext(next);
            }
        }

        public IDisposable Subscribe(IObserver<IComparer<TRow>?> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            IComparer<TRow>? initial;
            lock (_gate)
            {
                _observers.Add(observer);
                initial = _current;
            }

            observer.OnNext(initial);
            return Disposable.Create(() =>
            {
                lock (_gate)
                {
                    _observers.Remove(observer);
                }
            });
        }
    }

    private static bool OrderClausesEqual(IReadOnlyList<LiveOrderClause> a, IReadOnlyList<LiveOrderClause> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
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
        if ((_where is not null && !_where.CanCaptureInitialSynchronously)
            || _reactiveSubset is not null
            || !TryCaptureInitialDynamicWhere(out var dynPrep, out var dynSnap))
        {
            return;
        }

        var snap = _where is not null ? _where.CaptureInitialSnapshot() : [];
        _ = BuildSubsetAndFilter(snap, _inMemoryFilter, subsetTable.ColumnResolver, options, directSubset: _directSubset, dynamicWhere: dynPrep, dynamicWhereSnap: dynSnap);
    }

    private (LiveSubset Subset, Func<TRow, bool>? Filter, IReadOnlyList<InMemoryColumnClause>? ExtraClauses) BuildSubsetAndFilter(
        object?[] snapshot,
        Func<TRow, bool>? extraFilter,
        LiveColumnResolver<TRow> resolver,
        LiveSubsetOptions? options,
        int overlayKeyCount = 0,
        LiveSubset? directSubset = null,
        PreparedPredicate<TRow>? dynamicWhere = null,
        object?[]? dynamicWhereSnap = null)
    {
        directSubset ??= _directSubset;
        var hasClientVisibility = _table is ILiveSubsetTable<TRow, TKey> { HasClientVisibilityFilter: true };
        var whereWasBroadened = hasClientVisibility || _inMemoryFilter is not null || _reactiveInMemoryFilter is not null;
        LiveWhereNode? whereNode = null;
        Func<TRow, bool>? wherePred = null;
        List<InMemoryColumnClause>? extraClauses = null;
        if (directSubset?.Where is { } dsWhere)
        {
            var directUntranslated = new List<LiveUntranslatedFragment>();
            whereNode = LiveSubsetTranslator.NormalizeDirectWhere(dsWhere, resolver, directUntranslated);
            if (directUntranslated.Count > 0)
            {
                whereWasBroadened = true;
                LiveSubsetTranslator.ReportUntranslated(directUntranslated, options);
            }

            wherePred = row => LiveSubsetEvaluator.EvaluateNode(row, dsWhere, resolver);
        }

        if (_where is not null)
        {
            var bound = _where.Bind(snapshot, resolver, options);
            whereNode = LiveWhereNode.And(whereNode, bound.Where);
            var exprPred = bound.Predicate;
            wherePred = AndAlso(wherePred, exprPred);
            if (bound.Untranslated.Count > 0)
            {
                whereWasBroadened = true;
            }

            if (bound.ExtraInMemoryClauses is { Count: > 0 } bExtra)
            {
                (extraClauses ??= []).AddRange(bExtra);
            }
        }

        if (dynamicWhere is not null)
        {
            var dynBound = dynamicWhere.Bind(dynamicWhereSnap ?? [], resolver, options);
            whereNode = LiveWhereNode.And(whereNode, dynBound.Where);
            var dynPred = dynBound.Predicate;
            wherePred = AndAlso(wherePred, dynPred);
            if (dynBound.Untranslated.Count > 0)
            {
                whereWasBroadened = true;
            }

            if (dynBound.ExtraInMemoryClauses is { Count: > 0 } dExtra)
            {
                (extraClauses ??= []).AddRange(dExtra);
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
        var allOrdersPushable = _explicitOrder is null;

        if (_orders.Count > 0)
        {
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
        }
        else if (directSubset is { OrderBy.Count: > 0 })
        {
            var trustSourceOrdering = _table is ILiveSubsetTable<TRow, TKey> stTrust && stTrust.SubsetOptions.TrustSourceOrdering;
            for (var i = 0; i < directSubset.OrderBy.Count; i++)
            {
                var clause = directSubset.OrderBy[i];
                if (resolver.IsOrderColumnPushable(clause.Column, trustSourceOrdering, out var unpushableReason))
                {
                    (pushedOrders ??= []).Add(clause);
                }
                else
                {
                    allOrdersPushable = false;
                    if (unpushableReason is not null)
                    {
                        (orderUntranslated ??= []).Add(new LiveUntranslatedFragment(Expression.Constant(clause.Column), unpushableReason));
                    }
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
        var effectiveLimit = _limit ?? directSubset?.Limit;
        var effectiveOffset = _offset ?? directSubset?.Offset;
        var hasSlice = effectiveLimit is not null || effectiveOffset is > 0;
        var canPushSlice = allOrdersPushable && !whereWasBroadened && (!hasSlice || keyColumn is not null);
        if (hasSlice && keyColumn is null && allOrdersPushable && !whereWasBroadened)
        {
            // Otherwise the rows of the whole table arrive without a word.
            LiveSubsetTranslator.ReportUntranslated([WithheldSlice(resolver)], options);
        }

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
            if (effectiveLimit is { } lim)
            {
                var widened = (long)(effectiveOffset ?? 0) + lim + overlayKeyCount;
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
            pushLimit = effectiveLimit;
            pushOffset = effectiveOffset;
        }

        return (new LiveSubset(whereNode, pushOrder, pushLimit, pushOffset), combinedFilter, extraClauses);
    }

    private static LiveUntranslatedFragment WithheldSlice(LiveColumnResolver<TRow> resolver) => new(
        Expression.Parameter(typeof(int), "Limit/Offset"),
        resolver.EqualityKeyColumn is null
            ? "the source needs the key's property to put equal rows in a fixed order: write AddTable's key as r => r.Id, or name it with KeyColumn(r => r.Id)"
            : $"the source may order {typeof(TKey).Name} keys differently than .NET: set TrustSourceOrdering if its order will do");

    private bool TryResolveSingleInMemoryPrimaryOrder(
        ILiveSubsetTable<TRow, TKey>? subsetTable,
        LiveSubset? activeDirectSubset,
        out LiveOrderClause? primaryOrder,
        out object? customOrderComparer)
    {
        primaryOrder = null;
        customOrderComparer = null;
        if (_explicitOrder is not null)
        {
            return false;
        }

        if (_orders.Count == 1)
        {
            if (_orders[0].InMemoryOrderClause is { } single)
            {
                primaryOrder = single;
                customOrderComparer = _orders[0].CustomComparer;
                return true;
            }

            return false;
        }

        if (_orders.Count == 2
            && _orders[0].InMemoryOrderClause is { } first
            && _orders[1].InMemoryOrderClause is { Direction: LiveSortDirection.Ascending } second
            && _orders[1].CustomComparer is null
            && subsetTable?.KeyColumn is { } pkCol
            && string.Equals(second.Column, pkCol, StringComparison.Ordinal))
        {
            primaryOrder = first;
            customOrderComparer = _orders[0].CustomComparer;
            return true;
        }

        if (_orders.Count == 0 && activeDirectSubset is { OrderBy: [var dsSingle] })
        {
            primaryOrder = dsSingle;
            return true;
        }

        if (_orders.Count == 0
            && activeDirectSubset is { OrderBy: [var dsFirst, { Direction: LiveSortDirection.Ascending } dsSecond] }
            && subsetTable?.KeyColumn is { } dsPkCol
            && string.Equals(dsSecond.Column, dsPkCol, StringComparison.Ordinal))
        {
            primaryOrder = dsFirst;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Both predicates in turn. Takes them as parameters on purpose: a lambda assigned back to the variable it reads
    /// (<c>p = row => p(row) &amp;&amp; q(row)</c>) would call itself.
    /// </summary>
    private static Func<TRow, bool> AndAlso(Func<TRow, bool>? first, Func<TRow, bool> second) =>
        first is null ? second : row => first(row) && second(row);

    // Avoid double-reporting OnUntranslated on the initial static bind when ValidateInitialTranslationIfPossible already ran.
    private static LiveSubsetOptions? SuppressDuplicateInitialReport(LiveSubsetOptions? opt) =>
        opt is { Strict: true } ? new LiveSubsetOptions { Strict = true } : null;

    private IObservable<IChangeSet<TRow, TKey>> BuildEagerPipeline()
    {
        var subsetTable = _table as ILiveSubsetTable<TRow, TKey>;
        var resolver = subsetTable is not null ? subsetTable.ColumnResolver : LiveColumnResolver<TRow>.Default;
        var options = subsetTable?.SubsetOptions;

        if (_reactiveSubset is not null
            || (subsetTable is { HasRegisteredIndexes: true }
                && ((_where is { IsReactive: true }) || _reactiveWhere is not null || _reactiveInMemoryFilter is not null)))
        {
            return BuildCoordinatedReactiveEagerPipeline(subsetTable, resolver, options);
        }

        BoundPredicate<TRow>? staticBoundWhere = null;
        LiveWhereNode? normalizedDirectWhere = null;
        var hasUntranslated = false;

        if (_where is { IsReactive: false })
        {
            var bound = _where.Bind([], resolver, SuppressDuplicateInitialReport(options));
            staticBoundWhere = bound;
            if (bound.Untranslated.Count > 0)
            {
                hasUntranslated = true;
            }
        }

        if (_directSubset?.Where is { } dsWhereNode && subsetTable is { HasRegisteredIndexes: true })
        {
            var directUntranslated = new List<LiveUntranslatedFragment>();
            normalizedDirectWhere = LiveSubsetTranslator.NormalizeDirectWhere(dsWhereNode, resolver, directUntranslated);
            if (directUntranslated.Count > 0)
            {
                hasUntranslated = true;
            }
        }

        var effectiveLimit = _limit ?? _directSubset?.Limit;
        var effectiveOffset = _offset ?? _directSubset?.Offset;
        TryResolveSingleInMemoryPrimaryOrder(subsetTable, _directSubset, out var primaryOrder, out var customOrderComparer);

        IObservable<IChangeSet<TRow, TKey>> stream;
        var combinedStaticWhere = LiveWhereNode.And(normalizedDirectWhere, staticBoundWhere?.Where);
        if (InMemoryIndexPlanner.TrySelectBestIndexPlan(
            combinedStaticWhere,
            staticBoundWhere?.ExtraInMemoryClauses,
            subsetTable,
            primaryOrder,
            customOrderComparer,
            hasLimit: effectiveLimit is not null,
            allowOrderedWindow: _reactiveInMemoryFilter is null,
            out var registeredIndex,
            out var planToken,
            out var isOrderedWindow,
            out var requiresResidualWhere))
        {
            if (isOrderedWindow)
            {
                Func<TRow, bool>? residual = null;
                if (requiresResidualWhere || hasUntranslated)
                {
                    if (_directSubset?.Where is { } dsWhere)
                    {
                        residual = row => LiveSubsetEvaluator.EvaluateNode(row, dsWhere, resolver);
                    }

                    if (staticBoundWhere is { } bw)
                    {
                        var bwPred = bw.Predicate;
                        residual = AndAlso(residual, bwPred);
                    }
                }

                if (_inMemoryFilter is not null)
                {
                    var imf = _inMemoryFilter;
                    residual = AndAlso(residual, imf);
                }

                var winReq = new OrderedWindowRequest<TRow>(planToken, effectiveOffset ?? 0, effectiveLimit!.Value, residual);
                return registeredIndex.WatchOrderedWindow(_table, Observable.Return(winReq));
            }

            stream = registeredIndex.LookupConstant(_table, planToken);
            if (requiresResidualWhere || hasUntranslated)
            {
                if (_directSubset?.Where is { } dsWhere)
                {
                    stream = stream.Filter(row => LiveSubsetEvaluator.EvaluateNode(row, dsWhere, resolver));
                }

                if (staticBoundWhere is { } bw)
                {
                    stream = stream.Filter(bw.Predicate);
                }
            }
        }
        else
        {
            stream = _table.Connect();
            if (_directSubset?.Where is { } dsWhere)
            {
                stream = stream.Filter(row => LiveSubsetEvaluator.EvaluateNode(row, dsWhere, resolver));
            }

            if (staticBoundWhere is { } bw)
            {
                stream = stream.Filter(bw.Predicate);
            }
            else if (_where is { IsReactive: true })
            {
                var first = _where.CanCaptureInitialSynchronously;
                stream = stream.Filter(_where.ObserveParameters(QueryScope).Select(snap =>
                {
                    var opt = first ? null : options;
                    first = false;
                    return _where.Bind(snap, resolver, opt).Predicate;
                }));
            }

            if (_reactiveWhere is not null)
            {
                var firstDyn = TryCaptureInitialDynamicWhere(out _, out _);
                stream = stream.Filter(ObserveDynamicWhere().Select(pair =>
                {
                    var opt = firstDyn ? SuppressDuplicateInitialReport(options) : options;
                    firstDyn = false;
                    return pair.Prepared is null
                        ? (Func<TRow, bool>)(static _ => true)
                        : pair.Prepared.Bind(pair.Snapshot, resolver, opt).Predicate;
                }));
            }
        }

        if (_inMemoryFilter is not null)
        {
            stream = stream.Filter(_inMemoryFilter);
        }

        if (_reactiveInMemoryFilter is not null)
        {
            stream = stream.Filter(_reactiveInMemoryFilter.InScope(QueryScope));
        }

        if (effectiveLimit is not null || effectiveOffset is > 0)
        {
            var keySelector = subsetTable?.KeySelector;
            var rowComparer = subsetTable is not null ? subsetTable.RowComparer : EqualityComparer<TRow>.Default;
            stream = ApplyWindowOperator(stream, Order, effectiveOffset ?? 0, effectiveLimit, keySelector, rowComparer);
        }

        return stream;
    }

    private enum EagerUpstreamKind : byte
    {
        Unattached = 0,
        FullTable = 1,
        RegisteredIndex = 2,
        RegisteredOrderedWindow = 3,
    }

    private IObservable<IChangeSet<TRow, TKey>> BuildCoordinatedReactiveEagerPipeline(
        ILiveSubsetTable<TRow, TKey>? subsetTable,
        LiveColumnResolver<TRow> resolver,
        LiveSubsetOptions? options)
    {
        var keyComparer = EqualityComparer<TKey>.Default;
        var rowComparer = subsetTable is not null ? subsetTable.RowComparer : EqualityComparer<TRow>.Default;

        return Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var paramSwitchGate = new Lock();
            var gate = new Lock();
            var deliveryLock = new Lock();
            var deliveryQueue = new Queue<(ChangeSet<TRow, TKey>? Changes, Exception? Error, bool Completed)>();
            var delivering = false;
            var deliveringThreadId = 0;
            var stopped = false;

            var all = new Dictionary<TKey, TRow>(keyComparer);
            var emitted = new Dictionary<TKey, TRow>(keyComparer);

            LiveSubset? latestSubset = _directSubset;
            object?[] latestSnap = [];
            PreparedPredicate<TRow>? latestDynWhere = null;
            object?[] latestDynWhereSnap = [];
            Func<TRow, bool>? latestDynFilter = _inMemoryFilter;

            var hasSubset = _reactiveSubset is null;
            var hasParams = _where is null;
            var hasDynWhere = _reactiveWhere is null;
            var hasDynFilter = _reactiveInMemoryFilter is null;

            Func<TRow, bool>? boundPredicate = null;
            LiveSubset? boundSubset = null;
            IReadOnlyList<InMemoryColumnClause>? boundExtraClauses = null;
            var isBoundReady = false;
            var suppressUpstreamAutoEmit = false;

            var activeKind = EagerUpstreamKind.Unattached;
            IRegisteredTableIndex<TRow, TKey>? activeIndex = null;
            BehaviorSubject<object>? activeTokenSubject = null;
            BehaviorSubject<OrderedWindowRequest<TRow>>? activeWindowSubject = null;
            IDisposable? activeUpstreamSub = null;
            long activeUpstreamId = 0;
            long nextUpstreamId = 0;

            var skipInitialReport = options is { OnUntranslated: not null }
                && _reactiveSubset is null
                && (_where is null || _where.CanCaptureInitialSynchronously)
                && (_reactiveWhere is null || TryCaptureInitialDynamicWhere(out _, out _));

            var subs = new CompositeDisposable();

            static void ApplyChangesToDictionary(Dictionary<TKey, TRow> dict, IChangeSet<TRow, TKey> changes)
            {
                foreach (var c in changes)
                {
                    if (c.Reason == ChangeReason.Remove)
                    {
                        dict.Remove(c.Key);
                    }
                    else
                    {
                        dict[c.Key] = c.Current;
                    }
                }
            }

            void EnqueueDelivery(ChangeSet<TRow, TKey>? changes, Exception? error = null, bool completed = false)
            {
                lock (deliveryLock)
                {
                    if (stopped)
                    {
                        return;
                    }

                    if (changes is { Count: > 0 } || error is not null || completed)
                    {
                        deliveryQueue.Enqueue((changes, error, completed));
                    }
                }
            }

            void CleanupUpstream()
            {
                IDisposable? subToDispose;
                BehaviorSubject<object>? subjToDispose;
                BehaviorSubject<OrderedWindowRequest<TRow>>? winSubjToDispose;
                lock (gate)
                {
                    activeUpstreamId = -1;
                    activeKind = EagerUpstreamKind.Unattached;
                    activeIndex = null;
                    subToDispose = activeUpstreamSub;
                    activeUpstreamSub = null;
                    subjToDispose = activeTokenSubject;
                    activeTokenSubject = null;
                    winSubjToDispose = activeWindowSubject;
                    activeWindowSubject = null;
                }

                subToDispose?.Dispose();
                subjToDispose?.Dispose();
                winSubjToDispose?.Dispose();
            }

            void Drain()
            {
                var currentThread = Environment.CurrentManagedThreadId;
                var isRootDrain = false;
                lock (deliveryLock)
                {
                    if (stopped || deliveryQueue.Count == 0)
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
                            if (stopped || deliveryQueue.Count == 0)
                            {
                                if (isRootDrain)
                                {
                                    delivering = false;
                                    deliveringThreadId = 0;
                                    isRootDrain = false;
                                }

                                return;
                            }

                            item = deliveryQueue.Dequeue();
                            if (item.Error is not null || item.Completed)
                            {
                                stopped = true;
                                terminal = true;
                                deliveryQueue.Clear();
                            }
                        }

                        if (terminal)
                        {
                            subs.Dispose();
                            CleanupUpstream();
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

            void Fail(Exception ex)
            {
                EnqueueDelivery(null, error: ex);
                Drain();
            }

            void CompleteUpstream()
            {
                EnqueueDelivery(null, completed: true);
                Drain();
            }

            ChangeSet<TRow, TKey>? RecomputeFromCandidatesUnderGate()
            {
                if (!isBoundReady)
                {
                    return null;
                }

                if (activeKind == EagerUpstreamKind.RegisteredOrderedWindow)
                {
                    // WatchOrderedWindow already enforces range, residual predicate, ordering, offset, and limit!
                    var windowTarget = new Dictionary<TKey, TRow>(all, keyComparer);
                    return DiffSnapshots(emitted, windowTarget, rowComparer);
                }

                var pred = boundPredicate;
                var activeDs = latestSubset;
                var effLimit = _limit ?? activeDs?.Limit;
                var effOffset = _offset ?? activeDs?.Offset;
                var hasWin = effLimit is not null || effOffset is > 0;
                Dictionary<TKey, TRow> target;

                if (!hasWin)
                {
                    target = new Dictionary<TKey, TRow>(keyComparer);
                    foreach (var (k, r) in all)
                    {
                        if (pred is null || pred(r))
                        {
                            target[k] = r;
                        }
                    }
                }
                else
                {
                    var matching = new List<(TKey Key, TRow Row)>();
                    foreach (var (k, r) in all)
                    {
                        if (pred is null || pred(r))
                        {
                            matching.Add((k, r));
                        }
                    }

                    var effOrder = Order ?? (activeDs is { OrderBy.Count: > 0 } ds
                        ? new LiveOrder<TRow>((a, b) => LiveSubsetEvaluator.CompareOrder(a, b, ds.OrderBy, resolver, out _))
                        : null);
                    target = SliceWindow(matching, effOrder, effOffset ?? 0, effLimit, keyComparer);
                }

                return DiffSnapshots(emitted, target, rowComparer);
            }

            void ApplyParameterUpdate(Action updateUnderGate, bool publishReactiveOrder = false)
            {
                lock (paramSwitchGate)
                {
                    EagerUpstreamKind desiredKind;
                    IRegisteredTableIndex<TRow, TKey>? desiredIndex = null;
                    object? desiredToken = null;
                    OrderedWindowRequest<TRow> desiredWindowReq = default;
                    var sameRegisteredIndex = false;
                    var sameRegisteredWindow = false;
                    var sameFullTable = false;
                    BehaviorSubject<object>? existingTokenSubject = null;
                    BehaviorSubject<OrderedWindowRequest<TRow>>? existingWindowSubject = null;
                    IDisposable? oldSubToDispose = null;
                    BehaviorSubject<object>? oldSubjToDispose = null;
                    BehaviorSubject<OrderedWindowRequest<TRow>>? oldWinSubjToDispose = null;

                    lock (gate)
                    {
                        updateUnderGate();
                        if (!hasSubset || !hasParams || !hasDynWhere || !hasDynFilter)
                        {
                            return;
                        }

                        try
                        {
                            if (publishReactiveOrder)
                            {
                                PublishActiveReactiveOrder(latestSubset, resolver);
                            }

                            var effectiveOptions = skipInitialReport ? SuppressDuplicateInitialReport(options) : options;
                            skipInitialReport = false;
                            var (subset, pred, extra) = BuildSubsetAndFilter(
                                latestSnap,
                                latestDynFilter,
                                resolver,
                                effectiveOptions,
                                directSubset: latestSubset,
                                dynamicWhere: latestDynWhere,
                                dynamicWhereSnap: latestDynWhereSnap);
                            boundSubset = subset;
                            boundPredicate = pred;
                            boundExtraClauses = extra;
                            isBoundReady = true;
                        }
                        catch (Exception ex)
                        {
                            EnqueueDelivery(null, error: ex);
                            goto DrainNow;
                        }

                        var effLimit = _limit ?? latestSubset?.Limit;
                        var effOffset = _offset ?? latestSubset?.Offset;
                        TryResolveSingleInMemoryPrimaryOrder(subsetTable, latestSubset, out var primaryOrd, out var customOrdCmp);

                        if (InMemoryIndexPlanner.TrySelectBestIndexPlan(
                            boundSubset!.Where,
                            boundExtraClauses,
                            subsetTable,
                            primaryOrd,
                            customOrdCmp,
                            hasLimit: effLimit is not null,
                            allowOrderedWindow: true,
                            out var matchedIndex,
                            out var matchedTokenOrPlan,
                            out var isOrderedWin,
                            out _))
                        {
                            if (isOrderedWin)
                            {
                                desiredKind = EagerUpstreamKind.RegisteredOrderedWindow;
                                desiredIndex = matchedIndex;
                                desiredWindowReq = new OrderedWindowRequest<TRow>(matchedTokenOrPlan, effOffset ?? 0, effLimit!.Value, boundPredicate);
                            }
                            else
                            {
                                desiredKind = EagerUpstreamKind.RegisteredIndex;
                                desiredIndex = matchedIndex;
                                desiredToken = matchedTokenOrPlan;
                            }
                        }
                        else
                        {
                            desiredKind = EagerUpstreamKind.FullTable;
                        }

                        if (desiredKind == EagerUpstreamKind.RegisteredIndex
                            && activeKind == EagerUpstreamKind.RegisteredIndex
                            && ReferenceEquals(desiredIndex, activeIndex)
                            && activeTokenSubject is not null)
                        {
                            sameRegisteredIndex = true;
                            existingTokenSubject = activeTokenSubject;
                            suppressUpstreamAutoEmit = true;
                        }
                        else if (desiredKind == EagerUpstreamKind.RegisteredOrderedWindow
                            && activeKind == EagerUpstreamKind.RegisteredOrderedWindow
                            && ReferenceEquals(desiredIndex, activeIndex)
                            && activeWindowSubject is not null)
                        {
                            sameRegisteredWindow = true;
                            existingWindowSubject = activeWindowSubject;
                            suppressUpstreamAutoEmit = true;
                        }
                        else if (desiredKind == EagerUpstreamKind.FullTable && activeKind == EagerUpstreamKind.FullTable)
                        {
                            sameFullTable = true;
                            var diff = RecomputeFromCandidatesUnderGate();
                            EnqueueDelivery(diff);
                        }
                        else
                        {
                            oldSubToDispose = activeUpstreamSub;
                            oldSubjToDispose = activeTokenSubject;
                            oldWinSubjToDispose = activeWindowSubject;
                            activeUpstreamSub = null;
                            activeTokenSubject = null;
                            activeWindowSubject = null;
                            activeKind = EagerUpstreamKind.Unattached;
                            activeIndex = null;
                            activeUpstreamId = -1;
                        }
                    }

                    if (sameRegisteredIndex)
                    {
                        try
                        {
                            existingTokenSubject!.OnNext(desiredToken!);
                        }
                        finally
                        {
                            lock (gate)
                            {
                                suppressUpstreamAutoEmit = false;
                                var diff = RecomputeFromCandidatesUnderGate();
                                EnqueueDelivery(diff);
                            }
                        }
                    }
                    else if (sameRegisteredWindow)
                    {
                        try
                        {
                            existingWindowSubject!.OnNext(desiredWindowReq);
                        }
                        finally
                        {
                            lock (gate)
                            {
                                suppressUpstreamAutoEmit = false;
                                var diff = RecomputeFromCandidatesUnderGate();
                                EnqueueDelivery(diff);
                            }
                        }
                    }
                    else if (!sameFullTable)
                    {
                        oldSubToDispose?.Dispose();
                        oldSubjToDispose?.Dispose();
                        oldWinSubjToDispose?.Dispose();

                        var myId = ++nextUpstreamId;
                        var stagedInitial = new Dictionary<TKey, TRow>(keyComparer);
                        var attached = false;
                        BehaviorSubject<object>? newTokenSubject = null;
                        BehaviorSubject<OrderedWindowRequest<TRow>>? newWindowSubject = null;
                        IObservable<IChangeSet<TRow, TKey>> upstreamStream;

                        if (desiredKind == EagerUpstreamKind.RegisteredIndex)
                        {
                            newTokenSubject = new BehaviorSubject<object>(desiredToken!);
                            upstreamStream = desiredIndex!.LookupReactive(_table, newTokenSubject);
                        }
                        else if (desiredKind == EagerUpstreamKind.RegisteredOrderedWindow)
                        {
                            newWindowSubject = new BehaviorSubject<OrderedWindowRequest<TRow>>(desiredWindowReq);
                            upstreamStream = desiredIndex!.WatchOrderedWindow(_table, newWindowSubject);
                        }
                        else
                        {
                            upstreamStream = _table.Connect();
                        }

                        IDisposable? newSub = null;
                        try
                        {
                            newSub = upstreamStream.Subscribe(
                                changes =>
                                {
                                    var shouldDrain = false;
                                    lock (gate)
                                    {
                                        if (!attached)
                                        {
                                            ApplyChangesToDictionary(stagedInitial, changes);
                                            return;
                                        }

                                        if (myId != activeUpstreamId)
                                        {
                                            return;
                                        }

                                        ApplyChangesToDictionary(all, changes);
                                        if (!suppressUpstreamAutoEmit)
                                        {
                                            var diff = RecomputeFromCandidatesUnderGate();
                                            if (diff is { Count: > 0 })
                                            {
                                                EnqueueDelivery(diff);
                                                shouldDrain = true;
                                            }
                                        }
                                    }

                                    if (shouldDrain)
                                    {
                                        Drain();
                                    }
                                },
                                Fail,
                                CompleteUpstream);
                        }
                        catch (Exception ex)
                        {
                            newSub?.Dispose();
                            newTokenSubject?.Dispose();
                            newWindowSubject?.Dispose();
                            EnqueueDelivery(null, error: ex);
                            goto DrainNow;
                        }

                        var abortNew = false;
                        lock (gate)
                        {
                            lock (deliveryLock)
                            {
                                abortNew = stopped;
                            }

                            if (!abortNew)
                            {
                                activeUpstreamId = myId;
                                activeKind = desiredKind;
                                activeIndex = desiredIndex;
                                activeTokenSubject = newTokenSubject;
                                activeWindowSubject = newWindowSubject;
                                activeUpstreamSub = newSub;
                                all = stagedInitial;
                                attached = true;
                                var diff = RecomputeFromCandidatesUnderGate();
                                EnqueueDelivery(diff);
                            }
                        }

                        if (abortNew)
                        {
                            newSub.Dispose();
                            newTokenSubject?.Dispose();
                            newWindowSubject?.Dispose();
                        }
                    }
                }

            DrainNow:
                Drain();
            }

            if (_reactiveSubset is not null)
            {
                subs.Add(_reactiveSubset.InScope(QueryScope).Subscribe(
                    ds => ApplyParameterUpdate(
                        () =>
                        {
                            latestSubset = ds;
                            hasSubset = true;
                        },
                        publishReactiveOrder: true),
                    Fail));
            }

            if (_where is not null)
            {
                subs.Add(_where.ObserveParameters(QueryScope).Subscribe(
                    snap => ApplyParameterUpdate(() =>
                    {
                        latestSnap = snap;
                        hasParams = true;
                    }),
                    Fail));
            }

            if (_reactiveWhere is not null)
            {
                subs.Add(ObserveDynamicWhere().Subscribe(
                    pair => ApplyParameterUpdate(() =>
                    {
                        latestDynWhere = pair.Prepared;
                        latestDynWhereSnap = pair.Snapshot;
                        hasDynWhere = true;
                    }),
                    Fail));
            }

            if (_reactiveInMemoryFilter is not null)
            {
                subs.Add(_reactiveInMemoryFilter.InScope(QueryScope).Subscribe(
                    rf => ApplyParameterUpdate(() =>
                    {
                        latestDynFilter = _inMemoryFilter is null ? rf : row => _inMemoryFilter(row) && rf(row);
                        hasDynFilter = true;
                    }),
                    Fail));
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
                    deliveryQueue.Clear();
                }

                subs.Dispose();
                CleanupUpstream();
            });
        });
    }

    private readonly record struct BoundSubsetLease(
        IDisposable Handle,
        LiveSubset Subset,
        Func<TRow, bool>? Filter,
        IReadOnlyList<InMemoryColumnClause>? ExtraClauses = null,
        LiveSubset? DirectSubset = null);

    private abstract record SubsetPipelinePhase
    {
        public BoundSubsetLease? CurrentLease => this switch
        {
            InitialLoading i => i.Current,
            Active a => a.Current,
            _ => null,
        };

        public sealed record Unbound : SubsetPipelinePhase;

        public sealed record InitialLoading(BoundSubsetLease Current) : SubsetPipelinePhase;

        public sealed record Active(BoundSubsetLease Current, BoundSubsetLease? Revalidating = null) : SubsetPipelinePhase;

        public sealed record Stopped : SubsetPipelinePhase;
    }

    private sealed class LeaseHandleBox
    {
        public IDisposable? Handle { get; set; }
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
        var canHaveWindow = _limit is not null || _offset is > 0 || _directSubset?.Limit is not null || _directSubset?.Offset is > 0 || _reactiveSubset is not null;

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
        SubsetPipelinePhase leasePhase = new SubsetPipelinePhase.Unbound();

        var activeRowSourceKind = EagerUpstreamKind.Unattached;
        IRegisteredTableIndex<TRow, TKey>? activeRowSourceIndex = null;
        BehaviorSubject<object>? activeRowTokenSubject = null;
        BehaviorSubject<OrderedWindowRequest<TRow>>? activeRowWindowSubject = null;
        var suppressRowSourceReconcile = false;
        long activeRowSourceId = 0;
        long nextRowSourceId = 0;

        object?[]? lastParamSnapshot = null;
        PreparedPredicate<TRow>? lastDynWhere = null;
        object?[]? lastDynWhereSnap = null;
        Func<TRow, bool>? lastDynamicFilter = null;
        LiveSubset? lastDirectSubset = _directSubset;
        var hasParamState = false;

        var skipInitialReport = options.OnUntranslated is not null
            && _reactiveSubset is null
            && (_where is null || _where.CanCaptureInitialSynchronously)
            && (_reactiveWhere is null || TryCaptureInitialDynamicWhere(out _, out _));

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

        void AttachFullTableRowsUnderGate()
        {
            var myId = ++nextRowSourceId;
            activeRowSourceId = myId;
            activeRowSourceKind = EagerUpstreamKind.FullTable;
            activeRowSourceIndex = null;
            upstreamRows.Clear();

            var prevSuppress = suppressRowSourceReconcile;
            suppressRowSourceReconcile = true;
            try
            {
                rowsSub = table.SubscribeEffectiveRowsUnderGate(new RowsObserver(
                    changes =>
                    {
                        using (scope.Enter())
                        {
                            if (Volatile.Read(ref stopped) || myId != activeRowSourceId)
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

                            if (!suppressRowSourceReconcile)
                            {
                                ReconcileUnderGate();
                                Drain();
                            }
                        }
                    },
                    OnTerminalError,
                    () =>
                    {
                        using (scope.Enter())
                        {
                            if (myId != activeRowSourceId)
                            {
                                return;
                            }

                            EnqueueCompleted();
                            Drain();
                        }
                    }));
            }
            finally
            {
                suppressRowSourceReconcile = prevSuppress;
            }
        }

        void SyncRowSourceToCurrentLeaseUnderGate()
        {
            if (!table.HasRegisteredIndexes)
            {
                return;
            }

            if (leasePhase.CurrentLease is not { } active)
            {
                return;
            }

            var activeDs = active.DirectSubset ?? lastDirectSubset;
            var effLimit = _limit ?? activeDs?.Limit;
            var effOffset = _offset ?? activeDs?.Offset;
            TryResolveSingleInMemoryPrimaryOrder(table, activeDs, out var primaryOrd, out var customOrdCmp);

            EagerUpstreamKind desiredKind;
            IRegisteredTableIndex<TRow, TKey>? desiredIndex = null;
            object? desiredToken = null;
            OrderedWindowRequest<TRow> desiredWinReq = default;

            if (InMemoryIndexPlanner.TrySelectBestIndexPlan(
                active.Subset.Where,
                active.ExtraClauses,
                table,
                primaryOrd,
                customOrdCmp,
                hasLimit: effLimit is not null,
                allowOrderedWindow: table.IsEagerSyncedUnderGate,
                out var matchedIdx,
                out var matchedTokenOrPlan,
                out var isOrderedWin,
                out _))
            {
                if (isOrderedWin)
                {
                    desiredKind = EagerUpstreamKind.RegisteredOrderedWindow;
                    desiredIndex = matchedIdx;
                    desiredWinReq = new OrderedWindowRequest<TRow>(matchedTokenOrPlan, effOffset ?? 0, effLimit!.Value, active.Filter);
                }
                else
                {
                    desiredKind = EagerUpstreamKind.RegisteredIndex;
                    desiredIndex = matchedIdx;
                    desiredToken = matchedTokenOrPlan;
                }
            }
            else
            {
                desiredKind = EagerUpstreamKind.FullTable;
            }

            if (desiredKind == EagerUpstreamKind.RegisteredIndex
                && activeRowSourceKind == EagerUpstreamKind.RegisteredIndex
                && ReferenceEquals(desiredIndex, activeRowSourceIndex)
                && activeRowTokenSubject is not null)
            {
                var prevSuppress = suppressRowSourceReconcile;
                suppressRowSourceReconcile = true;
                try
                {
                    activeRowTokenSubject.OnNext(desiredToken!);
                }
                finally
                {
                    suppressRowSourceReconcile = prevSuppress;
                }

                return;
            }

            if (desiredKind == EagerUpstreamKind.RegisteredOrderedWindow
                && activeRowSourceKind == EagerUpstreamKind.RegisteredOrderedWindow
                && ReferenceEquals(desiredIndex, activeRowSourceIndex)
                && activeRowWindowSubject is not null)
            {
                var prevSuppress = suppressRowSourceReconcile;
                suppressRowSourceReconcile = true;
                try
                {
                    activeRowWindowSubject.OnNext(desiredWinReq);
                }
                finally
                {
                    suppressRowSourceReconcile = prevSuppress;
                }

                return;
            }

            if (desiredKind == EagerUpstreamKind.FullTable && activeRowSourceKind == EagerUpstreamKind.FullTable)
            {
                return;
            }

            var oldSub = rowsSub;
            var oldTok = activeRowTokenSubject;
            var oldWin = activeRowWindowSubject;
            rowsSub = null;
            activeRowTokenSubject = null;
            activeRowWindowSubject = null;
            activeRowSourceKind = EagerUpstreamKind.Unattached;
            activeRowSourceIndex = null;
            activeRowSourceId = -1;

            oldSub?.Dispose();
            oldTok?.Dispose();
            oldWin?.Dispose();

            if (desiredKind == EagerUpstreamKind.FullTable)
            {
                AttachFullTableRowsUnderGate();
                return;
            }

            var myId = ++nextRowSourceId;
            activeRowSourceId = myId;
            activeRowSourceKind = desiredKind;
            activeRowSourceIndex = desiredIndex;
            upstreamRows.Clear();

            IObservable<IChangeSet<TRow, TKey>> idxStream;
            if (desiredKind == EagerUpstreamKind.RegisteredIndex)
            {
                activeRowTokenSubject = new BehaviorSubject<object>(desiredToken!);
                idxStream = desiredIndex!.LookupReactive(table, activeRowTokenSubject);
            }
            else
            {
                activeRowWindowSubject = new BehaviorSubject<OrderedWindowRequest<TRow>>(desiredWinReq);
                idxStream = desiredIndex!.WatchOrderedWindow(table, activeRowWindowSubject);
            }

            var prevSup = suppressRowSourceReconcile;
            suppressRowSourceReconcile = true;
            try
            {
                rowsSub = idxStream.Subscribe(
                    changes =>
                    {
                        using (scope.Enter())
                        {
                            if (Volatile.Read(ref stopped) || myId != activeRowSourceId)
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

                            if (!suppressRowSourceReconcile)
                            {
                                ReconcileUnderGate();
                                Drain();
                            }
                        }
                    },
                    OnTerminalError,
                    () =>
                    {
                        using (scope.Enter())
                        {
                            if (myId != activeRowSourceId)
                            {
                                return;
                            }

                            EnqueueCompleted();
                            Drain();
                        }
                    });
            }
            finally
            {
                suppressRowSourceReconcile = prevSup;
            }
        }

        void ReconcileUnderGate()
        {
            if (Volatile.Read(ref stopped) || leasePhase.CurrentLease is not { } active)
            {
                return;
            }

            if (activeRowSourceKind == EagerUpstreamKind.RegisteredOrderedWindow)
            {
                var winTarget = new Dictionary<TKey, TRow>(upstreamRows, keyComparer);
                var winDiff = DiffSnapshots(emitted, winTarget, rowComparer);
                if (winDiff is { Count: > 0 })
                {
                    EnqueueChanges(winDiff);
                }

                return;
            }

            var activeSubset = active.Subset;
            var activeFilter = active.Filter;
            var activeDs = active.DirectSubset ?? lastDirectSubset;
            var currentLimit = _limit ?? activeDs?.Limit;
            var currentOffset = _offset ?? activeDs?.Offset;
            var currentHasWindow = currentLimit is not null || currentOffset is > 0;

            Dictionary<TKey, TRow> target;
            if (!currentHasWindow)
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
                var retained = (!table.IsEagerSyncedUnderGate && activeSubset.Offset is > 0)
                    ? table.GetSubsetRetainedKeysUnderGate(activeSubset)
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

                var effectiveOffset = serverAppliedOffset ? 0 : (currentOffset ?? 0);
                var effectiveOrder = _explicitOrder
                    ?? (_orders.Count > 0 ? BuildComparer(_orders) : null)
                    ?? (activeSubset is { OrderBy.Count: > 0 } activeOrderSubset
                        ? new LiveOrder<TRow>((a, b) => LiveSubsetEvaluator.CompareOrder(a, b, activeOrderSubset.OrderBy, resolver, out _))
                        : (lastDirectSubset is { OrderBy.Count: > 0 } ds
                            ? new LiveOrder<TRow>((a, b) => LiveSubsetEvaluator.CompareOrder(a, b, ds.OrderBy, resolver, out _))
                            : null));
                target = SliceWindow(matching, effectiveOrder, effectiveOffset, currentLimit, keyComparer);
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
            if (ex is NotSupportedException)
            {
                OnTerminalError(ex);
                return;
            }

            // Surface on queryStatus (and table.Error) without tearing down Rx observer unless strict translation failed.
            queryStatus.SetLocalError(ex);
        }

        void ApplyParameterState(
            object?[] snap,
            Func<TRow, bool>? dynamicFilter,
            LiveSubset? directSubset = null,
            bool isOverlayRefresh = false,
            PreparedPredicate<TRow>? dynWhere = null,
            object?[]? dynWhereSnap = null)
        {
            var markLoadedAfterGate = false;
            using (scope.Enter())
            {
                if (Volatile.Read(ref stopped) || leasePhase is SubsetPipelinePhase.Stopped)
                {
                    return;
                }

                lastParamSnapshot = snap;
                lastDynWhere = dynWhere;
                lastDynWhereSnap = dynWhereSnap;
                lastDynamicFilter = dynamicFilter;
                lastDirectSubset = directSubset ?? _directSubset;
                hasParamState = true;

                LiveSubset nextSubset;
                Func<TRow, bool>? nextFilter;
                IReadOnlyList<InMemoryColumnClause>? nextExtraClauses;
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

                    var currentHasWindow = (_limit ?? lastDirectSubset?.Limit) is not null || (_offset ?? lastDirectSubset?.Offset) is > 0;
                    var overlayCount = currentHasWindow ? table.ActiveOverlayKeyCountUnderGate : 0;
                    (nextSubset, nextFilter, nextExtraClauses) = BuildSubsetAndFilter(
                        snap,
                        dynamicFilter,
                        resolver,
                        opt,
                        overlayCount,
                        lastDirectSubset,
                        dynWhere,
                        dynWhereSnap);
                }
                catch (Exception ex)
                {
                    EnqueueError(ex);
                    goto DrainAfterGate;
                }

                switch (leasePhase)
                {
                    case SubsetPipelinePhase.Unbound:
                    case SubsetPipelinePhase.InitialLoading:
                    {
                        var prevHandle = leasePhase is SubsetPipelinePhase.InitialLoading prevInit ? prevInit.Current.Handle : null;
                        prevHandle?.Dispose();

                        PublishActiveReactiveOrder(lastDirectSubset, resolver);
                        var box = new LeaseHandleBox();
                        var acquired = table.AcquireSubsetUnderGate(
                            nextSubset,
                            onLoaded: () =>
                            {
                                var transitionedToActive = false;
                                using (scope.Enter())
                                {
                                    if (Volatile.Read(ref stopped) || box.Handle is null)
                                    {
                                        return;
                                    }

                                    if (leasePhase is SubsetPipelinePhase.InitialLoading initNow
                                        && ReferenceEquals(initNow.Current.Handle, box.Handle))
                                    {
                                        leasePhase = new SubsetPipelinePhase.Active(initNow.Current);
                                        transitionedToActive = true;
                                    }
                                    else if (leasePhase is not SubsetPipelinePhase.Active activeNow
                                             || !ReferenceEquals(activeNow.Current.Handle, box.Handle))
                                    {
                                        return;
                                    }

                                    SyncRowSourceToCurrentLeaseUnderGate();
                                    ReconcileUnderGate();
                                    Drain();
                                }

                                if (transitionedToActive)
                                {
                                    queryStatus.MarkLoaded();
                                }
                            },
                            onError: OnSubsetError,
                            out var alreadyLoaded);

                        box.Handle = acquired;
                        var bound = new BoundSubsetLease(acquired, nextSubset, nextFilter, nextExtraClauses, lastDirectSubset);
                        leasePhase = alreadyLoaded
                            ? new SubsetPipelinePhase.Active(bound)
                            : new SubsetPipelinePhase.InitialLoading(bound);
                        SyncRowSourceToCurrentLeaseUnderGate();
                        ReconcileUnderGate();
                        break;
                    }

                    case SubsetPipelinePhase.Active active when Equals(nextSubset, active.Current.Subset):
                    {
                        active.Revalidating?.Handle.Dispose();
                        leasePhase = new SubsetPipelinePhase.Active(active.Current with
                        {
                            Filter = nextFilter,
                            ExtraClauses = nextExtraClauses,
                            DirectSubset = lastDirectSubset,
                        });
                        PublishActiveReactiveOrder(lastDirectSubset, resolver);
                        SyncRowSourceToCurrentLeaseUnderGate();
                        ReconcileUnderGate();
                        break;
                    }

                    case SubsetPipelinePhase.Active active:
                    {
                        // Cancel any superseded in-flight pending lease while keeping active.Current displayed.
                        active.Revalidating?.Handle.Dispose();
                        leasePhase = active with { Revalidating = null };

                        var box = new LeaseHandleBox();
                        var capturedSubset = nextSubset;
                        var capturedFilter = nextFilter;
                        var capturedExtra = nextExtraClauses;
                        var capturedDirectOrderSubset = lastDirectSubset;
                        var candidateHandle = table.AcquireSubsetUnderGate(
                            capturedSubset,
                            onLoaded: () =>
                            {
                                using (scope.Enter())
                                {
                                    if (Volatile.Read(ref stopped) || box.Handle is null)
                                    {
                                        return;
                                    }

                                    if (leasePhase is SubsetPipelinePhase.Active { Revalidating: { } rev } activeNow
                                        && ReferenceEquals(rev.Handle, box.Handle))
                                    {
                                        var old = activeNow.Current.Handle;
                                        leasePhase = new SubsetPipelinePhase.Active(rev);
                                        PublishActiveReactiveOrder(capturedDirectOrderSubset, resolver);
                                        SyncRowSourceToCurrentLeaseUnderGate();
                                        ReconcileUnderGate();
                                        old.Dispose();
                                    }
                                    else if (leasePhase is SubsetPipelinePhase.Active activeSame
                                             && ReferenceEquals(activeSame.Current.Handle, box.Handle))
                                    {
                                        SyncRowSourceToCurrentLeaseUnderGate();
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

                        box.Handle = candidateHandle;
                        var candidate = new BoundSubsetLease(candidateHandle, capturedSubset, capturedFilter, capturedExtra, capturedDirectOrderSubset);
                        if (alreadyLoaded)
                        {
                            var old = active.Current.Handle;
                            leasePhase = new SubsetPipelinePhase.Active(candidate);
                            PublishActiveReactiveOrder(capturedDirectOrderSubset, resolver);
                            SyncRowSourceToCurrentLeaseUnderGate();
                            ReconcileUnderGate();
                            old.Dispose();
                        }
                        else
                        {
                            leasePhase = new SubsetPipelinePhase.Active(active.Current, candidate);
                        }

                        break;
                    }
                }

            DrainAfterGate:
                markLoadedAfterGate = leasePhase is SubsetPipelinePhase.Active;
                Drain();
            }

            if (markLoadedAfterGate)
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
            activeRowTokenSubject?.Dispose();
            activeRowTokenSubject = null;
            activeRowWindowSubject?.Dispose();
            activeRowWindowSubject = null;

            IDisposable? p = null;
            IDisposable? a = null;
            using (scope.Enter())
            {
                switch (leasePhase)
                {
                    case SubsetPipelinePhase.InitialLoading init:
                        a = init.Current.Handle;
                        break;
                    case SubsetPipelinePhase.Active active:
                        a = active.Current.Handle;
                        p = active.Revalidating?.Handle;
                        break;
                }

                leasePhase = new SubsetPipelinePhase.Stopped();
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
                if (!table.HasRegisteredIndexes)
                {
                    AttachFullTableRowsUnderGate();
                }

                if (canHaveWindow)
                {
                    overlaySub = table.SubscribeOverlayKeyCountUnderGate(_ =>
                    {
                        if (hasParamState && !Volatile.Read(ref stopped))
                        {
                            ApplyParameterState(
                                lastParamSnapshot!,
                                lastDynamicFilter,
                                lastDirectSubset,
                                isOverlayRefresh: true,
                                dynWhere: lastDynWhere,
                                dynWhereSnap: lastDynWhereSnap);
                        }
                    });
                }
            }

            if (_reactiveSubset is null && _where is null && _reactiveWhere is null && _reactiveInMemoryFilter is null)
            {
                ApplyParameterState([], _inMemoryFilter, _directSubset);
            }
            else
            {
                var dsStream = _reactiveSubset is not null ? _reactiveSubset.InScope(QueryScope).Select(static s => (LiveSubset?)s) : Observable.Return(_directSubset);
                var snapStream = _where is not null ? _where.ObserveParameters(QueryScope) : Observable.Return(Array.Empty<object?>());
                var dynWhereStream = ObserveDynamicWhere();
                var filterStream = _reactiveInMemoryFilter is not null
                    ? _reactiveInMemoryFilter.InScope(QueryScope).Select(rf => (Func<TRow, bool>?)(_inMemoryFilter is null ? rf : row => _inMemoryFilter(row) && rf(row)))
                    : Observable.Return(_inMemoryFilter);

                paramsSub = dsStream
                    .CombineLatest(snapStream, dynWhereStream, filterStream, static (ds, snap, dw, rf) => (ds, snap, dw, rf))
                    .Subscribe(
                        t => ApplyParameterState(t.snap, t.rf, t.ds, dynWhere: t.dw.Prepared, dynWhereSnap: t.dw.Snapshot),
                        OnTerminalError);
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

        // Rows past this many positions are outside the window; null when there is no limit (offset only).
        long? windowEnd = limit is { } max ? (long)offset + max : null;

        return Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var gate = new Lock();

            // Incremental state: every upstream row, kept sorted by (order, key, insertion sequence) so a change
            // costs O(log n) to place instead of re-sorting the whole input. The sequence makes the order total
            // even when keys are not comparable, which SortedSet needs to keep rows that tie.
            var entryComparer = new WindowEntryComparer(order);
            var entries = new Dictionary<TKey, WindowEntry>(keyComparer);
            var sorted = new SortedSet<WindowEntry>(entryComparer);
            var emitted = new Dictionary<TKey, TRow>(keyComparer);
            long nextSequence = 0;

            // The last row inside a full window. When every changed row sorts after it both before and after the
            // change, the window's rows are untouched and the batch emits nothing without being sliced.
            WindowEntry? boundary = null;

            // The SortedSet constructor sorts once and builds a balanced tree in O(n), far cheaper than n inserts.
            void Rebuild() => sorted = new SortedSet<WindowEntry>(entries.Values, entryComparer);

            return source.Subscribe(
                changes =>
                {
                    ChangeSet<TRow, TKey>? diff = null;
                    lock (gate)
                    {
                        // A batch that rewrites a large share of the rows (the initial load, a reset) is cheaper to
                        // apply to the key map and re-sort in one pass than to place row by row.
                        var rebuild = changes.Count > 32 && changes.Count >= entries.Count / 2;
                        var windowTouched = rebuild || boundary is null;
                        foreach (var c in changes)
                        {
                            var existed = entries.Remove(c.Key, out var previous);
                            if (existed)
                            {
                                windowTouched = windowTouched || entryComparer.Compare(previous, boundary.GetValueOrDefault()) <= 0;

                                // A comparer that is not deterministic can leave the entry unfindable; fall back
                                // to re-sorting from the key map rather than letting the set drift.
                                rebuild = rebuild || !sorted.Remove(previous);
                            }

                            if (c.Reason == ChangeReason.Remove)
                            {
                                continue;
                            }

                            var next = new WindowEntry(c.Key, c.Current, existed ? previous.Sequence : nextSequence++);
                            entries[c.Key] = next;
                            if (!rebuild)
                            {
                                sorted.Add(next);
                            }

                            windowTouched = windowTouched || entryComparer.Compare(next, boundary.GetValueOrDefault()) <= 0;
                        }

                        if (rebuild)
                        {
                            Rebuild();
                            windowTouched = true;
                        }

                        if (windowTouched)
                        {
                            var target = new Dictionary<TKey, TRow>(keyComparer);
                            boundary = null;
                            long position = 0;
                            foreach (var entry in sorted)
                            {
                                if (windowEnd is { } end && position >= end)
                                {
                                    break;
                                }

                                if (position >= offset)
                                {
                                    target[entry.Key] = entry.Row;
                                }

                                position++;
                                if (windowEnd is { } last && position == last)
                                {
                                    boundary = entry;
                                }
                            }

                            diff = DiffSnapshots(emitted, target, rowComparer);
                        }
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

    /// <summary>One row held by <see cref="ApplyWindowOperator"/>'s sorted state.</summary>
    /// <param name="Sequence">Insertion order of the key, kept across updates; the last tie-breaker.</param>
    private readonly record struct WindowEntry(TKey Key, TRow Row, long Sequence);

    /// <summary>
    /// Orders <see cref="WindowEntry"/>s by the query order, then by key (as <see cref="SliceWindow"/> does), then by
    /// <see cref="WindowEntry.Sequence"/> so two distinct rows never compare equal.
    /// </summary>
    private sealed class WindowEntryComparer(IComparer<TRow>? order) : IComparer<WindowEntry>
    {
        private static readonly Comparer<TKey> KeyTieBreaker = Comparer<TKey>.Default;

        // Comparer<TKey>.Default throws ArgumentException for keys that implement neither comparable interface. The
        // first throw turns key comparison off for TKey; every earlier attempt also threw (and counted as a tie), so
        // ordering is stable. Any other exception from a key's CompareTo propagates and errors the query.
        private static volatile bool KeysComparable = true;

        public int Compare(WindowEntry x, WindowEntry y)
        {
            var c = order?.Compare(x.Row, y.Row) ?? 0;
            if (c != 0)
            {
                return c;
            }

            if (KeysComparable)
            {
                try
                {
                    c = KeyTieBreaker.Compare(x.Key, y.Key);
                }
                catch (ArgumentException)
                {
                    KeysComparable = false;
                    c = 0;
                }

                if (c != 0)
                {
                    return c;
                }
            }

            return x.Sequence.CompareTo(y.Sequence);
        }
    }

    internal sealed record OrderSpec(
        LiveOrderClause? PushdownClause,
        LiveUntranslatedFragment? Untranslated,
        Func<LiveOrder<TRow>?, LiveOrder<TRow>> ApplyComparer,
        LiveOrderClause? InMemoryOrderClause = null,
        object? CustomComparer = null);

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

            if (error is not null)
            {
                LiveSetLog.TableFailed(table.Scope.Log, $"A query on ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>", error);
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
