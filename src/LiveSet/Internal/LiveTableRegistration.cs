namespace LiveSet;

/// <summary>One table registration in a scope: its options and its source factory, resolved from the scope.</summary>
internal sealed class LiveTableRegistration<TRow, TKey>(LiveTableOptions<TRow, TKey> options, ILiveSourceFactory<TRow, TKey> factory) : IDisposable
    where TRow : notnull
    where TKey : notnull
{
    public LiveTableOptions<TRow, TKey> Options { get; } = options;

    public ILiveSourceFactory<TRow, TKey> Factory { get; } = factory;

    /// <summary>
    /// Disposes a factory LiveSet itself created (a local source, when its scope ends). Factories from app code may be
    /// shared DI services, so they are left to their owner.
    /// </summary>
    public void Dispose() => (Factory as LocalLiveSource<TRow, TKey>)?.Dispose();
}
