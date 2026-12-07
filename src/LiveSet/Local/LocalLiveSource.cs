using System.Security.Claims;
using LiveSet.Testing;

namespace LiveSet;

/// <summary>
/// The source behind <see cref="LocalLiveSetExtensions"/>: rows held in memory for one scope, optionally loaded from and
/// saved to an <see cref="ILocalStore{TRow}"/>. Registered with <see cref="Microsoft.Extensions.DependencyInjection.ServiceLifetime.Scoped"/>
/// lifetime, so each scope (a WebAssembly app, a Server circuit, a test scope) has its own rows.
/// </summary>
internal sealed class LocalLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>The source key: a local table has exactly one source per scope.</summary>
    public const string Key = "local";

    private static readonly LiveSourceRef Ref = new(Key);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Func<TRow, TKey> _keySelector;
    private readonly ILocalStore<TRow>? _store;
    private readonly IReadOnlyList<TRow> _initialData;
    private readonly InMemoryLiveSync<TRow, TKey> _sync;
    private Task? _load;
    private Exception? _loadError;

    public LocalLiveSource(Func<TRow, TKey> keySelector, ILocalStore<TRow>? store, IEnumerable<TRow>? initialData)
    {
        _keySelector = keySelector;
        _store = store;
        _initialData = initialData is null ? [] : [.. initialData];
        _sync = new InMemoryLiveSync<TRow, TKey>(keySelector);
    }

    public bool IsUserDependent => false;

    public LiveSourceRef Resolve(ClaimsPrincipal user) => Ref;

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        EnsureLoading();

        // The rows belong to the scope, not to one collection: the pool may stop a collection and build the next one
        // while the old one is still being torn down, so a collection's source must not end the shared sync. Only
        // Dispose (end of scope) does.
        return new LiveSource<TRow, TKey>(new ScopeOwnedSync(_sync));
    }

    public Task InsertAsync(TRow row, CancellationToken cancellationToken, Action? beforePublish = null) => WriteAsync(rows =>
    {
        var key = _keySelector(row);
        if (!rows.TryAdd(key, row))
        {
            throw new InvalidOperationException($"A {typeof(TRow).Name} with key '{key}' already exists.");
        }

        return new SyncBatch<TRow, TKey>([row], [], IsReset: false, IsSynced: true);
    }, cancellationToken, beforePublish);

    /// <summary>
    /// Applies <paramref name="change"/> to the stored row: only this update's intent is saved, not other pending changes
    /// to the key (which may still fail and roll back).
    /// </summary>
    public Task UpdateAsync(TKey key, Func<TRow, TRow> change, CancellationToken cancellationToken, Action? beforePublish = null) => WriteAsync(rows =>
    {
        if (!rows.TryGetValue(key, out var current))
        {
            throw new InvalidOperationException($"The {typeof(TRow).Name} with key '{key}' no longer exists.");
        }

        var row = change(current);
        rows[key] = row;
        return new SyncBatch<TRow, TKey>([row], [], IsReset: false, IsSynced: true);
    }, cancellationToken, beforePublish);

    public Task DeleteAsync(TKey key, CancellationToken cancellationToken, Action? beforePublish = null) => WriteAsync(rows =>
        rows.Remove(key) ? new SyncBatch<TRow, TKey>([], [key], IsReset: false, IsSynced: true) : null, cancellationToken, beforePublish);

    /// <summary>
    /// Applies a sequence of mutations atomically, calling <see cref="ILocalStore{TRow}.SaveAsync"/> once and publishing
    /// one combined <see cref="SyncBatch{TRow, TKey}"/>. Any failure leaves the stored rows untouched so the batch rolls back.
    /// </summary>
    public Task ApplyBatchAsync(IReadOnlyList<TableMutation<TRow, TKey>> mutations, CancellationToken cancellationToken, Action? beforePublish = null) =>
        WriteAsync(rows => ComputeBatch(rows, mutations), cancellationToken, beforePublish);

    /// <summary>
    /// Phase 1 of a multi-table local commit: acquires the write lock and computes the next dictionary in memory without
    /// saving or publishing yet, so all participating local tables validate before any store write and can revert cleanly
    /// if a sibling table's store save fails.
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

            var previousRows = new Dictionary<TKey, TRow>(_sync.Rows);
            var nextRows = new Dictionary<TKey, TRow>(previousRows);
            var batch = ComputeBatch(nextRows, mutations);
            return new PreparedBatch(this, previousRows, nextRows, batch, beforePublish);
        }
        catch
        {
            _writes.Release();
            throw;
        }
    }

    private SyncBatch<TRow, TKey>? ComputeBatch(Dictionary<TKey, TRow> rows, IReadOnlyList<TableMutation<TRow, TKey>> mutations)
    {
        var before = new HashSet<TKey>(rows.Keys);
        var touched = new HashSet<TKey>();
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

                    touched.Add(insertKey);
                    break;

                case LiveMutationKind.Update:
                    if (!rows.TryGetValue(mutation.Key, out var current))
                    {
                        throw new InvalidOperationException($"The {typeof(TRow).Name} with key '{mutation.Key}' no longer exists.");
                    }

                    var updated = (mutation.Change ?? (_ => mutation.Modified!))(current);
                    rows[mutation.Key] = updated;
                    touched.Add(mutation.Key);
                    break;

                case LiveMutationKind.Delete:
                    if (rows.Remove(mutation.Key))
                    {
                        touched.Add(mutation.Key);
                    }

                    break;
            }
        }

        if (touched.Count == 0)
        {
            return null;
        }

        var upserts = new List<TRow>();
        var deletes = new List<TKey>();
        foreach (var key in touched)
        {
            if (rows.TryGetValue(key, out var finalRow))
            {
                upserts.Add(finalRow);
            }
            else if (before.Contains(key))
            {
                deletes.Add(key);
            }
        }

        return upserts.Count == 0 && deletes.Count == 0
            ? null
            : new SyncBatch<TRow, TKey>(upserts, deletes, IsReset: false, IsSynced: true);
    }

    // Applies the change to a copy, saves the copy, and only then publishes it, so a failed save leaves the rows as they
    // were and LiveSet rolls the optimistic change back. Writes are serialized so saves land in mutation order.
    private async Task WriteAsync(
        Func<Dictionary<TKey, TRow>, SyncBatch<TRow, TKey>?> change,
        CancellationToken cancellationToken,
        Action? beforePublish = null)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoading().ConfigureAwait(false);
            if (_loadError is { } loadError)
            {
                throw new InvalidOperationException("The local table could not be loaded.", loadError);
            }

            var previousRows = new Dictionary<TKey, TRow>(_sync.Rows);
            var rows = new Dictionary<TKey, TRow>(previousRows);
            if (change(rows) is not { } batch)
            {
                return;
            }

            if (_store is not null)
            {
                try
                {
                    await _store.SaveAsync(rows.Values, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception saveEx) when (cancellationToken.IsCancellationRequested || saveEx is OperationCanceledException)
                {
                    try
                    {
                        await _store.SaveAsync(previousRows.Values, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception revertEx)
                    {
                        _sync.Fail(revertEx);
                        throw new AggregateException(
                            "Reverting an aborted local store write failed.",
                            saveEx,
                            revertEx);
                    }

                    throw;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await _store.SaveAsync(previousRows.Values, CancellationToken.None).ConfigureAwait(false);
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
        _sync.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _writes.Dispose();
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
            return _load ??= LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        if (_store is null)
        {
            _sync.Reset(_initialData, isSynced: true);
            return;
        }

        try
        {
            var rows = await _store.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            _sync.Reset([.. _initialData, .. rows], isSynced: true);
        }
        catch (Exception ex)
        {
            // Reported through the table's Error (and to writers, above); the load task itself never faults, so a table
            // that is only read doesn't leave an unobserved exception behind.
            _loadError = ex;
            _sync.Fail(ex);
        }
    }

    /// <summary>The shared sync, without ending it when one collection's source is disposed.</summary>
    private sealed class ScopeOwnedSync(InMemoryLiveSync<TRow, TKey> inner) : ILiveSync<TRow, TKey>
    {
        public IObservable<SyncBatch<TRow, TKey>> Batches => inner.Batches;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PreparedBatch(
        LocalLiveSource<TRow, TKey> owner,
        Dictionary<TKey, TRow> previousRows,
        Dictionary<TKey, TRow> nextRows,
        SyncBatch<TRow, TKey>? batch,
        Action? beforePublish) : ILocalPreparedBatch
    {
        private bool _savedToStore;
        private bool _published;
        private bool _released;

        public async Task SaveStoreAsync(CancellationToken cancellationToken)
        {
            if (batch is null || owner._store is null)
            {
                return;
            }

            try
            {
                await owner._store.SaveAsync(nextRows.Values, cancellationToken).ConfigureAwait(false);
                _savedToStore = true;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested || ex is OperationCanceledException)
            {
                _savedToStore = true;
                throw;
            }
        }

        public void PublishAndRelease()
        {
            try
            {
                if (batch is not null)
                {
                    beforePublish?.Invoke();
                    owner._sync.Push(batch);
                    _published = true;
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
                if (_published)
                {
                    owner._sync.Reset(previousRows.Values, isSynced: true);
                }

                if (_savedToStore && owner._store is not null)
                {
                    try
                    {
                        await owner._store.SaveAsync(previousRows.Values, CancellationToken.None).ConfigureAwait(false);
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
}

internal interface ILocalPreparedBatch
{
    Task SaveStoreAsync(CancellationToken cancellationToken);

    void PublishAndRelease();

    Task RollbackAndReleaseAsync();
}
