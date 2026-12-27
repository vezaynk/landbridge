using System.Diagnostics.CodeAnalysis;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// A scoped table: the current source's rows, restricted by the optional <c>VisibleWhen</c> predicate, with this scope's
/// optimistic overlay on top (spec §4.2, §6).
/// </summary>
public interface ILiveTable<TRow, TKey> : ILiveStatus
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Effective rows. Updates equal under the table's comparer are suppressed (<c>DistinctRecords</c>).</summary>
    IObservable<IChangeSet<TRow, TKey>> Connect();

    /// <summary>Effective rows with whether each is optimistic. A handoff to an equal synced row flips the flag only.</summary>
    IObservable<IChangeSet<LiveItem<TRow>, TKey>> ConnectWithMetadata();

    /// <summary>
    /// Gets the row with <paramref name="key"/> as it is shown now, with unsaved changes. Returns <see langword="false"/> if
    /// the table has no such row, or hasn't loaded it.
    /// </summary>
    bool TryGet(TKey key, [MaybeNullWhen(false)] out TRow row);

    /// <summary>
    /// Optimistically inserts <paramref name="row"/> and starts persisting it with the table's <c>OnInsert</c> handler.
    /// Throws <see cref="LiveMissingHandlerException"/>, with nothing applied, if the table has no insert handler.
    /// </summary>
    LiveTransaction Insert(TRow row);

    /// <summary>
    /// Optimistically puts <paramref name="row"/> in place of the row with its key, or adds it if there is none, and starts
    /// persisting it with the table's <c>OnUpsert</c> handler. Use it when the app can't tell whether the row exists. To
    /// change a row that is there, use <see cref="Update"/>, which saves only what changed. PostgREST, Supabase and local
    /// tables save it themselves. Throws
    /// <see cref="LiveMissingHandlerException"/>, with nothing applied, if the table has no upsert handler: LiveSet never
    /// falls back to an insert or update.
    /// </summary>
    LiveTransaction Upsert(TRow row);

    /// <summary>
    /// Optimistically applies <paramref name="change"/> and starts persisting it. Until the save finishes, the properties it
    /// changed keep the values it gave them, over whatever row the server sends; the others show the server's. It must be
    /// pure: LiveSet runs it again if an earlier change it was made on fails to save (spec §6.3). Throws
    /// <see cref="LiveMissingHandlerException"/>, with nothing applied, if the table has no <c>OnUpdate</c> handler, and
    /// <see cref="KeyNotFoundException"/> if the row is missing or not visible.
    /// </summary>
    LiveTransaction Update(TKey key, Func<TRow, TRow> change);

    /// <summary>
    /// Optimistically deletes the row and starts persisting it with the table's <c>OnDelete</c> handler. Throws
    /// <see cref="LiveMissingHandlerException"/>, with nothing applied, if the table has no delete handler, and
    /// <see cref="KeyNotFoundException"/> if the row is missing or not visible: use <see cref="TryDelete"/> if it may be.
    /// </summary>
    LiveTransaction Delete(TKey key);

    /// <summary>
    /// Deletes the row as <see cref="Delete"/> does, or returns <see langword="false"/>, with nothing saved, if it is missing
    /// or not visible. Use it when someone else may delete the row too: a row found with <see cref="TryGet"/> can be gone
    /// by the time <see cref="Delete"/> runs. <see langword="true"/> means that this scope showed the row, not that nobody else
    /// deleted it: two users who delete it at the same moment can both get <see langword="true"/>, and both saves succeed on a local table.
    /// Throws <see cref="LiveMissingHandlerException"/> as <see cref="Delete"/> does.
    /// </summary>
    /// <param name="key">The row's key.</param>
    /// <param name="transaction">The save, which can still fail. <see langword="null"/> if there was no such row.</param>
    bool TryDelete(TKey key, [NotNullWhen(true)] out LiveTransaction? transaction);

    /// <summary>Keys with at least one active transaction; replays the current set on subscribe.</summary>
    IObservable<IReadOnlySet<TKey>> PendingKeys { get; }

    /// <summary>
    /// The optional keyed service name when registered via <see cref="LiveSetBuilder.AddTable{TRow, TKey}(string, Func{TRow, TKey}, Action{LiveTableBuilder{TRow, TKey}}, string)"/>,
    /// or <see langword="null"/> for an unnamed table.
    /// </summary>
    string? Name { get; }

    /// <summary>
    /// The source key the current context resolved (the partition), or <see langword="null"/> before a context has
    /// resolved one. Two scopes with the same key are the same partition (spec §4.1).
    /// </summary>
    string? SourceKey { get; }
}

/// <summary>A row and whether it currently comes from a pending optimistic transaction.</summary>
public readonly record struct LiveItem<TRow>(TRow Value, bool IsOptimistic)
    where TRow : notnull;

/// <summary>Prerender hand-off for a scoped table (spec §8.3). Implemented by every <see cref="ILiveTable{TRow, TKey}"/>.</summary>
public interface ILiveTableSeeding<TRow>
    where TRow : notnull
{
    /// <summary>
    /// Captures the table's synced rows and resume token, or <see langword="null"/> if not synced or no context yet.
    /// With a <c>VisibleWhen</c> predicate, only visible rows are captured and the resume token is dropped.
    /// </summary>
    LiveSeed<TRow>? CreateSeed();

    /// <summary>
    /// Offers a seed before the table first connects. Used only if <see cref="LiveSeed{TRow}.SourceKey"/> matches the
    /// source the table resolves and the table hasn't connected yet; otherwise ignored. Returns whether it was used.
    /// Before the context is known it returns <see langword="false"/> (it can't tell yet) but keeps the seed: the first
    /// attach still uses it if the keys match, and a later call replaces it.
    /// </summary>
    bool TrySeed(LiveSeed<TRow> seed);
}
