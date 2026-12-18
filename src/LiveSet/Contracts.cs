namespace LiveSet;

/// <summary>
/// One batch of changes from a sync source, applied to a table atomically (spec §5).
/// A key appears at most once across <see cref="Upserts"/> and <see cref="Deletes"/>.
/// </summary>
/// <param name="Upserts">Rows to insert or replace.</param>
/// <param name="Deletes">Keys to remove.</param>
/// <param name="IsReset">When true the batch is the complete new state: rows not in <see cref="Upserts"/> are removed.</param>
/// <param name="IsSynced">True when the source is caught up (Electric: up-to-date).</param>
public sealed record SyncBatch<TRow, TKey>(
    IReadOnlyList<TRow> Upserts,
    IReadOnlyList<TKey> Deletes,
    bool IsReset,
    bool IsSynced)
    where TRow : notnull
    where TKey : notnull;

/// <summary>A sync source for one table (for Electric, one shape).</summary>
public interface ILiveSync<TRow, TKey> : IAsyncDisposable
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>
    /// Hot stream of batches. Connects on first subscription and disconnects when the last subscriber leaves. The first
    /// batch of every subscription is a reset carrying the source's current rows. <c>OnError</c> means the source stopped.
    /// </summary>
    IObservable<SyncBatch<TRow, TKey>> Batches { get; }

    /// <summary>
    /// True once this sync source has permanently terminated (faulted, completed, or disposed) and must not be leased again.
    /// </summary>
    bool IsTerminated => false;
}

/// <summary>Waits until a write identified by a source-specific token has been delivered to its subscribers.</summary>
/// <typeparam name="TTxToken">The token type (Electric: Postgres txid as <see cref="ulong"/>).</typeparam>
public interface ITxFence<in TTxToken>
{
    /// <summary>
    /// Completes after the batch carrying <paramref name="token"/> has been delivered to its subscribers (fence ordering,
    /// spec §5). Throws <see cref="TimeoutException"/> after <paramref name="timeout"/>.
    /// </summary>
    Task WaitForTxAsync(TTxToken token, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional companion to <see cref="ITxFence{TTxToken}"/> reporting whether a transaction token is in the batch
/// currently being delivered or has already been delivered, allowing optimistic updates whose server-normalized
/// post-image differs from the client's optimistic row to retire cleanly during batch delivery.
/// </summary>
/// <typeparam name="TTxToken">The token type (Electric: Postgres txid as <see cref="ulong"/>).</typeparam>
public interface ITxFenceDeliveryProbe<in TTxToken>
{
    /// <summary>Returns <see langword="true"/> while the batch carrying <paramref name="token"/> is being delivered or after it has committed.</summary>
    bool IsDeliveringOrSeen(TTxToken token);
}

