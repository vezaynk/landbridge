using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ElectricSql;

/// <summary>
/// Creates shape streams and caches them by their options, like <c>getShapeStream</c>/<c>getShape</c> in
/// <c>@electric-sql/react</c>. Idle cached streams are disconnected and later evicted according to
/// <see cref="ElectricClientOptions.Cache"/>.
/// </summary>
public interface IElectricClient
{
    /// <summary>The client-wide settings.</summary>
    ElectricClientOptions Options { get; }

    /// <summary>Creates a new, uncached stream. The caller owns and disposes it; it is never evicted.</summary>
    ShapeStream CreateShapeStream(ShapeStreamOptions options);

    /// <summary>
    /// Returns the cached stream for equal options, creating it on first use. A cached stream lives while something
    /// observes it; holding a reference without subscribing does not keep it alive (see <see cref="ShapeCacheOptions"/>).
    /// Use <see cref="CreateShapeStream"/> to own a stream's lifetime.
    /// </summary>
    ShapeStream GetShapeStream(ShapeStreamOptions options);

    /// <summary>
    /// Resolves the <see cref="JsonTypeInfo{T}"/> contract for <typeparamref name="TRow"/>, returning
    /// <paramref name="typeInfo"/> when supplied or falling back to <see cref="ElectricClientOptions.TypeInfoResolver"/>.
    /// </summary>
    JsonTypeInfo<TRow> ResolveTypeInfo<TRow>(JsonTypeInfo<TRow>? typeInfo = null);

    /// <summary>
    /// Returns the cached materialized shape for equal options and row contract. When <paramref name="typeInfo"/> is
    /// <see langword="null"/>, it is resolved from <see cref="ElectricClientOptions.TypeInfoResolver"/>.
    /// </summary>
    Shape<TRow> GetShape<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo = null);

    /// <summary>
    /// Like <see cref="GetShape{TRow}(ShapeStreamOptions, JsonTypeInfo{TRow}?)"/>, but when no stream is cached for
    /// <paramref name="options"/> yet, starts it from <paramref name="seed"/>: the shape begins with the seed's rows and the
    /// stream resumes from the seed's handle and offset instead of refetching. When a stream is already cached, the seed
    /// is ignored and the cached shape is returned. If Electric no longer knows the seed's handle, the stream receives a
    /// 409 and refetches from scratch as usual, replacing the seeded rows.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> sets <see cref="ShapeStreamOptions.Offset"/> or <see cref="ShapeStreamOptions.Handle"/>,
    /// or uses <see cref="LogMode.ChangesOnly"/> (seeding is supported for full-log shapes only).
    /// </exception>
    Shape<TRow> GetShape<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo, ShapeSeed<TRow>? seed);

    /// <summary>Gets the cached shape and waits for its first sync. The TypeScript <c>preloadShape</c>.</summary>
    /// <remarks>A preloaded shape nobody observes is subject to the idle policy like any other.</remarks>
    Task<Shape<TRow>> PreloadShapeAsync<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo = null, CancellationToken cancellationToken = default);

    /// <summary>Stops and removes the cached stream (and its shapes) for these options. Returns false if none was cached.</summary>
    ValueTask<bool> EvictAsync(ShapeStreamOptions options);
}

/// <summary>The default <see cref="IElectricClient"/>.</summary>
public sealed class ElectricClient : IElectricClient, IAsyncDisposable, IDisposable
{
    private readonly Func<HttpClient> _httpFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _time;
    private readonly ShapeCacheOptions? _cache;
    private readonly object _gate = new();
    private readonly Dictionary<ShapeStreamOptions, CacheEntry> _entries = [];
    private readonly Internal.ExpiredShapesCache _expiredShapes = new();
    private readonly ITimer? _sweeper;
    private JsonSerializerOptions? _serializerOptions;
    private IJsonTypeInfoResolver? _serializerResolver;
    private bool _disposed;

