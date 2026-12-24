using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// "Read this table from its source again, starting now." <c>RefreshAsync</c> waits for one. A custom connector supports
/// <c>RefreshAsync</c> by making its fence an <see cref="ITxFence{TTxToken}"/> of <see cref="LiveRefresh"/>: start a new
/// read, and complete the wait when the table has its rows. A read that was already running doesn't count.
/// </summary>
public sealed class LiveRefresh
{
    private static long s_next;
    private volatile bool _isDelivered;

    internal LiveRefresh(long start) => Start = start;

    internal LiveRefresh()
        : this(NextStart())
    {
    }

    /// <summary>A read that started at or after this moment counts.</summary>
    internal long Start { get; }

    /// <summary>For a connector that marks the refresh itself when its rows are about to be delivered.</summary>
    internal bool IsDelivered
    {
        get => _isDelivered;
        set => _isDelivered = value;
    }

    /// <summary>The moment of a read that is about to start.</summary>
    internal static long NextStart() => Interlocked.Increment(ref s_next);
}

/// <summary>Collects rows that the server has confirmed, for <c>WriteBatch</c>. They are applied together.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public interface ILiveWriteBatch<in TRow, in TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Adds <paramref name="row"/>, or replaces the row with its key.</summary>
    void Upsert(TRow row);

    /// <summary>Adds or replaces each of <paramref name="rows"/>.</summary>
    void UpsertRange(IEnumerable<TRow> rows);

    /// <summary>Removes the row with <paramref name="key"/>.</summary>
    void Delete(TKey key);

    /// <summary>Removes the rows with <paramref name="keys"/>.</summary>
    void DeleteRange(IEnumerable<TKey> keys);
}

/// <summary>What a write did to one key.</summary>
internal readonly record struct LiveWrite<TRow, TKey>(TKey Key, bool Exists, TRow? Row);

/// <summary>A source that takes rows the app got from the server itself. Its fence implements this.</summary>
internal interface ILiveWriteTarget<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    Func<TRow, TKey> KeySelector { get; }

    /// <summary>Called when a handler starts. The result comes back with the rows that handler writes.</summary>
    object? BeginHandler();

    /// <summary>
    /// Gets a write ready. Called while the table's gate is held, so it must not call out or take locks.
    /// </summary>
    /// <param name="writes">The writes, one per key.</param>
    /// <param name="origin">The <see cref="BeginHandler"/> result, or null for a write from outside a handler.</param>
    /// <param name="isAwaited">Whether a transaction waits for the result of <see cref="ILiveDirectWrite.Deliver"/>.</param>
    ILiveDirectWrite Prepare(IReadOnlyList<LiveWrite<TRow, TKey>> writes, object? origin, bool isAwaited);
}

/// <summary>One write that is ready to go into a source's rows.</summary>
internal interface ILiveDirectWrite
{
    /// <summary>True from just before the batch that carries the write.</summary>
    bool IsDelivered { get; }

    /// <summary>Applies it, outside the table's gate. A result means there is something left to wait for.</summary>
    Func<TimeSpan, CancellationToken, Task>? Deliver();
}

internal sealed class LiveWriteBatch<TRow, TKey>(Func<TRow, TKey> keySelector) : ILiveWriteBatch<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly List<TKey> _order = [];
    private readonly Dictionary<TKey, LiveWrite<TRow, TKey>> _writes = [];

    public void Upsert(TRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var key = keySelector(row);
        ArgumentNullException.ThrowIfNull(key);
        Set(new(key, true, row));
    }

    public void UpsertRange(IEnumerable<TRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (var row in rows)
        {
            Upsert(row);
        }
    }

    public void Delete(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Set(new(key, false, default));
    }

    public void DeleteRange(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (var key in keys)
        {
            Delete(key);
        }
    }

    /// <summary>The last write to each key, in the order the keys were first named.</summary>
    public List<LiveWrite<TRow, TKey>> ToList() => _order.ConvertAll(key => _writes[key]);

    private void Set(LiveWrite<TRow, TKey> write)
    {
        if (!_writes.ContainsKey(write.Key))
        {
            _order.Add(write.Key);
        }

        _writes[write.Key] = write;
    }
}

internal static class LiveDirectWrites
{
    /// <summary>For a write after the table is gone, which can't say how long to wait.</summary>
    public static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Applies <paramref name="write"/> to the rows of the table's source, and retires the optimistic rows of
    /// <paramref name="transactions"/> with it.
    /// </summary>
    public static Func<TimeSpan, CancellationToken, Task>? OnTable<TRow, TKey>(
        LiveTable<TRow, TKey> table,
        IReadOnlyList<LiveTransaction>? transactions,
        LiveContext? originContext,
        Optional<TKey> contextKey,
        object? origin,
        Action<ILiveWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ILiveDirectWrite? prepared = null;
        var refresh = table.ExecuteDirectSourceWrite<ILiveWriteTarget<TRow, TKey>, List<LiveWrite<TRow, TKey>>, Func<TimeSpan, CancellationToken, Task>>(
            transactions,
            originContext,
            contextKey,
            resolveTarget: static fence => Target<TRow, TKey>(fence),
            collectOutsideGate: target => Collect(target, write) is { Count: > 0 } writes
                ? (writes, [.. writes.Select(static w => w.Key)], [.. writes.Where(static w => w.Exists).Select(static w => w.Key)])
                : null,
            prepareDelivery: (target, writes) =>
            {
                var next = prepared = target.Prepare(writes, origin, isAwaited: transactions is { Count: > 0 });
                return () => next.IsDelivered;
            },
            deliver: (_, _) => prepared!.Deliver());
        return refresh is null ? null : (fallbackTimeout, ct) => table.AwaitDirectWriteRefreshAsync(refresh, fallbackTimeout, ct);
    }

    /// <summary>The same for a handler whose table is not at hand.</summary>
    public static Func<TimeSpan, CancellationToken, Task>? OnFence<TRow, TKey>(
        object? fence, Action<Func<bool>>? registerProbe, object? origin, Action<ILiveWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(fence);
        var writes = Collect(target, write);
        if (writes.Count == 0)
        {
            return null;
        }

        var prepared = target.Prepare(writes, origin, isAwaited: true);
        registerProbe?.Invoke(() => prepared.IsDelivered);
        return prepared.Deliver();
    }

    public static LiveTable<TRow, TKey> Require<TRow, TKey>(ILiveTable<TRow, TKey> table, string method)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table as LiveTable<TRow, TKey>
            ?? throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support {method}.");
    }

    private static List<LiveWrite<TRow, TKey>> Collect<TRow, TKey>(ILiveWriteTarget<TRow, TKey> target, Action<ILiveWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        var batch = new LiveWriteBatch<TRow, TKey>(target.KeySelector);
        write(batch);
        return batch.ToList();
    }

    private static ILiveWriteTarget<TRow, TKey> Target<TRow, TKey>(object? fence)
        where TRow : notnull
        where TKey : notnull =>
        fence as ILiveWriteTarget<TRow, TKey>
        ?? throw new InvalidOperationException(
            $"The source of the {typeof(TRow).Name} table doesn't take rows from the app, so WriteUpsert, WriteDelete and WriteBatch don't work on it. " +
            "They are for Fetch, Postgrest and Supabase tables. On an Electric table the row arrives by itself: wait for it with WaitForTxAsync(txid).");
}
