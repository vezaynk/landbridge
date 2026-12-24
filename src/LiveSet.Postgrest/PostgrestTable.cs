using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Postgrest;

/// <summary>One database table and the rows read from it.</summary>
internal sealed record PostgrestTable<TRow, TKey>(
    string Schema,
    string Name,
    int PageSize,
    Func<TRow, TKey> KeySelector,
    PostgrestRowContract<TRow, TKey> Contract,
    LiveColumnResolver<TRow> Columns)
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Checks the finished table configuration, whose JSON names have to be the column names.</summary>
    /// <param name="builder">The table.</param>
    /// <param name="name">Its name in the database.</param>
    /// <param name="rowInfo">The row's JSON contract.</param>
    /// <param name="createKey">Makes a key of several columns from its parts. From <see cref="KeyFactory"/>.</param>
    /// <param name="schema">The database schema.</param>
    /// <param name="pageSize">The most rows to ask for at once.</param>
    /// <param name="readOnlyProperties">The properties that are not sent.</param>
    public static PostgrestTable<TRow, TKey> Create(
        LiveTableBuilder<TRow, TKey> builder, string name, JsonTypeInfo<TRow> rowInfo, Func<object[], TKey>? createKey,
        string schema, int pageSize, IReadOnlySet<string> readOnlyProperties)
    {
        var columns = builder.Options.GetColumnResolver(rowInfo);
        foreach (var (property, column) in builder.Options.ColumnMappings ?? [])
        {
            if (!string.Equals(columns.ToJsonName(column), column, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{typeof(TRow).Name}.{property} is mapped to the column '{column}' but is '{columns.ToJsonName(column)}' in JSON. PostgREST names JSON properties after columns, so use [JsonPropertyName(\"{column}\")] instead of Column(...).");
            }
        }

        var key = columns.EqualityKeyColumns;
        if (key.Count == 0)
        {
            throw new InvalidOperationException(
                $"The '{name}' table of {typeof(TRow).Name} needs a key made of columns (and no floating-point numbers). Select it directly in AddTable, as t => t.Id or, for several columns, as t => (t.A, t.B). A single one can also be named with KeyColumn(...).");
        }

        var readOnly = builder.Options.QueryProperties
            .Where(p => readOnlyProperties.Contains(p.Name))
            .Select(columns.ResolveProperty)
            .ToHashSet(StringComparer.Ordinal);
        return new PostgrestTable<TRow, TKey>(
            schema, name, pageSize, builder.Options.KeySelector, new PostgrestRowContract<TRow, TKey>(rowInfo, key, key.Count > 1 ? createKey : null, readOnly), columns);
    }

    /// <summary>What makes a key from its parts, if keys are tuples.</summary>
    public static Func<object[], TKey>? KeyFactory(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type keyType) =>
        !KeyPropertySource.IsTuple(keyType) ? null
        : keyType.GetConstructors() is [var constructor] ? parts => (TKey)constructor.Invoke(parts)
        : throw new InvalidOperationException($"The key type {keyType} can't be created. If the app is trimmed, its constructor was removed.");

    /// <summary>The names of directly selected properties.</summary>
    public static IEnumerable<string> PropertyNames(Expression<Func<TRow, object?>>[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return columns.Select(static column =>
        {
            var body = column.Body;
            while (body is UnaryExpression { NodeType: ExpressionType.Convert } convert)
            {
                body = convert.Operand;
            }

            return body is MemberExpression { Member: PropertyInfo property, Expression: ParameterExpression }
                ? property.Name
                : throw new ArgumentException("Each read-only column must be a direct property of the row.", nameof(columns));
        });
    }
}
