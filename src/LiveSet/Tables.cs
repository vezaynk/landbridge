using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// A scoped table: the current collection, restricted by the optional <c>VisibleWhen</c> predicate, with this scope's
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

    /// <summary>The effective row, or none if missing or not visible.</summary>
    Optional<TRow> Lookup(TKey key);

    /// <summary>
    /// Optimistically inserts <paramref name="row"/> and starts persisting it with the table's <c>OnInsert</c> handler.
    /// Throws <see cref="LiveMissingHandlerException"/>, with nothing applied, if the table has no insert handler.
    /// </summary>
    LiveTransaction Insert(TRow row);

    /// <summary>
    /// Optimistically applies <paramref name="change"/> and starts persisting it. The lambda must be pure: it is replayed
    /// on every recompute of the key (spec §6.3). Throws <see cref="LiveMissingHandlerException"/>, with nothing applied, if
    /// the table has no <c>OnUpdate</c> handler, and <see cref="KeyNotFoundException"/> if the row is missing or not visible.
    /// </summary>
    LiveTransaction Update(TKey key, Func<TRow, TRow> change);

    /// <summary>
    /// Optimistically deletes the row and starts persisting it with the table's <c>OnDelete</c> handler. Throws
    /// <see cref="LiveMissingHandlerException"/>, with nothing applied, if the table has no delete handler, and
    /// <see cref="KeyNotFoundException"/> if the row is missing or not visible.
    /// </summary>
    LiveTransaction Delete(TKey key);

    /// <summary>Keys with at least one active transaction; replays the current set on subscribe.</summary>
    IObservable<IReadOnlySet<TKey>> PendingKeys { get; }
}

/// <summary>A row and whether it currently comes from a pending optimistic transaction.</summary>
public readonly record struct LiveItem<TRow>(TRow Value, bool IsOptimistic)
    where TRow : notnull;

/// <summary>
/// Read-only, singleton access to a pooled collection (spec §4.2): no overlay, no visibility filter. For trusted server
/// code only; never render a user's view from it.
/// </summary>
public interface ILiveCollection<TRow, TKey> : ILiveStatus
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>The synced rows. Subscribing holds a reference on the pooled collection until disposed.</summary>
    IObservable<IChangeSet<TRow, TKey>> Connect();

    /// <summary>The synced row, or none.</summary>
    Optional<TRow> Lookup(TKey key);
}

/// <summary>A reference on a pooled collection, held until disposed (spec §4.2).</summary>
public interface ILiveCollectionLease<TRow, TKey> : ILiveCollection<TRow, TKey>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>The source this lease reads.</summary>
    LiveSourceRef Source { get; }
}

/// <summary>Singleton access to the collections of a user-dependent table (spec §4.2).</summary>
public interface ILiveCollectionSource<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Leases the collection <paramref name="user"/> would read.</summary>
    ILiveCollectionLease<TRow, TKey> Acquire(System.Security.Claims.ClaimsPrincipal user);

    /// <summary>Leases the collection for <paramref name="source"/> (connectors add typed overloads).</summary>
    ILiveCollectionLease<TRow, TKey> Acquire(LiveSourceRef source);
}

/// <summary>Prerender hand-off for a scoped table (spec §8.3). Implemented by every <see cref="ILiveTable{TRow, TKey}"/>.</summary>
public interface ILiveTableSeeding<TRow>
    where TRow : notnull
{
    /// <summary>
    /// Captures the table's synced rows and resume token, or <see langword="null"/> if not synced or no identity yet.
    /// With a <c>VisibleWhen</c> predicate, only visible rows are captured and the resume token is dropped.
    /// </summary>
    LiveSeed<TRow>? CreateSeed();

    /// <summary>
    /// Offers a seed before the table first connects. Used only if <see cref="LiveSeed{TRow}.SourceKey"/> matches the
    /// source the table resolves and the pool has no collection for it yet; otherwise ignored. Returns whether it was used.
    /// Before the user is known it returns <see langword="false"/> (it can't tell yet) but keeps the seed: the first
    /// attach still uses it if the keys match, and a later call replaces it.
    /// </summary>
    bool TrySeed(LiveSeed<TRow> seed);
}
