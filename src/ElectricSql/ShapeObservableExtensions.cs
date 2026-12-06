using System.Collections.Immutable;
using System.Text.Json.Serialization.Metadata;

namespace ElectricSql;

/// <summary>Projections over shape states that work without System.Reactive.</summary>
public static class ShapeObservableExtensions
{
    /// <summary>
    /// Re-keys a shape's rows by a domain key (for example the primary key), updating incrementally from
    /// <see cref="ShapeState{TRow}.Changes"/>. Each subscription keeps its own index, so different key selectors
    /// over the same shape never interfere.
    /// </summary>
    public static IObservable<ImmutableDictionary<TKey, TRow>> IndexBy<TRow, TKey>(
        this IObservable<ShapeState<TRow>> source,
        Func<TRow, TKey> keySelector,
        IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(keySelector);
        return new IndexByObservable<TRow, TKey>(source, keySelector, comparer);
    }

    /// <summary>Projects each state to its rows.</summary>
    public static IObservable<IReadOnlyList<TRow>> Rows<TRow>(this IObservable<ShapeState<TRow>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new SelectObservable<ShapeState<TRow>, IReadOnlyList<TRow>>(source, s => s.Rows);
    }

    /// <summary>
    /// Projects each up-to-date state with <paramref name="selector"/>, emitting only when the result changes according
    /// to <paramref name="comparer"/> (<see cref="EqualityComparer{T}.Default"/> when <see langword="null"/>).
    /// </summary>
    public static IObservable<TResult> Select<TRow, TResult>(
        this IObservable<ShapeState<TRow>> source,
        Func<ShapeState<TRow>, TResult> selector,
        IEqualityComparer<TResult>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        return new DistinctSelectObservable<TRow, TResult>(source, selector, comparer ?? EqualityComparer<TResult>.Default);
    }

