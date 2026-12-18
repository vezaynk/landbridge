using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet;

/// <summary>
/// Resolves C# row properties on <typeparamref name="TRow"/> to application/connector column names (and back, for in-memory
/// subset evaluation) using explicit <c>.Column(...)</c> overrides, <see cref="JsonPropertyNameAttribute"/>,
/// <see cref="JsonTypeInfo{T}"/> naming policies, or the C# property name.
/// </summary>
internal sealed class LiveColumnResolver<TRow>
    where TRow : notnull
{
    public static LiveColumnResolver<TRow> Default { get; } = new([], null, null);

    private readonly Dictionary<string, string> _propertyToColumn;
    private readonly Dictionary<string, PropertyInfo> _columnToProperty;
    private readonly JsonTypeInfo<TRow>? _typeInfo;
    private readonly ConcurrentDictionary<MemberInfo, string?> _cache = new();

    public LiveColumnResolver(
        PropertyInfo[] properties,
        IReadOnlyDictionary<string, string>? explicitMappings,
        JsonTypeInfo<TRow>? typeInfo)
    {
        _typeInfo = typeInfo;
        _propertyToColumn = new Dictionary<string, string>(StringComparer.Ordinal);
        _columnToProperty = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);

        foreach (var prop in properties)
        {
            var col = ComputeColumnName(prop, explicitMappings, typeInfo);
            _propertyToColumn[prop.Name] = col;
            _columnToProperty.TryAdd(col, prop);
        }

        if (explicitMappings is not null)
        {
            foreach (var (propName, colName) in explicitMappings)
            {
                _propertyToColumn[propName] = colName;
            }
        }
    }

    public string ResolveProperty(PropertyInfo property)
    {
        if (_propertyToColumn.TryGetValue(property.Name, out var mapped))
        {
            return mapped;
        }

        return _cache.GetOrAdd(property, m => ComputeColumnName((PropertyInfo)m, null, _typeInfo))!;
    }

    public bool TryGetPropertyGetter(string columnName, out Func<TRow, object?> getter)
    {
        if (_columnToProperty.TryGetValue(columnName, out var prop))
        {
            getter = row => prop.GetValue(row);
            return true;
        }

        getter = default!;
        return false;
    }

    /// <summary>
    /// Extracts a direct column reference from <paramref name="expression"/> when it accesses a public instance property on
    /// <paramref name="rowParameter"/> (including <see cref="Nullable{T}.Value"/> unwrapping).
    /// </summary>
    public bool TryResolveColumnAccess(
        Expression expression,
        ParameterExpression rowParameter,
        out string columnName,
        out Type columnType,
        out bool canBeNull)
    {
        var current = StripConvert(expression);

        // Unwrap nullable.Value (e.g. t.ProjectId.Value == 5 -> column ProjectId).
        if (current is MemberExpression { Member: PropertyInfo { Name: "Value" } valueProp, Expression: { } nullableTarget }
            && Nullable.GetUnderlyingType(nullableTarget.Type) is not null
            && valueProp.DeclaringType == nullableTarget.Type)
        {
            current = StripConvert(nullableTarget);
        }

        if (current is MemberExpression { Member: PropertyInfo prop, Expression: { } target }
            && StripConvert(target) == rowParameter
            && prop.GetIndexParameters().Length == 0)
        {
            columnName = ResolveProperty(prop);
            columnType = prop.PropertyType;
            canBeNull = !columnType.IsValueType || Nullable.GetUnderlyingType(columnType) is not null;
            return true;
        }

        columnName = string.Empty;
        columnType = typeof(object);
        canBeNull = true;
        return false;
    }

    /// <summary>Extracts <c>t.NullableProp.HasValue</c> as a column nullability check.</summary>
    public bool TryResolveNullableHasValue(
        Expression expression,
        ParameterExpression rowParameter,
        out string columnName)
    {
        var current = StripConvert(expression);
        if (current is MemberExpression { Member: PropertyInfo { Name: "HasValue" } hasValProp, Expression: { } nullableTarget }
            && Nullable.GetUnderlyingType(nullableTarget.Type) is not null
            && hasValProp.DeclaringType == nullableTarget.Type
            && TryResolveColumnAccess(nullableTarget, rowParameter, out columnName, out _, out _))
        {
            return true;
        }

        columnName = string.Empty;
        return false;
    }

    internal static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary)
        {
            // Keep narrowing/semantic conversions that change value representation unless boxing/lifting/enum-cast.
            var from = Nullable.GetUnderlyingType(unary.Operand.Type) ?? unary.Operand.Type;
            var to = Nullable.GetUnderlyingType(unary.Type) ?? unary.Type;
            if (from == to
                || to == typeof(object)
                || to.IsAssignableFrom(from)
                || (from.IsEnum && to == Enum.GetUnderlyingType(from))
                || (to.IsEnum && from == Enum.GetUnderlyingType(to)))
            {
                expression = unary.Operand;
                continue;
            }

            break;
        }

        return expression;
    }

    private static string ComputeColumnName(
        PropertyInfo prop,
        IReadOnlyDictionary<string, string>? explicitMappings,
        JsonTypeInfo<TRow>? typeInfo)
    {
        if (explicitMappings is not null && explicitMappings.TryGetValue(prop.Name, out var explicitCol))
        {
            return explicitCol;
        }

        if (prop.GetCustomAttribute<JsonPropertyNameAttribute>() is { Name: { Length: > 0 } jsonName })
        {
            return jsonName;
        }

        if (typeInfo?.Options.PropertyNamingPolicy is { } policy)
        {
            return policy.ConvertName(prop.Name);
        }

        return prop.Name;
    }
}
