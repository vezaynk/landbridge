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
    public static PostgrestTable<TRow, TKey> Create(
        LiveTableBuilder<TRow, TKey> builder, string name, JsonTypeInfo<TRow> rowInfo, string schema, int pageSize, IReadOnlySet<string> readOnlyProperties)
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

        var key = columns.EqualityKeyColumn ?? throw new InvalidOperationException(
            $"The '{name}' table of {typeof(TRow).Name} needs a key that is one column (and not a floating-point number). Select it directly (t => t.Id), or name it with KeyColumn(...).");
        var readOnly = builder.Options.QueryProperties
            .Where(p => readOnlyProperties.Contains(p.Name))
            .Select(columns.ResolveProperty)
            .ToHashSet(StringComparer.Ordinal);
        return new PostgrestTable<TRow, TKey>(
            schema, name, pageSize, builder.Options.KeySelector, new PostgrestRowContract<TRow, TKey>(rowInfo, key, readOnly), columns);
    }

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