    private sealed class IndexByObservable<TRow, TKey>(
        IObservable<ShapeState<TRow>> source,
        Func<TRow, TKey> keySelector,
        IEqualityComparer<TKey>? comparer) : IObservable<ImmutableDictionary<TKey, TRow>>
        where TKey : notnull
    {
        public IDisposable Subscribe(IObserver<ImmutableDictionary<TKey, TRow>> observer)
        {
            var indexer = new Indexer(observer, keySelector, comparer);
            indexer.SetUpstream(source.Subscribe(indexer));
            return indexer;
        }

        private sealed class Indexer(
            IObserver<ImmutableDictionary<TKey, TRow>> observer,
            Func<TRow, TKey> keySelector,
            IEqualityComparer<TKey>? comparer) : IObserver<ShapeState<TRow>>, IDisposable
        {
            private readonly ImmutableDictionary<TKey, TRow>.Builder _rows = ImmutableDictionary.CreateBuilder<TKey, TRow>(comparer);
            private readonly Dictionary<string, TKey> _keys = new(StringComparer.Ordinal);
            private readonly Dictionary<TKey, List<string>> _electricKeysByDomainKey = new(comparer);
            private long _version = -1;
            private IDisposable? _upstream;
            private bool _stopped;

            public void SetUpstream(IDisposable upstream)
            {
                // The source may already have failed synchronously while subscribing.
                if (Volatile.Read(ref _stopped))
                {
                    upstream.Dispose();
                    return;
                }

                _upstream = upstream;
            }

            public void Dispose()
            {
                _stopped = true;
                Interlocked.Exchange(ref _upstream, null)?.Dispose();
            }

            public void OnCompleted()
            {
                if (!_stopped)
                {
                    _stopped = true;
                    observer.OnCompleted();
                }
            }

            public void OnError(Exception error)
            {
                if (!_stopped)
                {
                    _stopped = true;
                    observer.OnError(error);
                }
            }

            public void OnNext(ShapeState<TRow> state)
            {
                if (_stopped)
                {
                    return;
                }

                ImmutableDictionary<TKey, TRow> result;
                try
                {
                    if (_version < 0 || state.IsReset || state.Version != _version + 1)
                    {
                        Rebuild(state);
                    }
                    else
                    {
                        foreach (var change in state.Changes)
                        {
                            Apply(change, state);
                        }
                    }

                    _version = state.Version;
                    result = _rows.ToImmutable();
                }
                catch (Exception ex)
                {
                    // A throwing key selector ends the sequence: report once, then detach from the shape.
                    OnError(ex);
                    Dispose();
                    return;
                }

                observer.OnNext(result);
            }

            private void Rebuild(ShapeState<TRow> state)
            {
                _rows.Clear();
                _keys.Clear();
                _electricKeysByDomainKey.Clear();
                foreach (var (electricKey, row) in state.Value)
                {
                    var key = keySelector(row);
                    _keys[electricKey] = key;
                    GetOrCreateBucket(key).Add(electricKey);
                    _rows[key] = row;
                }
            }

            private void Apply(ShapeChange<TRow> change, ShapeState<TRow> state)
            {
                if (_keys.Remove(change.Key, out var oldKey))
                {
                    if (_electricKeysByDomainKey.TryGetValue(oldKey, out var bucket))
                    {
                        var wasDisplayed = bucket.Count > 0 && string.Equals(bucket[^1], change.Key, StringComparison.Ordinal);
                        bucket.Remove(change.Key);
                        if (bucket.Count == 0)
                        {
                            _electricKeysByDomainKey.Remove(oldKey);
                            _rows.Remove(oldKey);
                        }
                        else if (wasDisplayed)
                        {
                            if (state.Value.TryGetValue(bucket[^1], out var survivingRow))
                            {
                                _rows[oldKey] = survivingRow;
                            }
                            else
                            {
                                _rows.Remove(oldKey);
                            }
                        }
                    }
                    else
                    {
                        _rows.Remove(oldKey);
                    }
                }

                if (change.Operation != ChangeOperation.Delete && change.Row is { } row)
                {
                    var key = keySelector(row);
                    _keys[change.Key] = key;
                    GetOrCreateBucket(key).Add(change.Key);
                    _rows[key] = row;
                }
            }

            private List<string> GetOrCreateBucket(TKey key)
            {
                if (!_electricKeysByDomainKey.TryGetValue(key, out var bucket))
                {
                    bucket = [];
                    _electricKeysByDomainKey[key] = bucket;
                }

                return bucket;
            }
        }
    }

    private sealed class SelectObservable<TSource, TResult>(IObservable<TSource> source, Func<TSource, TResult> selector) : IObservable<TResult>
    {
        public IDisposable Subscribe(IObserver<TResult> observer) => source.Subscribe(new Selector(observer, selector));

        private sealed class Selector(IObserver<TResult> observer, Func<TSource, TResult> selector) : IObserver<TSource>
        {
            public void OnCompleted() => observer.OnCompleted();

            public void OnError(Exception error) => observer.OnError(error);

            public void OnNext(TSource value) => observer.OnNext(selector(value));
        }
    }

