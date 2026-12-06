namespace LiveSet;

/// <summary>
/// Fence token used by <see cref="FetchLiveSetExtensions.RefetchAsync{TRow, TKey}(MutationContext{TRow, TKey}, CancellationToken)"/>
/// and <see cref="FetchLiveSetExtensions.RefreshAsync{TRow, TKey}(ILiveTable{TRow, TKey}, CancellationToken)"/> to wait until a
/// fetch started at or after <see cref="MinStartSequence"/> has been applied to the collection.
/// </summary>
/// <param name="MinStartSequence">The minimum monotonic start sequence required of the satisfying fetch.</param>
public readonly record struct LiveFetchRefresh(long MinStartSequence);

/// <summary>
/// Options for HTTP / async pull sources registered with <see cref="FetchLiveSetExtensions.Fetch{TRow, TKey}(LiveTableBuilder{TRow, TKey}, Func{IServiceProvider, CancellationToken, Task{IEnumerable{TRow}}}, Action{LiveFetchOptions}?, Microsoft.Extensions.DependencyInjection.ServiceLifetime)"/>
/// (TanStack DB's <c>queryCollectionOptions</c>).
/// </summary>
public sealed class LiveFetchOptions
{
    /// <summary>
    /// Optional periodic polling interval while at least one consumer holds the collection. Driven by the registered
    /// <see cref="TimeProvider"/>; <see langword="null"/> (default) fetches on first subscribe and on explicit
    /// <c>RefetchAsync</c> / <c>RefreshAsync</c> calls only.
    /// </summary>
    public TimeSpan? PollInterval { get; private set; }

    /// <summary>
    /// When <see langword="true"/> (default), a background poll or refetch error after the initial snapshot has synced
    /// preserves the existing synced rows and keeps the polling loop running (while still faulting any caller explicitly
    /// awaiting <c>RefetchAsync</c> / <c>RefreshAsync</c>). Initial-load failures before any snapshot has synced always
    /// surface on <see cref="ILiveStatus.Error"/>.
    /// </summary>
    public bool KeepStaleOnPollError { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), a collection hydrated from a prerender <see cref="LiveSeed{TRow}"/> emits
    /// the seeded rows immediately (<see cref="ILiveStatus.IsSynced"/> = <see langword="true"/>) and still runs a
    /// background revalidation fetch on startup.
    /// </summary>
    public bool RevalidateSeed { get; set; } = true;

    /// <summary>Optional callback invoked when a background poll fails while <see cref="KeepStaleOnPollError"/> keeps stale rows.</summary>
    public Action<Exception>? OnPollError { get; set; }

    /// <summary>Configures periodic background polling while the collection has active subscribers.</summary>
    public LiveFetchOptions PollEvery(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        PollInterval = interval;
        return this;
    }
}
