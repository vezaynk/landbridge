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

/// <summary>
/// The groups of one index over one table or collection, built on first use and dropped with the last query. Shared by
/// every query on the index, so nothing one row or one query does can stop it for the others: a row whose value is null
/// or whose selector throws joins no group (a throw fails the queries on the index, as a throwing <c>Where</c>
/// predicate fails its query, until the row changes or leaves), and a query whose subscriber throws ends on its own.
/// </summary>
internal sealed class LiveIndexHost<TRow, TKey, TValue>
    where TRow : notnull
    where TKey : notnull
    where TValue : notnull
{
    private static readonly ConditionalWeakTable<object, Dictionary<object, object>> Hosts = new();

    private readonly Lock _gate = new();
    private readonly Func<IObservable<IChangeSet<TRow, TKey>>> _connect;
    private readonly Func<TRow, TValue> _selector;
    private Built? _built;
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
                host = new LiveIndexHost<TRow, TKey, TValue>(connect, index.Selector);
                hosts.Add(index, host);
            }

            return (LiveIndexHost<TRow, TKey, TValue>)host;
        }
    }

    public IObservable<IChangeSet<TRow, TKey>> Lookup(IObservable<TValue> value) =>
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
                var rows = ObservableCacheEx.Switch(value.DistinctUntilChanged().Select(v => Group(built.Groups, v)));
                var failures = built.Failure
                    .Where(error => error is not null)
                    .Take(1)
                    .SelectMany(error => Observable.Throw<IChangeSet<TRow, TKey>>(error!));
                subscription.Disposable = rows.Merge(failures).SubscribeSafe(new GuardedObserver<IChangeSet<TRow, TKey>>(observer, Fault));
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
    private static IObservable<IChangeSet<TRow, TKey>> Group(IObservableCache<IGroup<TRow, TKey, Slot>, Slot> groups, TValue value) =>
        ObservableCacheEx.Switch(groups.Watch(new Slot(value)).Select(change => change.Reason == ChangeReason.Remove
            ? Observable.Empty<IChangeSet<TRow, TKey>>()
            : change.Current.Cache.Connect()));

    private Built Acquire()
    {
        lock (_gate)
        {
            if (_built is null)
            {
                var built = new Built();
                built.Groups = _connect().Do(built.Track(_selector)).Group(row => SlotOf(row)).AsObservableCache();
                _built = built;
            }

            _references++;
            return _built;
        }
    }

    // Never throws into the shared grouping: a null value or a throwing selector puts the row in no group.
    private Slot SlotOf(TRow row)
    {
        try
        {
            return _selector(row) is { } value ? new Slot(value) : default;
        }
#pragma warning disable CA1031 // Reported to the queries by Built.Track.
        catch (Exception)
#pragma warning restore CA1031
        {
            return default;
        }
    }

    private void Release()
    {
        Built? drop = null;
        lock (_gate)
        {
            if (--_references == 0)
            {
                drop = _built;
                _built = null;
            }
        }

        drop?.Dispose();
    }

    /// <summary>A group key: an indexed value, or (default) no value, which no lookup matches.</summary>
    private readonly record struct Slot(TValue? Value);

    /// <summary>The groups, and the rows whose selector currently throws.</summary>
    private sealed class Built : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<TKey, Exception> _failures = [];

        public IObservableCache<IGroup<TRow, TKey, Slot>, Slot> Groups { get; set; } = null!;

        /// <summary>The first row failure while any row's selector throws, else null. Replays the current value.</summary>
        public System.Reactive.Subjects.BehaviorSubject<Exception?> Failure { get; } = new(null);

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

            if (!ReferenceEquals(first, Failure.Value))
            {
                Failure.OnNext(first);
            }
        };

        public void Dispose()
        {
            Groups.Dispose();
            Failure.Dispose();
        }
    }
}
