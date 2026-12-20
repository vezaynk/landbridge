using System.Text.Json.Serialization.Metadata;
using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// Creates Electric sources for one table (spec §9.3): a fixed shape, or a shape computed from the context. Source keys
/// come from <see cref="ElectricSourceKey"/>; the client's shape cache shares one stream per shape between scopes.
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The table's key.</typeparam>
public sealed class ElectricLiveSourceFactory<TRow, TKey> : ILiveSourceFactory<TRow, TKey>, IClientEvaluatedSubsetSourceFactory
    where TRow : notnull
    where TKey : notnull
{
    private readonly IElectricClient _client;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<LiveContext, ShapeDefinition<TRow>>? _shapeFactory;
    private readonly JsonTypeInfo<TRow>? _fixedTypeInfo;
    private readonly LiveSourceRef? _fixed;
    private readonly TimeProvider? _time;
    private readonly LiveSyncMode _syncMode;

    /// <summary>A factory for a fixed shape.</summary>
    /// <param name="client">The Electric client (singleton).</param>
    /// <param name="keySelector">The table's key selector.</param>
    /// <param name="shape">The shape.</param>
    /// <param name="timeProvider">Clock for fence timeouts.</param>
    /// <param name="syncMode">How the table loads rows (<see cref="LiveSyncMode.Eager"/>, <see cref="LiveSyncMode.OnDemand"/>, or <see cref="LiveSyncMode.Progressive"/>).</param>
    public ElectricLiveSourceFactory(
        IElectricClient client,
        Func<TRow, TKey> keySelector,
        ShapeDefinition<TRow> shape,
        TimeProvider? timeProvider = null,
        LiveSyncMode syncMode = LiveSyncMode.Eager)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(keySelector);
        _client = client;
        _keySelector = keySelector;
        _time = timeProvider;
        _syncMode = syncMode;
        _fixedTypeInfo = shape.TypeInfo;
        _fixed = ElectricSourceKey.Create<TRow, TKey>(NormalizeForKey(shape, syncMode), allowDynamicValues: true);
    }

    /// <summary>A factory for a request-dependent shape (spec §9.3).</summary>
    /// <param name="client">The Electric client (singleton).</param>
    /// <param name="keySelector">The table's key selector.</param>
    /// <param name="shapeFactory">Builds the shape a context may read. Called on each context change; it must be pure and
    /// must not use dynamic <see cref="RequestValue"/>s.</param>
    /// <param name="timeProvider">Clock for fence timeouts.</param>
    /// <param name="syncMode">How the table loads rows (<see cref="LiveSyncMode.Eager"/>, <see cref="LiveSyncMode.OnDemand"/>, or <see cref="LiveSyncMode.Progressive"/>).</param>
    public ElectricLiveSourceFactory(
        IElectricClient client,
        Func<TRow, TKey> keySelector,
        Func<LiveContext, ShapeDefinition<TRow>> shapeFactory,
        TimeProvider? timeProvider = null,
        LiveSyncMode syncMode = LiveSyncMode.Eager)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(shapeFactory);
        _client = client;
        _keySelector = keySelector;
        _shapeFactory = shapeFactory;
        _time = timeProvider;
        _syncMode = syncMode;
    }

    /// <inheritdoc />
    public bool IsRequestDependent => _shapeFactory is not null;

    /// <inheritdoc />
    JsonTypeInfo<TRow>? ILiveSourceFactory<TRow, TKey>.RowTypeInfo
    {
        get
        {
            if (_fixedTypeInfo is not null)
            {
                return _fixedTypeInfo;
            }

            try
            {
                return _client.ResolveTypeInfo<TRow>();
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The request's shape carries a dynamic <see cref="RequestValue"/>.</exception>
    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _fixed ?? ElectricSourceKey.For<TRow, TKey>(NormalizeForKey(_shapeFactory!(request.Context), _syncMode));
    }

    /// <inheritdoc />
    /// <remarks>
    /// With a seed whose resume token is valid, the shape starts from the seed's rows, handle and offset if the client
    /// has no stream for it yet. A malformed token is ignored, and an expired handle gets a 409 from Electric; either way
    /// the shape syncs from scratch and its first reset replaces the seed.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="source"/> was not produced by an Electric factory
    /// (its <see cref="LiveSourceRef.State"/> is not a <see cref="ShapeDefinition{TRow}"/>).</exception>
    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.State is not ShapeDefinition<TRow> shape || shape.Options is null)
        {
            throw new ArgumentException(
                $"The source '{source.Key}' carries no ShapeDefinition<{typeof(TRow).Name}>. Build Electric source refs with ElectricSourceKey.For.",
                nameof(source));
        }

        switch (_syncMode)
        {
            case LiveSyncMode.OnDemand:
            {
                var typeInfo = _client.ResolveTypeInfo(shape.TypeInfo);
                var coordinator = ElectricSubsetCoordinator<TRow, TKey>.GetOrCreate(
                    _client, shape.Options, typeInfo, _keySelector, _time);
                var sync = new ElectricOnDemandSync<TRow, TKey>(coordinator);
                return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: null, subsetLoader: sync);
            }

            case LiveSyncMode.Progressive:
            {
                var typeInfo = _client.ResolveTypeInfo(shape.TypeInfo);
                var fullShape = shape.Options.Log == LogMode.Full
                    ? shape
                    : new ShapeDefinition<TRow>(shape.Options with { Log = LogMode.Full }, typeInfo);
                var fullSync = new ElectricLiveSync<TRow, TKey>(_client, fullShape, _keySelector, ToShapeSeed(source, fullShape, seed), _time);
                var coordinator = ElectricSubsetCoordinator<TRow, TKey>.GetOrCreate(
                    _client, shape.Options, typeInfo, _keySelector, _time);
                var progSync = new ElectricProgressiveSync<TRow, TKey>(fullSync, coordinator);
                return new LiveSource<TRow, TKey>(progSync, fence: progSync, createSeed: progSync.CreateSeed, subsetLoader: progSync);
            }

            default:
            {
                var sync = new ElectricLiveSync<TRow, TKey>(_client, shape, _keySelector, ToShapeSeed(source, shape, seed), _time);
                return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
            }
        }
    }

    private static ShapeDefinition<TRow> NormalizeForKey(ShapeDefinition<TRow> shape, LiveSyncMode syncMode)
    {
        if (shape.Options is null || syncMode != LiveSyncMode.OnDemand)
        {
            return shape;
        }

        return shape.Options.Log == LogMode.ChangesOnly && shape.Options.Offset is null && shape.Options.Handle is null
            ? shape
            : new ShapeDefinition<TRow>(
                shape.Options with { Log = LogMode.ChangesOnly, Offset = null, Handle = null },
                shape.TypeInfo);
    }

    /// <summary>The <see cref="ShapeSeed{TRow}"/> to resume from, or <see langword="null"/> to sync from scratch.</summary>
    internal static ShapeSeed<TRow>? ToShapeSeed(LiveSourceRef source, ShapeDefinition<TRow> shape, LiveSeed<TRow>? seed)
    {
        if (seed is null
            || (seed.SourceKey.Length > 0 && !string.Equals(seed.SourceKey, source.Key, StringComparison.Ordinal))
            || shape.Options.Log != LogMode.Full
            || shape.Options.Offset is not null
            || shape.Options.Handle is not null
            || !ElectricResumeToken.TryParse(seed.ResumeToken, out var handle, out var offset, out var snapshots, out var txIds))
        {
            return null;
        }

        var rows = new Dictionary<string, TRow>(seed.Rows.Count, StringComparer.Ordinal);
        foreach (var row in seed.Rows)
        {
            if (string.IsNullOrEmpty(row.SourceRowKey))
            {
                return null; // Rows without Electric keys can't be matched by later changes; resync instead.
            }

            rows[row.SourceRowKey] = row.Row;
        }

        return new ShapeSeed<TRow>(handle, offset, rows) { Snapshots = snapshots, TxIds = txIds };
    }
}
