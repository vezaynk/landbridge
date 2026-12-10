namespace LiveSet;

/// <summary>
/// Persistence for a local table (<see cref="LocalLiveSetExtensions.Local{TRow, TKey}(LiveTableBuilder{TRow, TKey}, Func{IServiceProvider, ILocalStore{TRow}})"/>).
/// Connectors such as <c>LiveSet.BrowserStorage</c> implement it; the local source does the rest (queries, optimistic
/// mutations, rollback).
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
public interface ILocalStore<TRow>
    where TRow : notnull
{
    /// <summary>Loads every stored row. Called once, when the table is first used in a scope.</summary>
    ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the stored rows with <paramref name="rows"/>. Called after each mutation, never concurrently. Throwing
    /// rolls the mutation back, and must mean nothing was written: honor <paramref name="cancellationToken"/> only
    /// before the write starts, and once it has, finish it (a write that lands after cancellation is undone).
    /// <paramref name="rows"/> is a transient read-only view valid only until the returned <see cref="ValueTask"/>
    /// completes; implementations must consume or snapshot it before returning.
    /// </summary>
    ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken);
}

/// <summary>
/// An <see cref="ILocalStore{TRow}"/> that can write only what changed (one record per row, like IndexedDB) instead of
/// every row. The local source calls <see cref="ApplyAsync"/> in place of <see cref="ILocalStore{TRow}.SaveAsync"/>,
/// including to undo an aborted write.
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public interface IIncrementalLocalStore<TRow, TKey> : ILocalStore<TRow>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>
    /// Stores <paramref name="upserts"/> and removes <paramref name="deletes"/>, atomically. Called after each mutation,
    /// never concurrently. Throwing rolls the mutation back, and must mean nothing was written: honor
    /// <paramref name="cancellationToken"/> only before the write starts, and once it has, finish it.
    /// </summary>
    ValueTask ApplyAsync(IReadOnlyCollection<TRow> upserts, IReadOnlyCollection<TKey> deletes, CancellationToken cancellationToken);
}

/// <summary>Reads what changed in a store; see <see cref="IWatchableLocalStore{TRow, TKey}"/>.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public delegate ValueTask<LocalStoreChanges<TRow, TKey>> LocalStoreChangeReader<TRow, TKey>(CancellationToken cancellationToken)
    where TRow : notnull
    where TKey : notnull;

/// <summary>
/// An <see cref="ILocalStore{TRow}"/> whose rows something else can change, such as another browser tab (TanStack DB's
/// cross-tab sync). The local source applies those changes to the table as synced data, under the same lock as its own
/// writes, so a pending optimistic change stays on top and its handler sees the new row.
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public interface IWatchableLocalStore<TRow, TKey> : ILocalStore<TRow>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>
    /// Starts watching, before the first <see cref="ILocalStore{TRow}.LoadAsync"/>. When the stored rows change
    /// elsewhere, call <paramref name="changed"/> with a reader for the new state (the local source runs it under its
    /// write lock). Don't report this store's own writes. Disposing the result stops watching. A watch that starts
    /// asynchronously should hold the store's first read until it is listening, so a change made in between is either
    /// in the read or reported.
    /// </summary>
    IDisposable Watch(Func<LocalStoreChangeReader<TRow, TKey>, Task> changed);
}

/// <summary>What a <see cref="LocalStoreChangeReader{TRow, TKey}"/> found: the stored state of the rows that changed.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public sealed class LocalStoreChanges<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>
    /// Creates the result: <paramref name="rows"/> as now stored and <paramref name="deletedKeys"/> removed. With
    /// <paramref name="isComplete"/>, <paramref name="rows"/> is every stored row (everything may have changed).
    /// </summary>
    public LocalStoreChanges(IReadOnlyList<TRow> rows, IReadOnlyList<TKey>? deletedKeys = null, bool isComplete = false)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Rows = rows;
        DeletedKeys = deletedKeys ?? [];
        IsComplete = isComplete;
    }

    /// <summary>The stored rows read. Rows equal to the table's are ignored.</summary>
    public IReadOnlyList<TRow> Rows { get; }

    /// <summary>Keys no longer stored.</summary>
    public IReadOnlyList<TKey> DeletedKeys { get; }

    /// <summary><see cref="Rows"/> is every stored row: any other row in the table was deleted.</summary>
    public bool IsComplete { get; }
}
