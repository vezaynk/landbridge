using System.Collections.Concurrent;

namespace LiveSet.Testing;

/// <summary>
/// An <see cref="ILiveSourceFactory{TRow, TKey}"/> over <see cref="InMemoryLiveSync{TRow, TKey}"/>s keyed by an arbitrary
/// string, so tests can exercise shared upstreams and context switches without a real backend (spec §5). The sync for a key
/// persists across creates and is shared by every table on the key; tests prepare data through
/// <see cref="this[string]"/> before or after a table connects.
/// </summary>
public sealed class InMemoryLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>, IClientEvaluatedSubsetSourceFactory
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>The key a fixed source resolves to.</summary>
    public const string DefaultKey = "default";

    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<LiveSourceRequest, string>? _keyForRequest;
    private readonly TimeProvider? _time;
    private readonly ConcurrentDictionary<string, InMemoryLiveSync<TRow, TKey>> _syncs = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Key, LiveSeed<TRow>? Seed)> _creates = new();

    /// <summary>
    /// Creates the factory. With <paramref name="keyForRequest"/> the source is request-dependent and each request reads
    /// the key it returns (the user name, a context value, or both); without it every scope reads <see cref="DefaultKey"/>.
    /// </summary>
    public InMemoryLiveSource(Func<TRow, TKey> keySelector, Func<LiveSourceRequest, string>? keyForRequest = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        _keySelector = keySelector;
        _keyForRequest = keyForRequest;
        _time = timeProvider;
    }

    /// <inheritdoc />
    public bool IsRequestDependent => _keyForRequest is not null;

    /// <summary>The sync for <paramref name="key"/>, created on first access.</summary>
    public InMemoryLiveSync<TRow, TKey> this[string key] => _syncs.GetOrAdd(key, _ => new InMemoryLiveSync<TRow, TKey>(_keySelector, _time));

    /// <summary>The sync for <see cref="DefaultKey"/>.</summary>
    public InMemoryLiveSync<TRow, TKey> Default => this[DefaultKey];

    /// <summary>Every <see cref="Create"/> call, in order, with the seed it was given.</summary>
    public IReadOnlyList<(string Key, LiveSeed<TRow>? Seed)> Creates => [.. _creates];

    /// <inheritdoc />
    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new LiveSourceRef(_keyForRequest?.Invoke(request) ?? DefaultKey);
    }

    /// <inheritdoc />
    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        _creates.Enqueue((source.Key, seed));
        var sync = this[source.Key];
        return new LiveSource<TRow, TKey>(new CreatedSync(sync), fence: sync, createSeed: sync.CreateSeed);
    }

    /// <summary>
    /// One create's view of the shared sync: disposing it completes only the observers subscribed through it, so a
    /// table being released can't end another table (for example its replacement) on the same key.
    /// </summary>
    private sealed class CreatedSync(InMemoryLiveSync<TRow, TKey> sync)
        : ILiveSync<TRow, TKey>,
          ILiveSubsetLoader<TRow, TKey>,
          IColumnAwareSubsetLoader<TRow>,
          IObservable<SyncBatch<TRow, TKey>>
    {
        private readonly Lock _gate = new();
        private readonly HashSet<IObserver<SyncBatch<TRow, TKey>>> _observers = new(ReferenceEqualityComparer.Instance);
        private readonly List<IDisposable> _subsetHandles = [];
        private bool _disposed;

        public IObservable<SyncBatch<TRow, TKey>> Batches => this;

        public void SetColumnResolver(LiveColumnResolver<TRow> resolver) =>
            ((IColumnAwareSubsetLoader<TRow>)sync).SetColumnResolver(resolver);

        public IDisposable SubscribeSubset(
            LiveSubset subset,
            Action<IReadOnlyList<TRow>> onSnapshot,
            Action<Exception> onError)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return System.Reactive.Disposables.Disposable.Empty;
                }
            }

            var stopped = 0;
            var handle = sync.SubscribeSubset(
                subset,
                rows =>
                {
                    if (Volatile.Read(ref stopped) == 0)
                    {
                        onSnapshot(rows);
                    }
                },
                err =>
                {
                    if (Volatile.Read(ref stopped) == 0)
                    {
                        onError(err);
                    }
                });

            var disposedDuring = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposedDuring = true;
                }
                else
                {
                    _subsetHandles.Add(handle);
                }
            }

            if (disposedDuring)
            {
                Interlocked.Exchange(ref stopped, 1);
                handle.Dispose();
                return System.Reactive.Disposables.Disposable.Empty;
            }

            return new Unsubscriber(() =>
            {
                Interlocked.Exchange(ref stopped, 1);
                lock (_gate)
                {
                    _subsetHandles.Remove(handle);
                }

                handle.Dispose();
            });
        }

        public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            lock (_gate)
            {
                _observers.Add(observer);
            }

            var inner = sync.Batches.Subscribe(observer);
            return new Unsubscriber(() =>
            {
                lock (_gate)
                {
                    _observers.Remove(observer);
                }

                inner.Dispose();
            });
        }

        public ValueTask DisposeAsync()
        {
            IObserver<SyncBatch<TRow, TKey>>[] mine;
            IDisposable[] subsets;
            lock (_gate)
            {
                _disposed = true;
                mine = [.. _observers];
                _observers.Clear();
                subsets = [.. _subsetHandles];
                _subsetHandles.Clear();
            }

            foreach (var handle in subsets)
            {
                handle.Dispose();
            }

            return sync.Complete(mine);
        }

        private sealed class Unsubscriber(Action dispose) : IDisposable
        {
            private Action? _dispose = dispose;

            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}

/// <summary>Registration helpers for in-memory sources.</summary>
public static class InMemoryLiveSourceExtensions
{
    /// <summary>Uses <paramref name="source"/> as the table's source.</summary>
    public static LiveTableBuilder<TRow, TKey> InMemory<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, InMemoryLiveSource<TRow, TKey> source)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);
        return builder.Source(_ => source);
    }
}