    private sealed class DistinctSelectObservable<TRow, TResult>(
        IObservable<ShapeState<TRow>> source,
        Func<ShapeState<TRow>, TResult> selector,
        IEqualityComparer<TResult> comparer) : IObservable<TResult>
    {
        public IDisposable Subscribe(IObserver<TResult> observer)
        {
            var inner = new DistinctSelector(observer, selector, comparer);
            inner.SetUpstream(source.Subscribe(inner));
            return inner;
        }

        private sealed class DistinctSelector(
            IObserver<TResult> observer,
            Func<ShapeState<TRow>, TResult> selector,
            IEqualityComparer<TResult> comparer) : IObserver<ShapeState<TRow>>, IDisposable
        {
            private IDisposable? _upstream;
            private TResult? _previous;
            private bool _hasValue;
            private bool _stopped;

            public void SetUpstream(IDisposable upstream)
            {
                if (Volatile.Read(ref _stopped))
                {
                    upstream.Dispose();
                    return;
                }

                _upstream = upstream;
            }

            public void Dispose()
            {
                _stopped = true;
                Interlocked.Exchange(ref _upstream, null)?.Dispose();
            }

            public void OnCompleted()
            {
                if (!_stopped)
                {
                    _stopped = true;
                    observer.OnCompleted();
                }
            }

            public void OnError(Exception error)
            {
                if (!_stopped)
                {
                    _stopped = true;
                    observer.OnError(error);
                }
            }

            public void OnNext(ShapeState<TRow> state)
            {
                if (_stopped || !state.IsUpToDate)
                {
                    return;
                }

                TResult next;
                try
                {
                    next = selector(state);
                }
                catch (Exception ex)
                {
                    OnError(ex);
                    Dispose();
                    return;
                }

                if (_hasValue && comparer.Equals(_previous!, next))
                {
                    return;
                }

                _previous = next;
                _hasValue = true;
                observer.OnNext(next);
            }
        }
    }
}

/// <summary>Typed shape and long-lived observable extensions for <see cref="IElectricClient"/>.</summary>
public static class ElectricClientExtensions
{
    /// <summary>Returns the cached materialized shape for <paramref name="shape"/>.</summary>
    public static Shape<TRow> GetShape<TRow>(this IElectricClient client, ShapeDefinition<TRow> shape)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.GetShape(shape.Options, shape.TypeInfo);
    }

    /// <summary>Gets the cached shape for <paramref name="shape"/>, starting a new one from <paramref name="seed"/>.</summary>
    /// <seealso cref="IElectricClient.GetShape{TRow}(ShapeStreamOptions, System.Text.Json.Serialization.Metadata.JsonTypeInfo{TRow}?, ShapeSeed{TRow}?)"/>
    public static Shape<TRow> GetShape<TRow>(this IElectricClient client, ShapeDefinition<TRow> shape, ShapeSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.GetShape(shape.Options, shape.TypeInfo, seed);
    }

    /// <summary>Gets the cached shape for <paramref name="shape"/> and waits for its first sync.</summary>
    public static Task<Shape<TRow>> PreloadShapeAsync<TRow>(
        this IElectricClient client,
        ShapeDefinition<TRow> shape,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.PreloadShapeAsync(shape.Options, shape.TypeInfo, cancellationToken);
    }

    /// <summary>Stops and removes the cached stream (and its shapes) for <paramref name="shape"/>.</summary>
    public static ValueTask<bool> EvictAsync<TRow>(this IElectricClient client, ShapeDefinition<TRow> shape)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.EvictAsync(shape.Options);
    }

    /// <summary>
    /// An observable of the cached shape's states that looks the shape up each time it is subscribed to. Unlike a
    /// <see cref="Shape{TRow}"/> instance, it stays valid after the idle policy evicts the shape, so it is safe to keep
    /// in singletons and fields.
    /// </summary>
    public static IObservable<ShapeState<TRow>> ObserveShape<TRow>(
        this IElectricClient client,
        ShapeStreamOptions options,
        JsonTypeInfo<TRow>? typeInfo = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        var resolved = client.ResolveTypeInfo(typeInfo);
        return new DeferredShape<TRow>(client, options, resolved);
    }

    /// <summary>
    /// An observable of the cached shape's states for <paramref name="shape"/> that stays valid across idle evictions.
    /// </summary>
    public static IObservable<ShapeState<TRow>> ObserveShape<TRow>(this IElectricClient client, ShapeDefinition<TRow> shape)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.ObserveShape(shape.Options, shape.TypeInfo);
    }

    private sealed class DeferredShape<TRow>(IElectricClient client, ShapeStreamOptions options, JsonTypeInfo<TRow> typeInfo)
        : IObservable<ShapeState<TRow>>
    {
        public IDisposable Subscribe(IObserver<ShapeState<TRow>> observer) => client.GetShape(options, typeInfo).Subscribe(observer);
    }
}
