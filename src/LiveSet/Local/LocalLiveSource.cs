using LiveSet.Testing;

namespace LiveSet;

/// <summary>
/// The source behind <see cref="LocalLiveSetExtensions"/>: rows held in memory for one scope, optionally loaded from and
/// saved to an <see cref="ILocalStore{TRow}"/>. Created per scope, so each scope (a WebAssembly app, a Server circuit, a test
/// scope) has its own rows, unless the table is public: then every scope of the container uses the same source
/// (<see cref="IsShared"/>). Writes run one at a time against the committed rows, whichever scope they come from.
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
    private readonly Func<IEqualityComparer<TRow>>? _rowComparer;
    private readonly InMemoryLiveSync<TRow, TKey> _sync;

    // The committed rows: what the store holds and what has been published. Changed only under _writes (and by the load,
    // which runs before any write gets past EnsureLoading).
    private readonly Dictionary<TKey, TRow> _rows = [];
    private Task? _load;
    private Exception? _loadError;
    private IDisposable? _watch;
    private bool _disposed;

    public LocalLiveSource(
        Func<TRow, TKey> keySelector,
        ILocalStore<TRow>? store,
        IEnumerable<TRow>? initialData,
        Func<IEqualityComparer<TRow>>? rowComparer = null)
    {
        _keySelector = keySelector;
        _store = store;
        _initialData = initialData is null ? [] : [.. initialData];
        _rowComparer = rowComparer;
        _sync = new InMemoryLiveSync<TRow, TKey>(keySelector);
    }

    public bool IsRequestDependent => false;

    /// <summary>Whether several scopes use this source, so that the end of one must not end it.</summary>
    public bool IsShared { get; init; }

    /// <summary>
    /// The order in which a transaction locks several local tables. It belongs to the source and not to a scope's table:
    /// two scopes that lock the same shared tables in different orders would wait for each other forever.
    /// </summary>
    public long LockOrder { get; } = LiveSequence.Next();

    public LiveSourceRef Resolve(LiveSourceRequest request) => Ref;

    /// <summary>How many sources this scope has created. A local table that stays attached creates one.</summary>
    internal int CreateCount { get; private set; }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        CreateCount++;
        EnsureLoading();

        // The rows belong to the scope (or to everyone), not to one connection: the table may drop a source and create the next one while
        // the old one is still being torn down, so a created source must not end the shared sync. Only Dispose (end of
        // scope) does.
        return new LiveSource<TRow, TKey>(new ScopeOwnedSync(_sync));
    }

    public Task InsertAsync(TRow row, CancellationToken cancellationToken, Action? beforePublish = null, LiveTransaction? transaction = null) => WriteAsync(rows =>
    {
        var key = _keySelector(row);
        if (!rows.TryAdd(key, row))
        {
            throw new InvalidOperationException($"A {typeof(TRow).Name} with key '{key}' already exists.");
        }
    }, cancellationToken, beforePublish, transaction);

    /// <summary>Puts <paramref name="row"/> in place of the row with its key, or adds it, whichever it is once this write has its turn.</summary>
    public Task UpsertAsync(TRow row, CancellationToken cancellationToken, Action? beforePublish = null, LiveTransaction? transaction = null) =>
        WriteAsync(rows => rows[_keySelector(row)] = row, cancellationToken, beforePublish, transaction);

    /// <summary>
    /// Applies <paramref name="change"/> to the stored row: only this update's intent is saved, not other pending changes
    /// to the key (which may still fail and roll back).
    /// </summary>
    public Task UpdateAsync(TKey key, Func<TRow, TRow> change, CancellationToken cancellationToken, Action? beforePublish = null, LiveTransaction? transaction = null) => WriteAsync(rows =>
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
    }, cancellationToken, beforePublish, transaction);

    public Task DeleteAsync(TKey key, CancellationToken cancellationToken, Action? beforePublish = null, LiveTransaction? transaction = null) =>
        WriteAsync(rows => rows.Remove(key), cancellationToken, beforePublish, transaction);

    /// <summary>
    /// Applies a sequence of mutations atomically, calling <see cref="ILocalStore{TRow}.SaveAsync"/> once and publishing
    /// one combined <see cref="SyncBatch{TRow, TKey}"/>. Any failure leaves the stored rows untouched so the batch rolls back.
    /// </summary>
    public Task ApplyBatchAsync(IReadOnlyList<TableMutation<TRow, TKey>> mutations, CancellationToken cancellationToken, Action? beforePublish = null, LiveTransaction? transaction = null) =>
        WriteAsync(rows => Apply(rows, mutations), cancellationToken, beforePublish, transaction);

    /// <summary>
    /// Phase 1 of a multi-table local commit: acquires the write lock and stages the changes without saving or
    /// publishing yet, so all participating local tables validate before any store write and can revert cleanly if a
    /// sibling table's store save fails.
    /// </summary>
    public async Task<ILocalPreparedBatch> PrepareBatchAsync(
        IReadOnlyList<TableMutation<TRow, TKey>> mutations,
        Action? beforePublish,
        CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoading().ConfigureAwait(false);
            if (_loadError is { } loadError)
            {
                throw new InvalidOperationException("The local table could not be loaded.", loadError);
            }

            var changes = new RowChanges(_rows);
            Apply(changes, mutations);
            return new PreparedBatch(this, changes, beforePublish);
        }
        catch
        {
            _writes.Release();
            throw;
        }
    }

    private void Apply(RowChanges rows, IReadOnlyList<TableMutation<TRow, TKey>> mutations)
    {
        foreach (var mutation in mutations)
        {
            switch (mutation.Kind)
            {
                case LiveMutationKind.Insert:
                    var inserted = mutation.Modified!;
                    var insertKey = _keySelector(inserted);
                    if (!rows.TryAdd(insertKey, inserted))
                    {
                        throw new InvalidOperationException($"A {typeof(TRow).Name} with key '{insertKey}' already exists.");
                    }

                    break;

                case LiveMutationKind.Upsert:
                    rows[mutation.Key] = mutation.Modified!;
                    break;

                case LiveMutationKind.Update:
                    if (!rows.TryGetValue(mutation.Key, out var current))
                    {
                        throw new InvalidOperationException($"The {typeof(TRow).Name} with key '{mutation.Key}' no longer exists.");
                    }

                    rows[mutation.Key] = (mutation.Change ?? (_ => mutation.Modified!))(current);
                    break;

                case LiveMutationKind.Delete:
                    rows.Remove(mutation.Key);
                    break;
            }
        }
    }

    // Stages the change over the committed rows (no copy), saves the staged view, and only then commits and publishes
    // it, so a failed save leaves the rows as they were and LiveSet rolls the optimistic change back. This is TanStack
    // DB's order (handler / save first, then the synced write). Writes are serialized so saves land in mutation order.
    private async Task WriteAsync(
        Action<RowChanges> change,
        CancellationToken cancellationToken,
        Action? beforePublish = null,
        LiveTransaction? transaction = null)
    {
        if (IsShared)
        {
            // The rows outlive the scope, so its end doesn't take back a change made just before it, such as removing the
            // user's own row. An aborted transaction still stops here, once it is this write's turn.
            cancellationToken = CancellationToken.None;
        }

        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (transaction is { State: LiveTransactionState.Failed })
            {
                throw transaction.AbortError ?? new OperationCanceledException();
            }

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
                // A store call that throws, cancelled included, wrote nothing (stores write all or nothing, and wait for a
                // write that has started rather than abandon it), so there is nothing to undo: undoing would delete or
                // overwrite records this write never touched. A write that landed after cancellation is undone below;
                // until the commit, _rows still holds the previous state, so reverting writes it back.
                await StoreAsync(rows, cancellationToken).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await RestoreAsync(rows).ConfigureAwait(false);
                    }
                    catch (Exception revertEx)
                    {
                        _sync.Fail(revertEx);
                        throw new AggregateException(
                            "Reverting an aborted local store write failed.",
                            new OperationCanceledException(cancellationToken),
                            revertEx);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            beforePublish?.Invoke();
            rows.CommitTo(_rows);
            _sync.Push(batch);
        }
        finally
        {
            ReleaseWriteLock();
        }
    }

    /// <summary>Ends the scope's rows: completes subscribers. Called when the table's registration is disposed.</summary>
    public void Dispose()
    {
        IDisposable? watch;
        lock (_gate)
        {
            _disposed = true;
            watch = _watch;
            _watch = null;
        }

        watch?.Dispose();
        _sync.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _writes.Dispose();
    }

    // Writes a staged change to the store: only the changed rows if it is incremental, otherwise every row.
    private ValueTask StoreAsync(RowChanges changes, CancellationToken cancellationToken)
    {
        if (_store is IIncrementalLocalStore<TRow, TKey> incremental)
        {
            var (upserts, deletes) = changes.Split();
            return incremental.ApplyAsync(upserts, deletes, cancellationToken);
        }

        return _store!.SaveAsync(changes.Values, cancellationToken);
    }

    // Writes the committed state (_rows) of the keys a staged change wrote back to the store.
    private ValueTask RestoreAsync(RowChanges changes)
    {
        if (_store is IIncrementalLocalStore<TRow, TKey> incremental)
        {
            var (upserts, deletes) = changes.Inverse();
            return incremental.ApplyAsync(upserts, deletes, CancellationToken.None);
        }

        return _store!.SaveAsync(_rows.Values, CancellationToken.None);
    }

    // The store changed elsewhere (another tab): read the new state under the write lock and publish the difference as
    // synced data. Optimistic changes pending on the table stay on top of it.
    private async Task OnStoreChangedAsync(LocalStoreChangeReader<TRow, TKey> read)
    {
        try
        {
            await _writes.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await EnsureLoading().ConfigureAwait(false);
            if (_loadError is not null || Volatile.Read(ref _disposed))
            {
                return;
            }

            var changes = await read(CancellationToken.None).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            var staged = new RowChanges(_rows);
            HashSet<TKey>? seen = changes.IsComplete ? [] : null;
            var comparer = _rowComparer?.Invoke() ?? EqualityComparer<TRow>.Default;
            foreach (var row in changes.Rows)
            {
                var key = _keySelector(row);
                seen?.Add(key);
                if (!_rows.TryGetValue(key, out var current) || !comparer.Equals(current, row))
                {
                    staged[key] = row;
                }
            }

            foreach (var key in changes.DeletedKeys)
            {
                staged.Remove(key);
            }

            if (seen is not null)
            {
                foreach (var key in _rows.Keys)
                {
                    if (!seen.Contains(key))
                    {
                        staged.Remove(key);
                    }
                }
            }

            if (staged.ToBatch() is { } batch)
            {
                staged.CommitTo(_rows);
                _sync.Push(batch);
            }
        }
        finally
        {
            ReleaseWriteLock();
        }
    }

    private void ReleaseWriteLock()
    {
        try
        {
            _writes.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>The load, started on first use. Never faults; a failure is in the table's <c>Error</c>.</summary>
    internal Task Loading => EnsureLoading();

    private Task EnsureLoading()
    {
        lock (_gate)
        {
            if (_load is null && !_disposed && _store is IWatchableLocalStore<TRow, TKey> watchable)
            {
                // Watch before loading, so a change made while the load reads is not missed (it is read again after).
                _watch = watchable.Watch(OnStoreChangedAsync);
            }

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

    private sealed class PreparedBatch(
        LocalLiveSource<TRow, TKey> owner,
        RowChanges changes,
        Action? beforePublish) : ILocalPreparedBatch
    {
        private readonly SyncBatch<TRow, TKey>? _batch = changes.ToBatch();
        private RowChanges? _undo;
        private bool _savedToStore;
        private bool _released;

        public async Task SaveStoreAsync(CancellationToken cancellationToken)
        {
            if (_batch is null || owner._store is null)
            {
                return;
            }

            // Only a save that returned wrote anything (a store call that throws, cancelled included, wrote nothing), so
            // only then does a rollback have something to undo.
            await owner.StoreAsync(changes, cancellationToken).ConfigureAwait(false);
            _savedToStore = true;
        }

        public void PublishAndRelease()
        {
            try
            {
                if (_batch is not null)
                {
                    beforePublish?.Invoke();
                    _undo = changes.CommitTo(owner._rows);
                    owner._sync.Push(_batch);
                }
            }
            finally
            {
                ReleaseOnce();
            }
        }

        public async Task RollbackAndReleaseAsync()
        {
            try
            {
                if (_undo is not null)
                {
                    // Published: put the previous rows back and publish the inverse change. Either way _rows then
                    // holds the state to restore in the store.
                    var inverse = _undo.ToBatch();
                    _undo.CommitTo(owner._rows);
                    _undo = null;
                    if (inverse is not null)
                    {
                        owner._sync.Push(inverse);
                    }
                }

                if (_savedToStore && owner._store is not null)
                {
                    try
                    {
                        await owner.RestoreAsync(changes).ConfigureAwait(false);
                    }
                    catch (Exception revertEx)
                    {
                        owner._sync.Fail(revertEx);
                        throw;
                    }
                }
            }
            finally
            {
                ReleaseOnce();
            }
        }

        private void ReleaseOnce()
        {
            if (!_released)
            {
                _released = true;
                owner.ReleaseWriteLock();
            }
        }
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

        /// <summary>
        /// The staged rows and the staged deletes, for an incremental store. A delete only of a row the committed rows
        /// hold (as <see cref="ToBatch"/>): a key this write inserted and removed again was never stored by it, and its
        /// storage name may hold a record this tab doesn't own (one it couldn't read, or another tab's newer row).
        /// </summary>
        public (List<TRow> Upserts, List<TKey> Deletes) Split()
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

            return (upserts, deletes);
        }

        /// <summary>
        /// What undoes <see cref="Split"/> in the store while the committed rows still hold the previous state: the
        /// previous row of every key it wrote, and a delete only of a key it inserted.
        /// </summary>
        public (List<TRow> Upserts, List<TKey> Deletes) Inverse()
        {
            List<TRow> upserts = [];
            List<TKey> deletes = [];
            foreach (var (key, staged) in _changes)
            {
                if (committed.TryGetValue(key, out var previous))
                {
                    upserts.Add(previous);
                }
                else if (staged.HasValue)
                {
                    deletes.Add(key);
                }
            }

            return (upserts, deletes);
        }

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

internal interface ILocalPreparedBatch
{
    Task SaveStoreAsync(CancellationToken cancellationToken);

    void PublishAndRelease();

    Task RollbackAndReleaseAsync();
}

