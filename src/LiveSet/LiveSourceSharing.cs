using System.Reactive.Disposables;

namespace LiveSet;

/// <summary>
/// Shares one upstream source per <see cref="LiveSourceRef.Key"/> across scopes. The table still owns the source it
/// is handed and still keeps its own rows (spec §4.1).
/// </summary>
public static class LiveSourceSharing
{
    /// <summary>
    /// A registry that shares one upstream source per <see cref="LiveSourceRef.Key"/>. Pass one registry to every
    /// scope's factory (<see cref="LiveSourceShare{TRow, TKey}.Share"/>).
    /// </summary>
    /// <param name="seedIsSynced">
    /// The connector treats a prerender seed as a synced snapshot (Fetch). A seed is one scope's own state, so the shared
    /// upstream never publishes it: instead the lease handed to the seeding scope reports synced over the seed's rows,
    /// which that table already holds, until the upstream publishes its own.
    /// </param>
    public static LiveSourceShare<TRow, TKey> ByKey<TRow, TKey>(bool seedIsSynced = false)
        where TRow : notnull
        where TKey : notnull
        => new(seedIsSynced);
}

/// <summary>
/// What a shared upstream may know about one lease's subscription: an upstream observer that implements this is a
/// <see cref="LiveSourceShare{TRow, TKey}"/> lease.
/// </summary>
internal interface ILeaseSubscriber
{
    /// <summary>The lease's table holds its own prerender seed, which counts as a snapshot for it (seedIsSynced).</summary>
    bool HoldsSeed { get; }

    /// <summary>Ends this lease's subscription with <paramref name="error"/>, without ending the upstream for the others.</summary>
    void FailLease(Exception error);
}

