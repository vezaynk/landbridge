using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using DynamicData;

namespace LiveSet;

/// <summary>
/// An equality index over one value of a row, like TanStack DB's <c>createIndex</c> (spec §7.4). Declare it once (a
/// <see langword="static readonly"/> field) and query with <c>table.Where(index.Is(value))</c>: instead of running a
/// predicate over every row for every query, the table groups its rows by the value once, and each query reads one group.
/// </summary>
/// <remarks>
/// The groups are built the first time a query on a table or collection uses the index and dropped when its last such
/// query unsubscribes. Building costs one pass over the rows; afterwards a row change touches only the groups it leaves
/// and joins, whatever the number of live queries. Identity is the <see cref="LiveIndex{TRow, TValue}"/> instance, so
/// share one instance rather than creating one per query.
/// </remarks>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TValue">The indexed value; compared with <see cref="EqualityComparer{T}.Default"/>.</typeparam>
public sealed class LiveIndex<TRow, TValue>
    where TRow : notnull
    where TValue : notnull
{
    /// <summary>Declares an index on the value <paramref name="selector"/> returns. The selector must be pure.</summary>
    public LiveIndex(Func<TRow, TValue> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        Selector = selector;
    }

    /// <summary>The indexed value of a row.</summary>
    public Func<TRow, TValue> Selector { get; }

    /// <summary>The condition "the indexed value equals <paramref name="value"/>", for <c>Where</c>.</summary>
    public LiveIndexMatch<TRow, TValue> Is(TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new LiveIndexMatch<TRow, TValue>(this, Observable.Return(value));
    }

    /// <summary>
    /// The condition "the indexed value equals the latest <paramref name="value"/>", for <c>Where</c>. A new value switches
    /// the query to its group in one step: the old group's rows are removed and the new group's added.
    /// </summary>
    public LiveIndexMatch<TRow, TValue> Is(IObservable<TValue> value)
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
    where TValue : notnull
{
    internal LiveIndexMatch(LiveIndex<TRow, TValue> index, IObservable<TValue> value)
    {
        Index = index;
        Value = value;
    }

    /// <summary>The index the condition reads.</summary>
    public LiveIndex<TRow, TValue> Index { get; }

    /// <summary>The value to match; the latest one applies.</summary>
    public IObservable<TValue> Value { get; }
}

/// <summary>Index-backed queries over tables and collections (spec §7.4).</summary>
public static class LiveIndexExtensions
{
    /// <summary>The rows of <paramref name="table"/> matching <paramref name="match"/>, read from the index.</summary>
    public static LiveStream<TRow, TKey> Where<TRow, TKey, TValue>(
        this ILiveTable<TRow, TKey> table, LiveIndexMatch<TRow, TValue> match)
        where TRow : notnull
        where TKey : notnull
        where TValue : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(match);
        return new LiveStream<TRow, TKey>(LiveIndexHost<TRow, TKey, TValue>.For(table, match.Index, table.Connect).Lookup(match.Value), [table]);
    }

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

/// <summary>The groups of one index over one table or collection, built on first use and dropped with the last query.</summary>
internal sealed class LiveIndexHost<TRow, TKey, TValue>
    where TRow : notnull
    where TKey : notnull
    where TValue : notnull
{
    private static readonly ConditionalWeakTable<object, Dictionary<object, object>> Hosts = new();

    private readonly Lock _gate = new();
    private readonly Func<IObservable<IChangeSet<TRow, TKey>>> _connect;
    private readonly Func<TRow, TValue> _selector;
    private IObservableCache<IGroup<TRow, TKey, TValue>, TValue>? _groups;
    private int _references;

    private LiveIndexHost(Func<IObservable<IChangeSet<TRow, TKey>>> connect, Func<TRow, TValue> selector)
    {
        _connect = connect;
        _selector = selector;
    }

    /// <summary>Whether the groups are currently built (for tests).</summary>
    internal bool IsBuilt
    {
        get
        {
            lock (_gate)
            {
                return _groups is not null;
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
                host = new LiveIndexHost<TRow, TKey, TValue>(connect, index.Selector);
                hosts.Add(index, host);
            }

            return (LiveIndexHost<TRow, TKey, TValue>)host;
        }
    }

    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<TValue> value) =>
        Observable.Create<IChangeSet<TRow, TKey>>(observer =>
        {
            var groups = Acquire();
            IDisposable subscription;
            try
            {
                subscription = ObservableCacheEx.Switch(value.DistinctUntilChanged().Select(v => Group(groups, v))).SubscribeSafe(observer);
            }
            catch
            {
                Release();
                throw;
            }

            return Disposable.Create(() =>
            {
                subscription.Dispose();
                Release();
            });
        });

    // The group's rows, or nothing while no row has the value. The group can disappear (its last row left) and come
    // back as a new instance, so follow it by value rather than holding on to one.
    private static IObservable<IChangeSet<TRow, TKey>> Group(IObservableCache<IGroup<TRow, TKey, TValue>, TValue> groups, TValue value) =>
        ObservableCacheEx.Switch(groups.Watch(value).Select(change => change.Reason == ChangeReason.Remove
            ? Observable.Empty<IChangeSet<TRow, TKey>>()
            : change.Current.Cache.Connect()));

    private IObservableCache<IGroup<TRow, TKey, TValue>, TValue> Acquire()
    {
        lock (_gate)
        {
            _groups ??= _connect().Group(_selector).AsObservableCache();
            _references++;
            return _groups;
        }
    }

    private void Release()
    {
        IObservableCache<IGroup<TRow, TKey, TValue>, TValue>? drop = null;
        lock (_gate)
        {
            if (--_references == 0)
            {
                drop = _groups;
                _groups = null;
            }
        }

        drop?.Dispose();
    }
}