    /// <summary>Creates a client that sends every request through <paramref name="httpClient"/>.</summary>
    /// <exception cref="ArgumentException"><see cref="ElectricClientOptions.BaseUri"/> is missing or relative.</exception>
    public ElectricClient(HttpClient httpClient, ElectricClientOptions options, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null)
        : this(() => httpClient, options, loggerFactory, timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
    }

    /// <summary>Creates a client that takes a client from <paramref name="httpClientFactory"/> for each request, so connection pools rotate.</summary>
    public ElectricClient(
        IHttpClientFactory httpClientFactory,
        IOptions<ElectricClientOptions> options,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null)
        : this(() => httpClientFactory.CreateClient(ElectricServiceCollectionExtensions.HttpClientName), options.Value, loggerFactory, timeProvider)
    {
    }

    private ElectricClient(Func<HttpClient> httpFactory, ElectricClientOptions options, ILoggerFactory? loggerFactory, TimeProvider? timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (ElectricClientOptions.GetValidationError(options) is { } error)
        {
            throw new ArgumentException(error, nameof(options));
        }

        _httpFactory = httpFactory;
        Options = options;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _time = timeProvider ?? TimeProvider.System;
        _cache = options.Cache;

        if (_cache?.SweepInterval is { } interval)
        {
            _sweeper = _time.CreateTimer(_ => Sweep(), null, interval, interval);
        }
    }

    /// <inheritdoc />
    public ElectricClientOptions Options { get; }

    /// <inheritdoc />
    public ShapeStream CreateShapeStream(ShapeStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        return new ShapeStream(
            _httpFactory,
            options.WithDefaultUrl(Options.ShapeUrl),
            Options,
            _loggerFactory.CreateLogger<ShapeStream>(),
            _time,
            _expiredShapes);
    }

