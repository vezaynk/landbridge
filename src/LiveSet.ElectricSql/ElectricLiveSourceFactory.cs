using System.Security.Claims;
using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// Creates Electric sources for one table (spec §9.3): a fixed shape, or a shape computed from the user. Source keys
/// come from <see cref="ElectricSourceKey"/>; the client's shape cache shares one stream per shape between scopes.
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The table's key.</typeparam>
public sealed class ElectricLiveSourceFactory<TRow, TKey> : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly IElectricClient _client;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<ClaimsPrincipal, ShapeDefinition<TRow>>? _shapeFactory;
    private readonly LiveSourceRef? _fixed;
    private readonly TimeProvider? _time;

    /// <summary>A factory for a fixed shape.</summary>
    /// <param name="client">The Electric client (singleton).</param>
    /// <param name="keySelector">The table's key selector.</param>
    /// <param name="shape">The shape.</param>
    /// <param name="timeProvider">Clock for fence timeouts.</param>
    public ElectricLiveSourceFactory(IElectricClient client, Func<TRow, TKey> keySelector, ShapeDefinition<TRow> shape, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(keySelector);
        _client = client;
        _keySelector = keySelector;
        _time = timeProvider;
        _fixed = ElectricSourceKey.Create<TRow, TKey>(shape, allowDynamicValues: true);
    }

    /// <summary>A factory for a user-dependent shape (spec §9.3).</summary>
    /// <param name="client">The Electric client (singleton).</param>
    /// <param name="keySelector">The table's key selector.</param>
    /// <param name="shapeFactory">Builds the shape a user may read. Called on each identity change; it must be pure and
    /// must not use dynamic <see cref="RequestValue"/>s.</param>
    /// <param name="timeProvider">Clock for fence timeouts.</param>
    public ElectricLiveSourceFactory(
        IElectricClient client,
        Func<TRow, TKey> keySelector,
        Func<ClaimsPrincipal, ShapeDefinition<TRow>> shapeFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(shapeFactory);
        _client = client;
        _keySelector = keySelector;
        _shapeFactory = shapeFactory;
        _time = timeProvider;
    }

    /// <inheritdoc />
    public bool IsUserDependent => _shapeFactory is not null;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The user's shape carries a dynamic <see cref="RequestValue"/>.</exception>
    public LiveSourceRef Resolve(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return _fixed ?? ElectricSourceKey.For<TRow, TKey>(_shapeFactory!(user));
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

        var sync = new ElectricLiveSync<TRow, TKey>(_client, shape, _keySelector, ToShapeSeed(source, shape, seed), _time);
        return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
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
