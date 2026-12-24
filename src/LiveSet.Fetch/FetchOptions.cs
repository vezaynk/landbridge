using LiveSet;

namespace LiveSet.Fetch;

/// <summary>
/// Options for <see cref="FetchLiveSetExtensions.Fetch{TRow, TKey}"/> (TanStack DB's <c>queryCollectionOptions</c>).
/// </summary>
public sealed class LiveFetchOptions
{
    /// <summary>
    /// Reads the table again this often while it is in use, by the registered <see cref="TimeProvider"/>. With
    /// <see langword="null"/> (default) it is read on first use, after a handler and on <c>RefreshAsync</c> only.
    /// </summary>
    public TimeSpan? PollInterval
    {
        get;
        set
        {
            if (value is { } interval)
            {
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
            }

            field = value;
        }
    }

    /// <summary>
    /// When <see langword="true"/> (default), the table is read again after each <c>OnInsert</c>, <c>OnUpdate</c>,
    /// <c>OnDelete</c> and <c>OnBatch</c> handler, and the optimistic row stays until the new rows are there. A handler
    /// that called <c>WriteUpsert</c>, <c>WriteDelete</c> or <c>WriteBatch</c> has shown the result itself, so nothing is
    /// read. Set <see langword="false"/> if the rows arrive some other way.
    /// </summary>
    public bool RefreshAfterMutations { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), a poll or refresh that fails after the first snapshot keeps the synced rows
    /// and the polling loop, and still fails the caller awaiting that refresh. A failure before any snapshot has synced
    /// always surfaces on <see cref="ILiveStatus.Error"/>.
    /// </summary>
    public bool KeepStaleOnPollError { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), a table hydrated from a prerender <see cref="LiveSeed{TRow}"/> shows the
    /// seeded rows immediately and still runs a background revalidation fetch.
    /// </summary>
    public bool RevalidateSeed { get; set; } = true;

    /// <summary>
    /// Called when a poll or refresh fails while <see cref="KeepStaleOnPollError"/> keeps the stale rows. When not set,
    /// the first failure of an outage is logged as a warning.
    /// </summary>
    public Action<Exception>? OnPollError { get; set; }
}
