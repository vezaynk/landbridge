using DynamicData;
using DynamicData.Kernel;

namespace LiveSet.Sharing;

/// <summary>Queries over a shared table's singleton <see cref="ILiveCollection{TRow, TKey}"/> (spec §4.2, §7).</summary>
public static class SharedQueryExtensions
{
    /// <summary>Starts a source-tracked query over <paramref name="collection"/>'s synced rows.</summary>
    public static LiveStream<TRow, TKey> Query<TRow, TKey>(this ILiveCollection<TRow, TKey> collection)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(collection);
        return new LiveStream<TRow, TKey>(collection.Connect(), [collection]);
    }

    /// <summary>Observes <paramref name="key"/> in <paramref name="collection"/> (replays <see cref="Optional{T}.None"/> immediately if absent).</summary>
    public static IObservable<Optional<TRow>> Watch<TRow, TKey>(
        this ILiveCollection<TRow, TKey> collection, TKey key, IEqualityComparer<TRow>? comparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(collection);
        return collection.Connect().Watch(key, comparer);
    }

    /// <summary>Starts a filtered <see cref="LiveStream{T, TKey}"/> over <paramref name="collection"/>.</summary>
    public static LiveStream<TRow, TKey> Where<TRow, TKey>(this ILiveCollection<TRow, TKey> collection, Func<TRow, bool> predicate)
        where TRow : notnull
        where TKey : notnull =>
        collection.Query().Where(predicate);

    /// <summary>Projects each row of <paramref name="collection"/> into a <see cref="LiveStream{T, TKey}"/>.</summary>
    public static LiveStream<TResult, TKey> Select<TRow, TKey, TResult>(
        this ILiveCollection<TRow, TKey> collection, Func<TRow, TResult> selector)
        where TRow : notnull
        where TKey : notnull
        where TResult : notnull =>
        collection.Query().Select(selector);

    /// <summary>
    /// The synced rows of <paramref name="collection"/> matching <paramref name="match"/>, read from the index. The index is
    /// shared by every query on the same collection instance.
    /// </summary>
    public static LiveStream<TRow, TKey> Where<TRow, TKey, TValue>(
        this ILiveCollection<TRow, TKey> collection, LiveIndexMatch<TRow, TValue> match)
        where TRow : notnull
        where TKey : notnull
        where TValue : notnull
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(match);
        return new LiveStream<TRow, TKey>(LiveIndexHost<TRow, TKey, TValue>.For(collection, match.Index, collection.Connect).Lookup(match.Value), [collection]);
    }
}
