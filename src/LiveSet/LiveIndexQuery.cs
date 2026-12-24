using DynamicData;

namespace LiveSet;

/// <summary>
/// The rows that <c>table.Where(index.Is(value))</c> matches, with an optional order and page. The page is cut in memory
/// from the matching rows, so a change costs the rows it touches and never a scan of the table.
/// </summary>
/// <typeparam name="TRow">The table's row type.</typeparam>
/// <typeparam name="TKey">The table's key type.</typeparam>
public sealed class LiveIndexQuery<TRow, TKey> : LiveStream<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly IObservable<IChangeSet<TRow, TKey>> _matches;
    private readonly IEqualityComparer<TRow> _rowComparer;
    private readonly LiveOrder<TRow>? _order;
    private readonly int _offset;
    private readonly int? _limit;

    internal LiveIndexQuery(
        IObservable<IChangeSet<TRow, TKey>> matches,
        IReadOnlyList<ILiveStatus> sources,
        IEqualityComparer<TRow> rowComparer,
        LiveOrder<TRow>? order = null,
        int offset = 0,
        int? limit = null)
        : base(
            limit is null && offset == 0 ? matches : LiveTableQuery<TRow, TKey>.ApplyWindowOperator(matches, order, offset, limit, rowComparer),
            sources,
            order)
    {
        _matches = matches;
        _rowComparer = rowComparer;
        _order = order;
        _offset = offset;
        _limit = limit;
    }

    /// <summary>Keeps the rows that also match <paramref name="predicate"/>. It applies before the page is cut.</summary>
    public LiveIndexQuery<TRow, TKey> Where(Func<TRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new LiveIndexQuery<TRow, TKey>(_matches.Where(predicate), Sources, _rowComparer, _order, _offset, _limit);
    }

    /// <summary>Keeps the rows that also match <paramref name="predicate"/> and a reactive parameter. It applies before the page is cut.</summary>
    public LiveIndexQuery<TRow, TKey> Where<TVar>(IObservable<TVar> variable, Func<TRow, TVar, bool> predicate) =>
        new(_matches.Where(variable, predicate), Sources, _rowComparer, _order, _offset, _limit);

    /// <summary>Keeps the rows that also match <paramref name="predicate"/> and two reactive parameters. It applies before the page is cut.</summary>
    public LiveIndexQuery<TRow, TKey> Where<T1, T2>((IObservable<T1> First, IObservable<T2> Second) variables, Func<TRow, T1, T2, bool> predicate) =>
        new(_matches.Where(variables, predicate), Sources, _rowComparer, _order, _offset, _limit);

    /// <summary>Keeps the rows that also match <paramref name="predicate"/> and three reactive parameters. It applies before the page is cut.</summary>
    public LiveIndexQuery<TRow, TKey> Where<T1, T2, T3>((IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables, Func<TRow, T1, T2, T3, bool> predicate) =>
        new(_matches.Where(variables, predicate), Sources, _rowComparer, _order, _offset, _limit);

    /// <summary>The same as <see cref="Where(Func{TRow, bool})"/>.</summary>
    public LiveIndexQuery<TRow, TKey> Filter(Func<TRow, bool> predicate) => Where(predicate);

    /// <summary>The same as <see cref="Where{TVar}(IObservable{TVar}, Func{TRow, TVar, bool})"/>.</summary>
    public LiveIndexQuery<TRow, TKey> Filter<TVar>(IObservable<TVar> variable, Func<TRow, TVar, bool> predicate) => Where(variable, predicate);

    /// <summary>The same as <see cref="Where{T1, T2}(ValueTuple{IObservable{T1}, IObservable{T2}}, Func{TRow, T1, T2, bool})"/>.</summary>
    public LiveIndexQuery<TRow, TKey> Filter<T1, T2>((IObservable<T1> First, IObservable<T2> Second) variables, Func<TRow, T1, T2, bool> predicate) => Where(variables, predicate);

    /// <summary>The same as <see cref="Where{T1, T2, T3}(ValueTuple{IObservable{T1}, IObservable{T2}, IObservable{T3}}, Func{TRow, T1, T2, T3, bool})"/>.</summary>
    public LiveIndexQuery<TRow, TKey> Filter<T1, T2, T3>((IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables, Func<TRow, T1, T2, T3, bool> predicate) => Where(variables, predicate);

    /// <summary>Orders the query ascending by <paramref name="keySelector"/> (replacing any previous order).</summary>
    public LiveIndexQuery<TRow, TKey> OrderBy<TProp>(Func<TRow, TProp> keySelector, IComparer<TProp>? comparer = null) =>
        With(LiveOrder.By(keySelector, comparer));

    /// <summary>Orders the query descending by <paramref name="keySelector"/> (replacing any previous order).</summary>
    public LiveIndexQuery<TRow, TKey> OrderByDescending<TProp>(Func<TRow, TProp> keySelector, IComparer<TProp>? comparer = null) =>
        With(LiveOrder.ByDescending(keySelector, comparer));

    /// <summary>Appends an ascending sort key.</summary>
    public LiveIndexQuery<TRow, TKey> ThenBy<TProp>(Func<TRow, TProp> keySelector, IComparer<TProp>? comparer = null) =>
        With(_order is null ? LiveOrder.By(keySelector, comparer) : _order.ThenBy(keySelector, comparer));

    /// <summary>Appends a descending sort key.</summary>
    public LiveIndexQuery<TRow, TKey> ThenByDescending<TProp>(Func<TRow, TProp> keySelector, IComparer<TProp>? comparer = null) =>
        With(_order is null ? LiveOrder.ByDescending(keySelector, comparer) : _order.ThenByDescending(keySelector, comparer));

    /// <summary>Limits the query to the first <paramref name="count"/> rows. Without an order, rows are ordered by key.</summary>
    public LiveIndexQuery<TRow, TKey> Limit(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return new LiveIndexQuery<TRow, TKey>(_matches, Sources, _rowComparer, _order, _offset, count);
    }

    /// <summary>LINQ alias for <see cref="Limit"/>.</summary>
    public LiveIndexQuery<TRow, TKey> Take(int count) => Limit(count);

    /// <summary>Skips the first <paramref name="count"/> rows. Without an order, rows are ordered by key.</summary>
    public LiveIndexQuery<TRow, TKey> Offset(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new LiveIndexQuery<TRow, TKey>(_matches, Sources, _rowComparer, _order, count, _limit);
    }

    /// <summary>LINQ alias for <see cref="Offset"/>.</summary>
    public LiveIndexQuery<TRow, TKey> Skip(int count) => Offset(count);

    private LiveIndexQuery<TRow, TKey> With(LiveOrder<TRow> order) => new(_matches, Sources, _rowComparer, order, _offset, _limit);
}
