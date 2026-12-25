using DynamicData;

namespace LiveSet;

/// <summary>
/// A typed change stream paired with the <see cref="ILiveStatus"/> sources it reads, so <c>LiveQuery</c> can track
/// loading and errors automatically without an explicit <c>waitFor</c> list. Implements
/// <see cref="IObservable{T}"/> of <see cref="IChangeSet{TObject, TKey}"/>, so every DynamicData operator composes
/// directly on top of it.
/// </summary>
/// <typeparam name="T">The projected row or view type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public class LiveStream<T, TKey> : IObservable<IChangeSet<T, TKey>>
    where T : notnull
    where TKey : notnull
{
    private readonly IComparer<T>? _order;

    /// <summary>Creates a stream over <paramref name="changes"/> backed by <paramref name="sources"/>.</summary>
    public LiveStream(IObservable<IChangeSet<T, TKey>> changes, params IReadOnlyList<ILiveStatus> sources)
        : this(changes, sources, order: null)
    {
    }

    internal LiveStream(
        IObservable<IChangeSet<T, TKey>> changes,
        IReadOnlyList<ILiveStatus> sources,
        IComparer<T>? order,
        Func<IComparer<T>?>? dynamicOrderGetter = null,
        IObservable<IComparer<T>?>? orderChanges = null)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(sources);
        Changes = changes;
        Sources = sources;
        _order = order;
        DynamicOrderGetter = dynamicOrderGetter;
        OrderChanges = orderChanges;
    }

    /// <summary>The underlying change-set observable.</summary>
    public IObservable<IChangeSet<T, TKey>> Changes { get; private protected init; }

    /// <summary>The tables (or per-query subset statuses) whose sync status and errors govern this query.</summary>
    public IReadOnlyList<ILiveStatus> Sources { get; private protected init; }

    /// <summary>Optional sort comparer declared on the query (for example via <c>OrderBy</c> / <c>ThenBy</c> or <see cref="LiveSubset.OrderBy"/>).</summary>
    public IComparer<T>? Order => DynamicOrderGetter is not null ? DynamicOrderGetter() : _order;

    internal Func<IComparer<T>?>? DynamicOrderGetter { get; private protected init; }

    internal IObservable<IComparer<T>?>? OrderChanges { get; private protected init; }

    internal LiveStream<T, TKey> WithFilteredChanges(IObservable<IChangeSet<T, TKey>> filteredChanges) =>
        new(filteredChanges, Sources, _order, DynamicOrderGetter, OrderChanges);

    /// <summary>
    /// Loads the rows once and returns them as they are then: in the query's order and with unsaved changes. For code
    /// outside components, such as endpoints, background jobs and tests; a component shows live rows with <c>LiveQuery</c>.
    /// </summary>
    /// <remarks>
    /// Throws the source's error if the rows can't be loaded, and <see cref="OperationCanceledException"/> if
    /// <paramref name="cancellationToken"/> is cancelled first. A table keeps its rows only while something is subscribed
    /// to it, so each call can load them again.
    /// </remarks>
    public Task<IReadOnlyList<T>> ToListAsync(CancellationToken cancellationToken = default) =>
        LoadedRows<T, TKey>.ReadAsync(this, cancellationToken);

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<IChangeSet<T, TKey>> observer) => Changes.Subscribe(observer);

    /// <summary>Combines two source lists, preserving order and removing reference duplicates.</summary>
    internal static IReadOnlyList<ILiveStatus> MergeSources(IReadOnlyList<ILiveStatus> first, IReadOnlyList<ILiveStatus> second)
    {
        if (second.Count == 0)
        {
            return first;
        }

        if (first.Count == 0)
        {
            return second;
        }

        var merged = new List<ILiveStatus>(first.Count + second.Count);
        foreach (var item in first)
        {
            if (!ContainsReference(merged, item))
            {
                merged.Add(item);
            }
        }

        foreach (var item in second)
        {
            if (!ContainsReference(merged, item))
            {
                merged.Add(item);
            }
        }

        return merged;
    }

    private static bool ContainsReference(List<ILiveStatus> list, ILiveStatus candidate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], candidate))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Fluent, AOT-safe <see cref="IComparer{T}"/> builder using key selectors (<c>LiveOrder.By(...).ThenBy(...)</c>).
/// </summary>
/// <typeparam name="T">The row or view type to order.</typeparam>
public sealed class LiveOrder<T> : IComparer<T>
{
    private readonly Comparison<T> _comparison;

    internal LiveOrder(Comparison<T> comparison) => _comparison = comparison;

    /// <inheritdoc />
    public int Compare(T? x, T? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        return _comparison(x, y);
    }

    /// <summary>Chains a secondary ascending sort key.</summary>
    public LiveOrder<T> ThenBy<TKey>(Func<T, TKey> keySelector, IComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        var next = comparer ?? Comparer<TKey>.Default;
        var prev = _comparison;
        return new LiveOrder<T>((a, b) =>
        {
            var c = prev(a, b);
            return c != 0 ? c : next.Compare(keySelector(a), keySelector(b));
        });
    }

    /// <summary>Chains a secondary descending sort key.</summary>
    public LiveOrder<T> ThenByDescending<TKey>(Func<T, TKey> keySelector, IComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        var next = comparer ?? Comparer<TKey>.Default;
        var prev = _comparison;
        return new LiveOrder<T>((a, b) =>
        {
            var c = prev(a, b);
            return c != 0 ? c : next.Compare(keySelector(b), keySelector(a));
        });
    }

    /// <summary>Reverses the entire sort order.</summary>
    public LiveOrder<T> Reverse()
    {
        var prev = _comparison;
        return new LiveOrder<T>((a, b) => prev(b, a));
    }
}

/// <summary>Entry points for building <see cref="LiveOrder{T}"/> comparers.</summary>
public static class LiveOrder
{
    /// <summary>Orders items ascending by <paramref name="keySelector"/>.</summary>
    public static LiveOrder<T> By<T, TKey>(Func<T, TKey> keySelector, IComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        var cmp = comparer ?? Comparer<TKey>.Default;
        return new LiveOrder<T>((a, b) => cmp.Compare(keySelector(a), keySelector(b)));
    }

    /// <summary>Orders items descending by <paramref name="keySelector"/>.</summary>
    public static LiveOrder<T> ByDescending<T, TKey>(Func<T, TKey> keySelector, IComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        var cmp = comparer ?? Comparer<TKey>.Default;
        return new LiveOrder<T>((a, b) => cmp.Compare(keySelector(b), keySelector(a)));
    }
}
