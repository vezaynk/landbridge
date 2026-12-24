using System.Linq.Expressions;
using System.Reflection;

namespace LiveSet.Supabase;

/// <summary>Options for one <c>.Supabase(...)</c> table.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
public sealed class SupabaseTableOptions<TRow>
    where TRow : notnull
{
    private readonly HashSet<string> _readOnlyProperties = new(StringComparer.Ordinal);

    internal SupabaseTableOptions()
    {
    }

    /// <summary>The table's schema. It must be one the project's API exposes. Default <c>public</c>.</summary>
    public string Schema { get; set; } = "public";

    /// <summary>
    /// Rows asked for per request. The server may return fewer (Supabase caps a response at 1000 rows by default); the
    /// connector keeps reading until it has them all. Default 1000.
    /// </summary>
    public int PageSize { get; set; } = 1000;

    /// <summary>
    /// Reads everything again this often, or <see langword="null"/> (the default) for never. Realtime doesn't report a
    /// <c>TRUNCATE</c>, nor a row that a policy hides from the user after a change; a periodic resync picks those up.
    /// </summary>
    public TimeSpan? ResyncInterval { get; set; }

    internal bool IsPublic { get; private set; }

    internal IReadOnlySet<string> ReadOnlyProperties => _readOnlyProperties;

    /// <summary>
    /// Reads the table with the API key only and shares its rows and its subscription between every scope of the app.
    /// Only for rows that anyone may read: a signed-in user's token is never used to read them. Without it, every
    /// scope reads its own rows as its own user and nothing is shared.
    /// </summary>
    public SupabaseTableOptions<TRow> Public()
    {
        IsPublic = true;
        return this;
    }

    /// <summary>
    /// Leaves these columns out of inserts and updates, because the database fills them in (a default, a trigger, a
    /// generated column). Properties without a setter are always left out.
    /// </summary>
    /// <example><code>o.ReadOnlyColumns(t =&gt; t.CreatedAt, t =&gt; t.UpdatedAt)</code></example>
    public SupabaseTableOptions<TRow> ReadOnlyColumns(params Expression<Func<TRow, object?>>[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        foreach (var column in columns)
        {
            var body = column.Body;
            while (body is UnaryExpression { NodeType: ExpressionType.Convert } convert)
            {
                body = convert.Operand;
            }

            if (body is not MemberExpression { Member: PropertyInfo property, Expression: ParameterExpression })
            {
                throw new ArgumentException("Each read-only column must be a direct property of the row.", nameof(columns));
            }

            _readOnlyProperties.Add(property.Name);
        }

        return this;
    }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Schema);
        ArgumentOutOfRangeException.ThrowIfLessThan(PageSize, 1);
        if (ResyncInterval is { } interval)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero, nameof(ResyncInterval));
        }
    }
}
