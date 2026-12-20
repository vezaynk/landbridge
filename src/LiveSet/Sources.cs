using System.Text.Json.Serialization.Metadata;

namespace LiveSet;

/// <summary>
/// Identifies one source. Two refs are equal when their <see cref="Key"/>s are equal: an identity change that resolves an
/// equal ref switches nothing (spec §4.4), and a seed is used only for an equal key (spec §8.3). <see cref="State"/> carries whatever the factory needs to create the
/// source (for Electric, the <c>ShapeDefinition</c>) and is not part of equality.
/// </summary>
/// <param name="Key">A stable, value-based key. Must be identical across processes for equal sources (it is compared
/// after prerendering, spec §8.3) and must not contain secrets.</param>
/// <param name="State">Factory-specific data used to create the source.</param>
public sealed record LiveSourceRef(string Key, object? State = null)
{
    /// <inheritdoc />
    public bool Equals(LiveSourceRef? other) => other is not null && string.Equals(Key, other.Key, StringComparison.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);
}

/// <summary>A created source: its batches, its fence and how to capture a seed from it.</summary>
public sealed class LiveSource<TRow, TKey> : IAsyncDisposable
    where TRow : notnull
    where TKey : notnull
{
    private readonly Func<LiveSeed<TRow>?>? _createSeed;

    /// <param name="sync">The batch stream.</param>
    /// <param name="fence">An <c>ITxFence&lt;TTxToken&gt;</c> for the source's token type, or <see langword="null"/>.</param>
    /// <param name="createSeed">Captures the source's current rows and resume token (spec §8.3), or <see langword="null"/>
    /// when the source can't resume.</param>
    /// <param name="subsetLoader">Optional query-subset loader; defaults to <paramref name="sync"/> when it implements <see cref="ILiveSubsetLoader{TRow, TKey}"/>.</param>
    public LiveSource(
        ILiveSync<TRow, TKey> sync,
        object? fence = null,
        Func<LiveSeed<TRow>?>? createSeed = null,
        ILiveSubsetLoader<TRow, TKey>? subsetLoader = null)
    {
        ArgumentNullException.ThrowIfNull(sync);
        Sync = sync;
        Fence = fence;
        SubsetLoader = subsetLoader ?? (sync as ILiveSubsetLoader<TRow, TKey>);
        _createSeed = createSeed;
    }

    /// <summary>The batch stream.</summary>
    public ILiveSync<TRow, TKey> Sync { get; }

    /// <summary>The fence (an <see cref="ITxFence{TTxToken}"/>), or <see langword="null"/> if the source has none.</summary>
    public object? Fence { get; }

    /// <summary>The subset loader for <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/>, or <see langword="null"/>.</summary>
    public ILiveSubsetLoader<TRow, TKey>? SubsetLoader { get; }

    /// <summary>
    /// Captures the rows and resume token the source is current to, or <see langword="null"/> if it is not synced or
    /// can't resume. <see cref="LiveSeed{TRow}.SourceKey"/> is left empty; the caller fills it in.
    /// </summary>
    public LiveSeed<TRow>? CreateSeed() => _createSeed?.Invoke();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Sync.DisposeAsync();
}

/// <summary>
/// Creates sources for one table registration. Connectors implement this (the Electric connector's <c>.Shape(...)</c>);
/// tests use <see cref="Testing.InMemoryLiveSource{TRow, TKey}"/>.
/// </summary>
public interface ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>True when <see cref="Resolve"/> reads the request; false for a fixed source shared by every scope.</summary>
    bool IsRequestDependent { get; }

    /// <summary>
    /// Optional <see cref="JsonTypeInfo{T}"/> contract provided by the connector for resolving property names in pushed-down
    /// query subsets when the table did not specify one explicitly.
    /// </summary>
    JsonTypeInfo<TRow>? RowTypeInfo => null;

    /// <summary>
    /// Returns <see langword="true"/> when the <see cref="LiveSyncMode.OnDemand"/> <see cref="ILiveSubsetLoader{TRow, TKey}"/>
    /// created by <see cref="Create"/> natively evaluates <see cref="LiveWhereCustom{TPayload}"/> clauses carrying
    /// <paramref name="payload"/> on the server before applying <c>Limit</c>/<c>Offset</c>. Must return the same result as
    /// the created loader's <see cref="ILiveSubsetLoader{TRow, TKey}.SupportsCustomPayload"/>. Defaults to delegating to
    /// <c>this as ILiveSubsetLoader&lt;TRow, TKey&gt;</c> (or <see langword="false"/>).
    /// </summary>
    bool SupportsCustomPayload(object payload) =>
        (this as ILiveSubsetLoader<TRow, TKey>)?.SupportsCustomPayload(payload) == true;

    /// <summary>The source a request reads. Called on each context change; equal refs mean no switch (spec §4.4).</summary>
    LiveSourceRef Resolve(LiveSourceRequest request);

    /// <summary>
    /// Called when a table accepts <paramref name="source"/>, a result of <see cref="Resolve"/>, as the source for its
    /// scope's current context. A resolve that a newer context overtook, or that arrives after the context stream
    /// failed or the table was disposed, is never accepted, so this is where a factory records per-context state (not
    /// in <see cref="Resolve"/>). Runs inside the table's serial gate: keep it quick and don't call into LiveSet.
    /// Exceptions are ignored. The default does nothing.
    /// </summary>
    void OnAccepted(LiveSourceRef source)
    {
    }

    /// <summary>
    /// Called by <see cref="LiveSourceSharing"/> when a scope leases an already-live shared source for <paramref name="source"/>
    /// without invoking <see cref="Create"/>, allowing the factory to refresh per-partition context state. The default does nothing.
    /// </summary>
    void OnLeasing(LiveSourceRef source)
    {
    }

    /// <summary>
    /// Creates the source for <paramref name="source"/>. Called under the scope's serial gate each time a table connects;
    /// like <see cref="Resolve"/>, implementations must be fast, non-blocking, and free of synchronous I/O — starting any
    /// network, disk, or background work asynchronously when <see cref="ILiveSync{TRow, TKey}.Batches"/> is subscribed.
    /// The table owns the result and disposes it after leaving the gate when it detaches. A factory may share the work
    /// behind equal keys (the Electric client shares one stream per shape). When <paramref name="seed"/> is given (its
    /// <see cref="LiveSeed{TRow}.SourceKey"/> equals <paramref name="source"/>'s key), the factory should resume from
    /// <see cref="LiveSeed{TRow}.ResumeToken"/> when it can; the table itself starts with the seed's rows either way.
    /// </summary>
    LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed);
}

/// <summary>Rows plus the position they are current to, for prerender hand-off (spec §8.3).</summary>
/// <param name="SourceKey">The <see cref="LiveSourceRef.Key"/> the rows came from.</param>
/// <param name="ResumeToken">Opaque connector token (Electric: handle and offset), or <see langword="null"/> to resync.</param>
/// <param name="Rows">The rows, each with the source's own row id (Electric: the row key).</param>
public sealed record LiveSeed<TRow>(string SourceKey, string? ResumeToken, IReadOnlyList<LiveSeedRow<TRow>> Rows);

/// <summary>One seeded row with the source's own id for it.</summary>
public readonly record struct LiveSeedRow<TRow>(string SourceRowKey, TRow Row);
