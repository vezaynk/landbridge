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

    public Task InsertAsync(TRow row, CancellationToken cancellationToken) => WriteAsync(rows =>
    {
        var key = _keySelector(row);
        if (!rows.TryAdd(key, row))
        {
            throw new InvalidOperationException($"A {typeof(TRow).Name} with key '{key}' already exists.");
        }

        return new SyncBatch<TRow, TKey>([row], [], IsReset: false, IsSynced: true);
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

        var row = change(current);
        rows[key] = row;
        return new SyncBatch<TRow, TKey>([row], [], IsReset: false, IsSynced: true);
    }, cancellationToken);

    public Task DeleteAsync(TKey key, CancellationToken cancellationToken) => WriteAsync(rows =>
        rows.Remove(key) ? new SyncBatch<TRow, TKey>([], [key], IsReset: false, IsSynced: true) : null, cancellationToken);

    // Applies the change to a copy, saves the copy, and only then publishes it, so a failed save leaves the rows as they
    // were and LiveSet rolls the optimistic change back. Writes are serialized so saves land in mutation order.
    private async Task WriteAsync(Func<Dictionary<TKey, TRow>, SyncBatch<TRow, TKey>?> change, CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoading().ConfigureAwait(false);
            if (_loadError is { } loadError)
            {
                throw new InvalidOperationException("The local table could not be loaded.", loadError);
            }

            var rows = new Dictionary<TKey, TRow>(_sync.Rows);
            if (change(rows) is not { } batch)
            {
                return;
            }

            if (_store is not null)
            {
                await _store.SaveAsync(rows.Values, cancellationToken).ConfigureAwait(false);
            }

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
}
