using System.Linq.Expressions;
using LiveSet.Fetch;

namespace LiveSet.Postgrest;

/// <summary>Options for one <c>.Postgrest(...)</c> table.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
public sealed class PostgrestTableOptions<TRow>
    where TRow : notnull
{
    private readonly HashSet<string> _readOnlyProperties = new(StringComparer.Ordinal);

    internal PostgrestTableOptions()
    {
    }

    /// <summary>The table's schema. It must be one PostgREST exposes (<c>db-schemas</c>). Default <c>public</c>.</summary>
    public string Schema { get; set; } = "public";

    /// <summary>
    /// Rows asked for per request. The server may return fewer (<c>db-max-rows</c>); the connector keeps reading until it
    /// has them all. Default 1000.
    /// </summary>
    public int PageSize { get; set; } = 1000;

    /// <inheritdoc cref="LiveFetchOptions.PollInterval"/>
    /// <remarks>PostgREST doesn't report changes by others, so this is how they appear by themselves.</remarks>
    public TimeSpan? PollInterval
    {
        get => Fetch.PollInterval;
        set => Fetch.PollInterval = value;
    }

    /// <inheritdoc cref="LiveFetchOptions.KeepStaleOnPollError"/>
    public bool KeepStaleOnPollError
    {
        get => Fetch.KeepStaleOnPollError;
        set => Fetch.KeepStaleOnPollError = value;
    }

    /// <inheritdoc cref="LiveFetchOptions.OnPollError"/>
    public Action<Exception>? OnPollError
    {
        get => Fetch.OnPollError;
        set => Fetch.OnPollError = value;
    }

    /// <inheritdoc cref="LiveFetchOptions.RevalidateSeed"/>
    public bool RevalidateSeed
    {
        get => Fetch.RevalidateSeed;
        set => Fetch.RevalidateSeed = value;
    }

    internal LiveFetchOptions Fetch { get; } = new();

    internal IReadOnlySet<string> ReadOnlyProperties => _readOnlyProperties;

    /// <summary>
    /// Leaves these columns out of inserts and updates, because the database fills them in (a default, a trigger, a
    /// generated column). Properties without a setter are always left out.
    /// </summary>
    /// <example><code>o.ReadOnlyColumns(t =&gt; t.CreatedAt, t =&gt; t.UpdatedAt)</code></example>
    public PostgrestTableOptions<TRow> ReadOnlyColumns(params Expression<Func<TRow, object?>>[] columns)
    {
        _readOnlyProperties.UnionWith(PostgrestTable<TRow, int>.PropertyNames(columns));
        return this;
    }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Schema);
        ArgumentOutOfRangeException.ThrowIfLessThan(PageSize, 1);
    }
}
