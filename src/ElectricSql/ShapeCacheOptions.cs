namespace ElectricSql;

/// <summary>
/// How long <see cref="IElectricClient"/> keeps cached streams that nothing observes.
/// </summary>
/// <remarks>
/// <para>A cached stream is <em>in use</em> while it has subscribers, or any of its cached shapes has observers
/// (<c>Subscribe</c>, <c>IndexBy</c>/<c>Rows</c> projections, Blazor's <c>UseShape</c>/<c>ShapeView</c>, a pending
/// <c>GetValueAsync</c>). Holding a reference does not count.</para>
/// <para>Once idle for <see cref="DisconnectAfter"/>, the live connection closes but rows, offset and handle are kept;
/// the next observer reconnects with a single catch-up request. Once idle for <see cref="EvictAfter"/>, or when more
/// than <see cref="MaxIdleStreams"/> are idle, the stream is disposed and removed, so the next use syncs afresh.
/// Streams that stopped with an error are evicted as soon as they are idle, so the next use retries.</para>
/// <para>The TypeScript React hooks never evict, which is bounded by the browser tab's lifetime. In a server process
/// the cache is shared by every user and lives for days, so .NET evicts by default. Set
/// <see cref="ElectricClientOptions.Cache"/> to <see langword="null"/> to keep streams forever.</para>
/// </remarks>
public sealed record ShapeCacheOptions
{
    /// <summary>Idle time before the live connection closes. Default 30 seconds; <see langword="null"/> never disconnects.</summary>
    public TimeSpan? DisconnectAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Idle time before the stream and its rows are dropped. Default 10 minutes; <see langword="null"/> never evicts by age.</summary>
    public TimeSpan? EvictAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Most idle streams kept; beyond it, the longest-idle are evicted first. Default 100; <see langword="null"/> for no limit.</summary>
    public int? MaxIdleStreams { get; init; } = 100;

    /// <summary>How often the policy runs: a quarter of the shorter period, between 250 ms and 15 s.</summary>
    internal TimeSpan? SweepInterval
    {
        get
        {
            var shortest = new[] { DisconnectAfter, EvictAfter }.Where(t => t is not null).Select(t => t!.Value).DefaultIfEmpty(TimeSpan.FromMinutes(1)).Min();
            var interval = shortest / 4;
            return interval < TimeSpan.FromMilliseconds(250) ? TimeSpan.FromMilliseconds(250)
                : interval > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15)
                : interval;
        }
    }
}