/// <summary>
/// Shares one upstream source per <see cref="LiveSourceRef.Key"/> across scopes. The table still owns the
/// <see cref="LiveSource{TRow, TKey}"/> it is handed and still keeps its own rows (spec §4.1).
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key.</typeparam>
public sealed class LiveSourceShare<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SharedEntry> _current = new(StringComparer.Ordinal);
    private readonly bool _seedIsSynced;

    internal LiveSourceShare(bool seedIsSynced = false) => _seedIsSynced = seedIsSynced;

    /// <summary>
    /// Wraps <paramref name="inner"/> so <see cref="ILiveSourceFactory{TRow, TKey}.Create"/> reuses the upstream already
    /// created for that key. The first scope's factory creates it. A later scope gets the current rows from that
    /// upstream's own replay. The last scope to let go disposes it, and a source that has ended is not reused.
    /// </summary>
    public ILiveSourceFactory<TRow, TKey> Share(ILiveSourceFactory<TRow, TKey> inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return new SharedFactory(this, inner);
    }

    private sealed class SharedFactory(LiveSourceShare<TRow, TKey> owner, ILiveSourceFactory<TRow, TKey> inner) : ILiveSourceFactory<TRow, TKey>
    {
        public bool IsRequestDependent => inner.IsRequestDependent;

        public LiveSourceRef Resolve(LiveSourceRequest request) => inner.Resolve(request);

        public void OnAccepted(LiveSourceRef source) => inner.OnAccepted(source);

        public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
        {
            ArgumentNullException.ThrowIfNull(source);
            var seeded = seed is not null && owner._seedIsSynced;
            lock (owner._gate)
            {
                if (owner.TryLease(source.Key, seeded) is { } existing)
                {
                    return existing;
                }
            }

            var created = inner.Create(source, seed);
            LiveSource<TRow, TKey>? discard = null;
            LiveSource<TRow, TKey> lease;
            lock (owner._gate)
            {
                if (owner.TryLease(source.Key, seeded) is { } existing)
                {
                    discard = created;
                    lease = existing;
                }
                else
                {
                    var entry = new SharedEntry(owner, source.Key, created);
                    owner._current[source.Key] = entry;
                    lease = entry.Lease(seeded);
                }
            }

            if (discard is not null)
            {
                DisposeQuietly(discard);
            }

            return lease;
        }
    }

    /// <summary>A live upstream for <paramref name="key"/>, with its reference count incremented. Caller holds <see cref="_gate"/>.</summary>
    private LiveSource<TRow, TKey>? TryLease(string key, bool seeded)
    {
        if (_current.TryGetValue(key, out var entry) && !entry.Terminated)
        {
            return entry.Lease(seeded);
        }

        return null;
    }

    private sealed class SharedEntry(LiveSourceShare<TRow, TKey> owner, string key, LiveSource<TRow, TKey> upstream)
    {
        private int _refs;

        public bool Terminated { get; private set; }

        public LiveSource<TRow, TKey> Upstream { get; } = upstream;

        public LiveSource<TRow, TKey> Lease(bool seeded)
        {
            _refs++;
            return new LiveSource<TRow, TKey>(new LeaseSync(this, seeded), fence: Upstream.Fence, createSeed: Upstream.CreateSeed);
        }

        public void MarkTerminated()
        {
            lock (owner._gate)
            {
                Terminated = true;
            }
        }

        public void Release()
        {
            LiveSource<TRow, TKey>? dispose = null;
            lock (owner._gate)
            {
                _refs--;
                if (_refs > 0)
                {
                    return;
                }

                if (owner._current.TryGetValue(key, out var current) && ReferenceEquals(current, this))
                {
                    owner._current.Remove(key);
                }

                dispose = Upstream;
            }

            if (dispose is not null)
            {
                DisposeQuietly(dispose);
            }
        }
    }

    /// <summary>
    /// One scope's view of a shared upstream. Subscribing reaches the upstream, so its replay (spec: the first batch of
    /// every subscription is a reset of the current rows) reaches a scope that joined late. Disposing releases one
    /// reference and does not dispose the upstream while another scope holds it.
    /// </summary>
    private sealed class LeaseSync(SharedEntry entry, bool seeded) : ILiveSync<TRow, TKey>, IObservable<SyncBatch<TRow, TKey>>
    {
        private static readonly SyncBatch<TRow, TKey> SeedSynced = new([], [], IsReset: false, IsSynced: true);

        private int _disposed;

        public IObservable<SyncBatch<TRow, TKey>> Batches => this;

        public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            if (Volatile.Read(ref _disposed) != 0)
            {
                observer.OnError(new ObjectDisposedException(nameof(LiveSource<TRow, TKey>)));
                return Disposable.Empty;
            }

            var guard = new Guard(entry, observer, seeded);
            if (seeded)
            {
                // The seeding scope's table holds the seed's rows already: report them synced. The upstream's own replay,
                // if it has published, follows and replaces them.
                guard.OnNext(SeedSynced);
            }

            return entry.Upstream.Sync.Batches.Subscribe(guard);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            entry.Release();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A subscriber that throws must not stop the upstream's loop, and must not end the source for the other scopes.
    /// </summary>
    private sealed class Guard(SharedEntry entry, IObserver<SyncBatch<TRow, TKey>> inner, bool holdsSeed)
        : IObserver<SyncBatch<TRow, TKey>>, ILeaseSubscriber
    {
        public bool HoldsSeed => holdsSeed;

        public void FailLease(Exception error)
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            try
            {
                inner.OnError(error);
            }
            catch (Exception)
            {
            }
        }

        // Set once this subscriber's sequence has ended (its own failure, or the upstream's): nothing after OnError.
        private int _stopped;

        public void OnNext(SyncBatch<TRow, TKey> value)
        {
            if (Volatile.Read(ref _stopped) != 0)
            {
                return;
            }

            try
            {
                inner.OnNext(value);
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _stopped, 1) != 0)
                {
                    return;
                }

                try
                {
                    inner.OnError(ex);
                }
                catch (Exception)
                {
                    // The subscriber already failed; the other scopes still receive the batch.
                }
            }
        }

        public void OnError(Exception error)
        {
            entry.MarkTerminated();
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            try
            {
                inner.OnError(error);
            }
            catch (Exception)
            {
            }
        }

        public void OnCompleted()
        {
            entry.MarkTerminated();
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            try
            {
                inner.OnCompleted();
            }
            catch (Exception)
            {
            }
        }
    }

    private static void DisposeQuietly(LiveSource<TRow, TKey> source)
    {
        try
        {
            var dispose = source.DisposeAsync();
            if (!dispose.IsCompletedSuccessfully)
            {
                dispose.AsTask().GetAwaiter().GetResult();
            }
        }
        catch (Exception)
        {
        }
    }
}
