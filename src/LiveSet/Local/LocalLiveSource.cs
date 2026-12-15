using LiveSet.Testing;

namespace LiveSet;

/// <summary>
/// The source behind <see cref="LocalLiveSetExtensions"/>: rows held in memory for one scope, optionally loaded from and
/// saved to an <see cref="ILocalStore{TRow}"/>. Created per scope and never shared,
/// so each scope (a WebAssembly app, a Server circuit, a test scope) has its own rows.
/// </summary>
internal sealed class LocalLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>The source key: a local table has exactly one source per scope.</summary>
    public const string Key = "local";

    private static readonly LiveSourceRef Ref = new(Key);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Func<TRow, TKey> _keySelector;
    private readonly ILocalStore<TRow>? _store;
    private readonly IReadOnlyList<TRow> _initialData;
    private readonly InMemoryLiveSync<TRow, TKey> _sync;

    // The committed rows: what the store holds and what has been published. Changed only under _writes (and by the load,
    // which runs before any write gets past EnsureLoading).
    private readonly Dictionary<TKey, TRow> _rows = [];
    private Task? _load;
    private Exception? _loadError;

    public LocalLiveSource(Func<TRow, TKey> keySelector, ILocalStore<TRow>? store, IEnumerable<TRow>? initialData)
    {
        _keySelector = keySelector;
        _store = store;
        _initialData = initialData is null ? [] : [.. initialData];
        _sync = new InMemoryLiveSync<TRow, TKey>(keySelector);
    }

    public bool IsRequestDependent => false;

    public LiveSourceRef Resolve(LiveSourceRequest request) => Ref;

    /// <summary>How many sources this scope has created. A local table that stays attached creates one.</summary>
    internal int CreateCount { get; private set; }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        CreateCount++;
        EnsureLoading();

        // The rows belong to the scope, not to one connection: the table may drop a source and create the next one while
        // the old one is still being torn down, so a created source must not end the shared sync. Only Dispose (end of
        // scope) does.
        return new LiveSource<TRow, TKey>(new ScopeOwnedSync(_sync));
    }

    public Task InsertAsync(TRow row, CancellationToken cancellationToken) => WriteAsync(rows =>
    {
        var key = _keySelector(row);
        if (!rows.TryAdd(key, row))
        {
            throw new InvalidOperationException($"A {typeof(TRow).Name} with key '{key}' already exists.");
        }
    }, cancellationToken);

    /// <summary>
    /// Applies <paramref name="change"/> to the stored row: only this update's intent is saved, not other pending changes
    /// to the key (which may still fail and roll back).
    /// </summary>
    public Task UpdateAsync(TKey key, Func<TRow, TRow> change, CancellationToken cancellationToken) => WriteAsync(rows =>
    {
        if (!rows.TryGetValue(key, out var current))
        {
            throw new InvalidOperationException($"The {typeof(TRow).Name} with key '{key}' no longer exists.");
        }

        var updated = change(current);
        if (!EqualityComparer<TKey>.Default.Equals(_keySelector(updated), key))
        {
            throw new InvalidOperationException("An update must not change the row's key.");
        }

        rows[key] = updated;
    }, cancellationToken);

    public Task DeleteAsync(TKey key, CancellationToken cancellationToken) =>
        WriteAsync(rows => rows.Remove(key), cancellationToken);

    // Stages the change over the committed rows (no copy), saves the staged view, and only then commits and publishes
    // it, so a failed save leaves the rows as they were and LiveSet rolls the optimistic change back. This is TanStack
    // DB's order (save first, then the synced write). Writes are serialized so saves land in mutation order.
    private async Task WriteAsync(Action<RowChanges> change, CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoading().ConfigureAwait(false);
            if (_loadError is { } loadError)
            {
                throw new InvalidOperationException("The local table could not be loaded.", loadError);
            }

            var rows = new RowChanges(_rows);
            change(rows);
            if (rows.ToBatch() is not { } batch)
            {
                return;
            }

            if (_store is not null)
            {
                await _store.SaveAsync(rows.Values, cancellationToken).ConfigureAwait(false);
            }

            rows.CommitTo(_rows);
            _sync.Push(batch);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Ends the scope's rows: completes subscribers. Called when the table's registration is disposed.</summary>
    public void Dispose()
    {
        _sync.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _writes.Dispose();
    }

    /// <summary>The load, started on first use. Never faults; a failure is in the table's <c>Error</c>.</summary>
    internal Task Loading => EnsureLoading();

    private Task EnsureLoading()
    {
        lock (_gate)
        {
            return _load ??= LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        if (_store is null)
        {
            Load(_initialData);
            _sync.Reset(_initialData, isSynced: true);
            return;
        }

        try
        {
            var rows = await _store.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            TRow[] all = [.. _initialData, .. rows];
            Load(all);
            _sync.Reset(all, isSynced: true);
        }
        catch (Exception ex)
        {
            // Reported through the table's Error (and to writers, above); the load task itself never faults, so a table
            // that is only read doesn't leave an unobserved exception behind.
            _loadError = ex;
            _sync.Fail(ex);
        }
    }

    private void Load(IEnumerable<TRow> rows)
    {
        _rows.Clear();
        foreach (var row in rows)
        {
            _rows[_keySelector(row)] = row;
        }
    }

    /// <summary>The shared sync, without ending it when one connection's source is disposed.</summary>
    private sealed class ScopeOwnedSync(InMemoryLiveSync<TRow, TKey> inner) : ILiveSync<TRow, TKey>
    {
        public IObservable<SyncBatch<TRow, TKey>> Batches => inner.Batches;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Changes staged over the committed rows without copying them: reads fall through to the committed rows unless the
    /// key was changed here. <see cref="Values"/> is the rows as they would be after the commit, enumerated lazily (for
    /// the store's save). Costs O(changed keys), not O(rows).
    /// </summary>
    private sealed class RowChanges(Dictionary<TKey, TRow> committed)
    {
        // Key -> the staged row, or absent (HasValue false) for a staged delete.
        private readonly Dictionary<TKey, (bool HasValue, TRow Row)> _changes = [];

        public IReadOnlyCollection<TRow> Values => new StagedValues(committed, _changes);

        public bool TryGetValue(TKey key, out TRow row)
        {
            if (_changes.TryGetValue(key, out var staged))
            {
                row = staged.Row;
                return staged.HasValue;
            }

            return committed.TryGetValue(key, out row!);
        }

        public bool TryAdd(TKey key, TRow row)
        {
            if (TryGetValue(key, out _))
            {
                return false;
            }

            _changes[key] = (true, row);
            return true;
        }

        public TRow this[TKey key]
        {
            set => _changes[key] = (true, value);
        }

        public void Remove(TKey key)
        {
            if (TryGetValue(key, out _))
            {
                _changes[key] = (false, default!);
            }
        }

        /// <summary>The change as a sync batch, or <see langword="null"/> when nothing differs from the committed rows.</summary>
        public SyncBatch<TRow, TKey>? ToBatch()
        {
            List<TRow> upserts = [];
            List<TKey> deletes = [];
            foreach (var (key, staged) in _changes)
            {
                if (staged.HasValue)
                {
                    upserts.Add(staged.Row);
                }
                else if (committed.ContainsKey(key))
                {
                    deletes.Add(key);
                }
            }

            return upserts.Count == 0 && deletes.Count == 0
                ? null
                : new SyncBatch<TRow, TKey>(upserts, deletes, IsReset: false, IsSynced: true);
        }

        /// <summary>Applies the staged changes to <paramref name="rows"/> and returns the changes that undo it.</summary>
        public RowChanges CommitTo(Dictionary<TKey, TRow> rows)
        {
            var undo = new RowChanges(rows);
            foreach (var (key, staged) in _changes)
            {
                undo._changes[key] = rows.TryGetValue(key, out var previous) ? (true, previous) : (false, default!);
                if (staged.HasValue)
                {
                    rows[key] = staged.Row;
                }
                else
                {
                    rows.Remove(key);
                }
            }

            return undo;
        }
    }

    /// <summary>The committed rows with staged changes applied, without materializing them.</summary>
    private sealed class StagedValues(Dictionary<TKey, TRow> committed, Dictionary<TKey, (bool HasValue, TRow Row)> changes)
        : IReadOnlyCollection<TRow>
    {
        public int Count
        {
            get
            {
                var count = committed.Count;
                foreach (var (key, staged) in changes)
                {
                    var existed = committed.ContainsKey(key);
                    count += (staged.HasValue, existed) switch
                    {
                        (true, false) => 1,
                        (false, true) => -1,
                        _ => 0,
                    };
                }

                return count;
            }
        }

        public IEnumerator<TRow> GetEnumerator()
        {
            foreach (var (key, row) in committed)
            {
                if (!changes.ContainsKey(key))
                {
                    yield return row;
                }
            }

            foreach (var (_, staged) in changes)
            {
                if (staged.HasValue)
                {
                    yield return staged.Row;
                }
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
