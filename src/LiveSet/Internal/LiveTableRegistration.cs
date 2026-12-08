namespace LiveSet;

/// <summary>One table registration: its options, its source factory and the pool (the scope's, or the process-wide one for a shared table).</summary>
internal sealed class LiveTableRegistration<TRow, TKey> : IDisposable
    where TRow : notnull
    where TKey : notnull
{
    public LiveTableRegistration(LiveTableOptions<TRow, TKey> options, ILiveSourceFactory<TRow, TKey> factory, LiveCollectionPool pool)
    {
        Options = options;
        Factory = factory;
        Pool = pool;
    }

    public LiveTableOptions<TRow, TKey> Options { get; }

    public ILiveSourceFactory<TRow, TKey> Factory { get; }

    public LiveCollectionPool Pool { get; }

    public PoolLease<TRow, TKey> Acquire(LiveSourceRef source, LiveSeed<TRow>? seed = null) => Pool.Acquire(this, source, seed);

    /// <summary>
    /// Disposes a factory LiveSet itself created (a local source, when its scope ends). Factories from app code may be
    /// shared DI services, so they are left to their owner.
    /// </summary>
    public void Dispose() => (Factory as LocalLiveSource<TRow, TKey>)?.Dispose();
}
