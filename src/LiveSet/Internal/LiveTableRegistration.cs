namespace LiveSet;

/// <summary>One table registration in a scope: its options and its source factory, resolved from the scope.</summary>
internal sealed class LiveTableRegistration<TRow, TKey>(LiveTableOptions<TRow, TKey> options, ILiveSourceFactory<TRow, TKey> factory) : IDisposable
    where TRow : notnull
    where TKey : notnull
{
    public LiveTableOptions<TRow, TKey> Options { get; } = options;

    public ILiveSourceFactory<TRow, TKey> Factory { get; } = factory;

    /// <summary>
    /// Disposes a factory LiveSet itself created for this scope (a local source, when its scope ends). Other scopes may
    /// still use a shared one, and factories from app code may be shared DI services, so those are left alone.
    /// </summary>
    public void Dispose()
    {
        if (Factory is LocalLiveSource<TRow, TKey> { IsShared: false } local)
        {
            local.Dispose();
        }
    }
}