    /// <inheritdoc />
    public ShapeStream GetShapeStream(ShapeStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            return GetOrCreateStreamEntry(options).Stream;
        }
    }

    /// <inheritdoc />
    public JsonTypeInfo<TRow> ResolveTypeInfo<TRow>(JsonTypeInfo<TRow>? typeInfo = null)
    {
        if (typeInfo is not null)
        {
            return typeInfo;
        }

        var resolver = Options.TypeInfoResolver;
        if (resolver is JsonSerializerContext context && context.GetTypeInfo(typeof(TRow)) is JsonTypeInfo<TRow> fromContext)
        {
            return fromContext;
        }

        if (resolver is not null)
        {
            JsonSerializerOptions serializerOptions;
            lock (_gate)
            {
                if (_serializerOptions is null || !ReferenceEquals(_serializerResolver, resolver))
                {
                    _serializerResolver = resolver;
                    _serializerOptions = new JsonSerializerOptions { TypeInfoResolver = resolver };
                }

                serializerOptions = _serializerOptions;
            }

            if (serializerOptions.TryGetTypeInfo(typeof(TRow), out var resolved) && resolved is JsonTypeInfo<TRow> typed)
            {
                return typed;
            }
        }

        throw new InvalidOperationException(
            $"No JsonTypeInfo<{typeof(TRow).Name}> was supplied and ElectricClientOptions.TypeInfoResolver " +
            $"could not resolve {typeof(TRow)}. Pass a JsonTypeInfo<{typeof(TRow).Name}> or set " +
            "ElectricClientOptions.TypeInfoResolver (for example to your JsonSerializerContext.Default).");
    }

    /// <inheritdoc />
    public Shape<TRow> GetShape<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo = null) =>
        GetShape(options, typeInfo, seed: null);

    /// <inheritdoc />
    public Shape<TRow> GetShape<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo, ShapeSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (seed is not null)
        {
            if (options.Offset is not null || options.Handle is not null)
            {
                throw new ArgumentException("A seeded shape takes its offset and handle from the seed; leave ShapeStreamOptions.Offset and Handle unset.", nameof(options));
            }

            if (options.Log == LogMode.ChangesOnly)
            {
                throw new ArgumentException("Seeding is supported for full-log shapes only.", nameof(options));
            }
        }

        var resolvedTypeInfo = ResolveTypeInfo(typeInfo);
        var replayNeeded = false;
        ShapeStream? streamToReplay = null;
        Shape<TRow> result;

        lock (_gate)
        {
            // The cache key stays the canonical options; only a freshly created stream starts from the seed.
            var entry = GetOrCreateStreamEntry(options, seed is null ? null : options with { Offset = seed.Offset, Handle = seed.Handle }, out var isNewEntry);
            if (entry.Shapes.TryGetValue(resolvedTypeInfo, out var cached))
            {
                return (Shape<TRow>)cached.Shape;
            }

            var appliedSeed = isNewEntry ? seed : null;

            // Share the single cached stream for these options (so GetShapeStream(options) == shape.Stream).
            // If that stream already started consuming past offset -1, replay from -1 so the newly attached
            // shape materializes the full initial snapshot alongside any existing shapes.
            replayNeeded = entry.Stream.PrepareForNewShapeSubscriber();
            try
            {
                var created = new Shape<TRow>(
                    entry.Stream,
                    resolvedTypeInfo,
                    _loggerFactory.CreateLogger("ElectricSql.Shape"),
                    awaitingInitialReplay: replayNeeded,
                    seed: appliedSeed)
                {
                    OwnedByCache = true,
                };
                created.UsageChanged += () => OnUsageChanged(entry);
                entry.Shapes[resolvedTypeInfo] = new CachedShape(created, () => created.SubscriberCount, created.DisposeCore);
                streamToReplay = entry.Stream;
                result = created;
            }
            catch
            {
                if (replayNeeded)
                {
                    entry.Stream.ReleasePendingReplay();
                }

                throw;
            }
        }

        if (replayNeeded)
        {
            streamToReplay!.TriggerReplayFromStart();
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<Shape<TRow>> PreloadShapeAsync<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo = null, CancellationToken cancellationToken = default)
    {
        var shape = GetShape(options, typeInfo);
        await shape.GetValueAsync(cancellationToken).ConfigureAwait(false);
        return shape;
    }

    /// <inheritdoc />
    public async ValueTask<bool> EvictAsync(ShapeStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        CacheEntry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(options, out entry))
            {
                return false;
            }
        }

        await DisposeEntryAsync(entry).ConfigureAwait(false);
        return true;
    }

    /// <summary>Stops every cached stream.</summary>
    public async ValueTask DisposeAsync()
    {
        List<Exception>? errors = null;
        foreach (var entry in TakeAllForDisposal())
        {
            try
            {
                await DisposeEntryAsync(entry).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException(errors);
        }
    }

    /// <summary>Stops every cached stream without waiting.</summary>
    public void Dispose()
    {
        foreach (var entry in TakeAllForDisposal())
        {
            DisposeEntry(entry);
        }
    }

    /// <summary>Runs the idle policy now. Called periodically by a timer; internal for tests.</summary>
    internal void Sweep()
    {
        if (_cache is null)
        {
            return;
        }

        var evicted = new List<CacheEntry>();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var now = _time.GetUtcNow();
            var idle = new List<CacheEntry>();
            foreach (var entry in _entries.Values)
            {
                if (IsInUse(entry))
                {
                    entry.IdleSince = null;
                    continue;
                }

                var idleFor = now - (entry.IdleSince ??= now);
                var stoppedWithError = entry.Stream.Completion.IsCompleted && entry.Stream.Error is not null;
                if (stoppedWithError || (_cache.EvictAfter is { } evictAfter && idleFor >= evictAfter))
                {
                    // Errored streams go at once, so the next use retries instead of getting a dead stream.
                    evicted.Add(entry);
                    continue;
                }

                if (_cache.DisconnectAfter is { } disconnectAfter && idleFor >= disconnectAfter && entry.Stream.HasStarted)
                {
                    entry.Stream.SuspendForIdle();
                }

                idle.Add(entry);
            }

            if (_cache.MaxIdleStreams is { } max && idle.Count > max)
            {
                // Entries fetched since the last sweep are about to be subscribed to; never evict them for space.
                var recent = _cache.SweepInterval ?? TimeSpan.Zero;
                evicted.AddRange(idle
                    .Where(e => now - e.LastTouched >= recent)
                    .OrderBy(e => e.IdleSince)
                    .Take(idle.Count - max));
            }

            foreach (var entry in evicted)
            {
                _entries.Remove(entry.Options);
            }
        }

        foreach (var entry in evicted)
        {
            DisposeEntry(entry);
        }
    }

    private CacheEntry GetOrCreateStreamEntry(ShapeStreamOptions options) => GetOrCreateStreamEntry(options, null, out _);

    /// <param name="options">The cache key.</param>
    /// <param name="createWith">Options for the stream if one has to be created (a seeded resume); defaults to <paramref name="options"/>.</param>
    /// <param name="created">True when this call created the entry.</param>
    private CacheEntry GetOrCreateStreamEntry(ShapeStreamOptions options, ShapeStreamOptions? createWith, out bool created)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        created = false;
        var now = _time.GetUtcNow();
        if (_entries.TryGetValue(options, out var existing))
        {
            var stream = existing.Stream;
            var disposedOutside = stream.IsDisposed;
            var deadAndIdle = stream.Completion.IsCompleted && stream.Error is not null && !IsInUse(existing);
            if (!disposedOutside && !deadAndIdle)
            {
                Touch(existing, now);
                return existing;
            }

            _entries.Remove(options);
            DisposeEntry(existing);
        }

        var entry = new CacheEntry(options, CreateShapeStream(createWith ?? options)) { IdleSince = now, LastTouched = now };
        entry.Stream.UsageChanged += () => OnUsageChanged(entry);
        _entries[options] = entry;
        created = true;
        return entry;
    }

    private static void Touch(CacheEntry entry, DateTimeOffset now)
    {
        // Fetching the entry restarts its idle clock, so it can't be evicted between this call and a subscription.
        entry.LastTouched = now;
        if (entry.IdleSince is not null)
        {
            entry.IdleSince = now;
        }
    }

    private void OnUsageChanged(CacheEntry entry)
    {
        lock (_gate)
        {
            if (!IsInUse(entry))
            {
                entry.IdleSince ??= _time.GetUtcNow();
                return;
            }

            entry.IdleSince = null;

            // Reconnect at once on use; the stream catches up from the offset it was suspended at. Inside the lock so
            // a concurrent sweep can't suspend it again in between.
            entry.Stream.ResumeFromIdle();
        }
    }

    private static bool IsInUse(CacheEntry entry) =>
        entry.Stream.ExternalSubscriberCount > 0 || entry.Shapes.Values.Any(s => s.SubscriberCount() > 0);

    private List<CacheEntry> TakeAllForDisposal()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return [];
            }

            _disposed = true;
            _sweeper?.Dispose();
            var all = _entries.Values.ToList();
            _entries.Clear();
            return all;
        }
    }

    private static void DisposeEntry(CacheEntry entry)
    {
        foreach (var shape in entry.Shapes.Values)
        {
            shape.Dispose();
        }

        entry.Stream.Dispose();
    }

    private static async ValueTask DisposeEntryAsync(CacheEntry entry)
    {
        foreach (var shape in entry.Shapes.Values)
        {
            shape.Dispose();
        }

        await entry.Stream.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record CachedShape(object Shape, Func<int> SubscriberCount, Action Dispose);

    private sealed class CacheEntry(ShapeStreamOptions options, ShapeStream stream)
    {
        public ShapeStreamOptions Options { get; } = options;

        public ShapeStream Stream { get; } = stream;

        public Dictionary<object, CachedShape> Shapes { get; } = [];

        /// <summary>When the entry last stopped being observed; <see langword="null"/> while in use.</summary>
        public DateTimeOffset? IdleSince { get; set; }

        /// <summary>When the entry was last handed out by the cache.</summary>
        public DateTimeOffset LastTouched { get; set; }
    }
}
