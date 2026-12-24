using LiveSet;

namespace LiveSet.Fetch;

/// <summary>
/// Fence token for a pull source. <see cref="Now"/> is a pull that starts after this value was created, not one already
/// in flight.
/// </summary>
public readonly record struct FetchRefresh : IFenceToken
{
    string IFenceToken.DescribeMissingFence(string table) =>
        $"{table} can't be refreshed: it isn't a Fetch table (register it with .Fetch(...)).";

    private static long _next;

    internal FetchRefresh(long minStart) => MinStart = minStart;

    /// <summary>The minimum fetch-start sequence that satisfies this token. A start at or after it counts.</summary>
    internal long MinStart { get; }

    /// <summary>A pull started after this call. An in-flight pull does not satisfy it.</summary>
    public static FetchRefresh Now => new(Interlocked.Increment(ref _next));

    /// <summary>The start sequence of a pull that is about to begin.</summary>
    internal static long NextStart() => Interlocked.Increment(ref _next);
}

/// <summary>
/// Options for <see cref="FetchLiveSetExtensions.Fetch{TRow, TKey}"/> (TanStack DB's <c>queryCollectionOptions</c>).
/// </summary>
public sealed class LiveFetchOptions
{
    /// <summary>
    /// Periodic polling interval while the table is in use. Driven by the registered <see cref="TimeProvider"/>.
    /// <see langword="null"/> (default) fetches on first use and on <c>RefetchAsync</c> / <c>RefreshAsync</c> only.
    /// </summary>
    public TimeSpan? PollInterval { get; private set; }

    /// <summary>
    /// When <see langword="true"/> (default), a poll or refetch that fails after the first snapshot keeps the synced rows
    /// and the polling loop, and still fails the caller awaiting that refetch. A failure before any snapshot has synced
    /// always surfaces on <see cref="ILiveStatus.Error"/>.
    /// </summary>
    public bool KeepStaleOnPollError { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), a table hydrated from a prerender <see cref="LiveSeed{TRow}"/> shows the
    /// seeded rows immediately and still runs a background revalidation fetch.
    /// </summary>
    public bool RevalidateSeed { get; set; } = true;

    /// <summary>
    /// Called when a poll or refetch fails while <see cref="KeepStaleOnPollError"/> keeps the stale rows. When not set,
    /// the first failure of an outage is logged as a warning.
    /// </summary>
    public Action<Exception>? OnPollError { get; set; }

    /// <summary>Polls while the table is in use.</summary>
    /// <param name="interval">The interval. Must be positive.</param>
    /// <returns>This options instance.</returns>
    public LiveFetchOptions PollEvery(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        PollInterval = interval;
        return this;
    }
}
