using System.Security.Claims;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet.Sharing;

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
    ILiveCollectionLease<TRow, TKey> Acquire(ClaimsPrincipal user);

    /// <summary>Leases the collection for <paramref name="source"/> (connectors add typed overloads).</summary>
    ILiveCollectionLease<TRow, TKey> Acquire(LiveSourceRef source);
}
