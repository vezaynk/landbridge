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
    /// rolls the mutation back.
    /// </summary>
    ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken);
}
