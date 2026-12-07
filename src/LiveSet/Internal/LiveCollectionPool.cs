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
    /// meanwhile, the loser's source is disposed unused. A collection whose source failed or completed stays pooled while
    /// it is referenced, so lookups (<see cref="Find{TRow, TKey}"/>) keep reading what its holders see, but the next
    /// acquire replaces it with a fresh one.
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
                    // Its source failed or completed: a miss. It stays pooled (lookups keep reading what its holders
                    // see) until the replacement is inserted below; if creating that throws, it stays.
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

            // Starting may deliver the first batch (or a still-active source failure) synchronously; do it outside the
            // pool lock so we know before swapping _entries whether the replacement died immediately.
            collection.Start();
            var candidate = new Entry(key, collection, collection.Dispose, () => collection.IsTerminated, () => collection.Error);
            bool won;
            lock (_gate)
            {
                if (collection.IsTerminated
                    && !collection.HasBatch
                    && collection.Error is { } error
                    && _entries.TryGetValue(key, out var previousHeld)
                    && previousHeld.References > 0
                    && ReferenceEquals(error, previousHeld.Error()))
                {
                    // Starting failed immediately with the same error and no snapshot while holders still hold the
                    // previous collection (with its rows and error): hand out that entry and discard this empty shell.
                    entry = previousHeld;
                    entry.References++;
                    won = false;
                }
                else if (!_entries.TryGetValue(key, out var current) || current.IsTerminated())
                {
                    candidate.Previous = FirstHeld(current);
                    entry = candidate;
                    _entries[key] = entry;
                    entry.References++;
                    won = true;
                }
                else
                {
                    entry = current;
                    entry.References++;
                    won = false;
                }
            }

            if (!won)
            {
                collection.Dispose();
            }
        }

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

    private void RemoveIfCurrent(Entry entry)
    {
        if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
        {
            var fallback = FirstHeld(entry.Previous);
            if (fallback is not null)
            {
                _entries[entry.Key] = fallback;
            }
            else
            {
                _entries.Remove(entry.Key);
            }
        }
    }

    private static Entry? FirstHeld(Entry? entry)
    {
        while (entry is not null && entry.References <= 0)
        {
            entry = entry.Previous;
        }

        var cursor = entry;
        while (cursor?.Previous is { } next)
        {
            if (next.References <= 0)
            {
                cursor.Previous = next.Previous;
            }
            else
            {
                cursor = next;
            }
        }

        return entry;
    }

    internal sealed class Entry(
        (object Registration, LiveSourceRef Source) key,
        object collection,
        Action stop,
        Func<bool> isTerminated,
        Func<Exception?> error)
    {
        public Func<bool> IsTerminated { get; } = isTerminated;

        public Func<Exception?> Error { get; } = error;

        public (object Registration, LiveSourceRef Source) Key { get; } = key;

        public object Collection { get; } = collection;

        public int References { get; set; }

        public Entry? Previous { get; set; }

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
