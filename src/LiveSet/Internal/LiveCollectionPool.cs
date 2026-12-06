namespace LiveSet;

/// <summary>
/// Process-wide pool of collections (spec §4.1), keyed by (table registration, <see cref="LiveSourceRef"/>). Reference
/// counted by subscriptions and leases, never by lookups. At zero the pool drops the collection: it stops observing and
/// disposes its source, and a later acquire builds a fresh one.
/// </summary>
internal sealed class LiveCollectionPool
{
    private readonly object _gate = new();
    private readonly Dictionary<(object Registration, LiveSourceRef Source), Entry> _entries = [];

    /// <summary>Number of pooled collections (tests).</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Takes a reference on the collection for <paramref name="source"/>, creating and starting it if needed.</summary>
    /// <remarks>
    /// The source is created outside the pool lock (a connector may do real work); if another thread pooled the same key
    /// meanwhile, the loser's source is disposed unused. A collection whose source failed or completed is evicted (see
    /// <see cref="LiveCollection{TRow, TKey}.Terminated"/>), so the next acquire starts a fresh one.
    /// </remarks>
    public PoolLease<TRow, TKey> Acquire<TRow, TKey>(LiveTableRegistration<TRow, TKey> registration, LiveSourceRef source, LiveSeed<TRow>? seed = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(source);
        var key = ((object)registration, source);
        Entry? entry;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out entry))
            {
                if (entry.IsTerminated())
                {
                    // Terminated but not yet evicted (eviction runs just after termination): treat it as a miss.
                    _entries.Remove(key);
                    entry = null;
                }
                else
                {
                    entry.References++;
                }
            }
        }

        if (entry is null)
        {
            var usableSeed = seed is not null && string.Equals(seed.SourceKey, source.Key, StringComparison.Ordinal) ? seed : null;
            var created = registration.Factory.Create(source, usableSeed);
            var collection = new LiveCollection<TRow, TKey>(
                source, created, registration.Options.KeySelector, registration.Options.Comparer, usableSeed);
            var candidate = new Entry(key, collection, collection.Dispose, () => collection.IsTerminated);
            collection.Terminated = () => Evict(candidate);
            bool won;
            lock (_gate)
            {
                won = !_entries.TryGetValue(key, out entry) || entry.IsTerminated();
                if (won)
                {
                    entry = candidate;
                    _entries[key] = entry;
                }

                entry!.References++;
            }

            if (!won)
            {
                collection.Dispose();
            }
        }

        // Starting may deliver the first batch synchronously; do it outside the pool lock. The collection guards its own
        // start/stop, and a released entry is already out of the dictionary, so it is never handed out mid-teardown.
        var typed = (LiveCollection<TRow, TKey>)entry!.Collection;
        typed.Start();
        return new PoolLease<TRow, TKey>(this, entry, typed);
    }

    /// <summary>The pooled collection for <paramref name="source"/> if one exists. Takes no reference.</summary>
    public LiveCollection<TRow, TKey>? Find<TRow, TKey>(LiveTableRegistration<TRow, TKey> registration, LiveSourceRef source)
        where TRow : notnull
        where TKey : notnull
    {
        lock (_gate)
        {
            return _entries.TryGetValue((registration, source), out var entry) ? (LiveCollection<TRow, TKey>)entry.Collection : null;
        }
    }

    /// <summary>The reference count for <paramref name="source"/> (0 if not pooled).</summary>
    public int ReferenceCount<TRow, TKey>(LiveTableRegistration<TRow, TKey> registration, LiveSourceRef source)
        where TRow : notnull
        where TKey : notnull
    {
        lock (_gate)
        {
            return _entries.TryGetValue((registration, source), out var entry) ? entry.References : 0;
        }
    }

    internal void Release(Entry entry)
    {
        lock (_gate)
        {
            entry.References--;
            if (entry.References > 0)
            {
                return;
            }

            RemoveIfCurrent(entry);
        }

        entry.Stop();
    }

    /// <summary>Drops a terminated collection from the pool; its current holders keep it until they release it.</summary>
    private void Evict(Entry entry)
    {
        lock (_gate)
        {
            RemoveIfCurrent(entry);
        }
    }

    private void RemoveIfCurrent(Entry entry)
    {
        if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
        {
            _entries.Remove(entry.Key);
        }
    }

    internal sealed class Entry((object Registration, LiveSourceRef Source) key, object collection, Action stop, Func<bool> isTerminated)
    {
        public Func<bool> IsTerminated { get; } = isTerminated;

        public (object Registration, LiveSourceRef Source) Key { get; } = key;

        public object Collection { get; } = collection;

        public int References { get; set; }

        public Action Stop { get; } = stop;
    }
}

/// <summary>One reference on a pooled collection; disposing releases it (once).</summary>
internal sealed class PoolLease<TRow, TKey> : IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private readonly LiveCollectionPool _pool;
    private readonly LiveCollectionPool.Entry _entry;
    private int _disposed;

    public PoolLease(LiveCollectionPool pool, LiveCollectionPool.Entry entry, LiveCollection<TRow, TKey> collection)
    {
        _pool = pool;
        _entry = entry;
        Collection = collection;
    }

    public LiveCollection<TRow, TKey> Collection { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _pool.Release(_entry);
        }
    }
}
