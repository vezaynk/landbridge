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
    private readonly Func<TRow, string, (bool Found, object? Value)>? _dynamicColumns;
    private readonly ConcurrentDictionary<MemberInfo, string?> _cache = new();

    public LiveColumnResolver(
        PropertyInfo[] properties,
        IReadOnlyDictionary<string, string>? explicitMappings,
        JsonTypeInfo<TRow>? typeInfo,
        Func<TRow, string, (bool Found, object? Value)>? dynamicColumns = null)
    {
        _typeInfo = typeInfo;
        _dynamicColumns = dynamicColumns;
        _propertyToColumn = new Dictionary<string, string>(StringComparer.Ordinal);
        _columnToProperty = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);

        foreach (var prop in properties)
        {
            var col = ComputeColumnName(prop, explicitMappings, typeInfo);
            _propertyToColumn[prop.Name] = col;
            _columnToProperty.TryAdd(col, prop);
            if (explicitMappings is null || !explicitMappings.ContainsKey(prop.Name))
            {
                _columnToProperty.TryAdd(prop.Name, prop);
            }
        }

        if (explicitMappings is not null)
        {
            foreach (var (propName, colName) in explicitMappings)
            {
                _propertyToColumn[propName] = colName;
            }
        }
    }

    /// <summary>
    /// The column holding the table's key, compared by equality (<see langword="null"/> when it is unknown, is a
    /// floating-point type or is more than one column). Sources can use it to page through rows in a stable order.
    /// </summary>
    public string? EqualityKeyColumn => EqualityKeyColumns is [var column] ? column : null;

    /// <summary>The columns of the table's key, in the key's order. Empty when they are unknown.</summary>
    public IReadOnlyList<string> EqualityKeyColumns { get; internal set; } = [];

    public string ResolveProperty(PropertyInfo property)
    {
        if (_propertyToColumn.TryGetValue(property.Name, out var mapped))
        {
            return mapped;
        }

        return _cache.GetOrAdd(property, m => ComputeColumnName((PropertyInfo)m, null, _typeInfo))!;
    }

    /// <summary>
    /// The row's JSON name for <paramref name="columnName"/>, which differs from it after a <c>.Column(...)</c> override;
    /// a column that isn't a row property keeps its name.
    /// </summary>
    public string ToJsonName(string columnName) =>
        _columnToProperty.TryGetValue(columnName, out var prop) ? ComputeColumnName(prop, null, _typeInfo) : columnName;

    public bool TryGetColumnValue(TRow row, string columnName, out object? value)
    {
        if (_columnToProperty.TryGetValue(columnName, out var prop))
        {
            value = prop.GetValue(row);
            return true;
        }

        if (_dynamicColumns is { } dyn)
        {
            var (found, val) = dyn(row, columnName);
            value = val;
            return found;
        }

        value = null;
        return false;
    }

    public bool TryGetColumnPushdownInfo(string columnName, out Type? propertyType)
    {
        if (_columnToProperty.TryGetValue(columnName, out var prop))
        {
            propertyType = prop.PropertyType;
            return true;
        }

        if (_dynamicColumns is not null)
        {
            propertyType = null;
            return true;
        }

        propertyType = null;
        return false;
    }

    public bool IsOrderColumnPushable(string columnName, bool trustSourceOrdering, out string? unpushableReason)
    {
        if (_columnToProperty.TryGetValue(columnName, out var prop))
        {
            if (LiveSubsetTranslator.IsPushableOrderType(prop.PropertyType, trustSourceOrdering))
            {
                unpushableReason = null;
                return true;
            }

            var underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            unpushableReason = $"OrderBy on '{underlying.Name}' depends on database collation or representation and is evaluated in memory";
            return false;
        }

        if (_dynamicColumns is not null)
        {
            if (trustSourceOrdering)
            {
                unpushableReason = null;
                return true;
            }

            unpushableReason = $"OrderBy on dynamic column '{columnName}' requires TrustSourceOrdering and is evaluated in memory";
            return false;
        }

        unpushableReason = $"OrderBy column '{columnName}' is not a direct mapped row property";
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

        // When `.DynamicColumns(...)` is configured, also recognize dictionary indexer / `GetValueOrDefault` access
        // (such as `(string?)row.Fields["status"]`, `(int)row.Fields["priority"]`, or `row.Fields.GetValueOrDefault("status")`)
        // with a constant/closure string column key.
        if (_dynamicColumns is not null
            && UnwrapDynamicDictionaryAccess(current) is MethodCallExpression { Method.Name: "get_Item" or "GetValueOrDefault" } dictCall)
        {
            var (dictTarget, keyArg, explicitDefaultArg) = dictCall switch
            {
                { Object: { } instance, Arguments: [var singleKey] } => (instance, singleKey, (Expression?)null),
                { Object: null, Method.IsStatic: true, Arguments: [var extTarget, var extKey] } => (extTarget, extKey, (Expression?)null),
                { Object: null, Method.IsStatic: true, Arguments: [var extTarget, var extKey, var defArg] }
                    when dictCall.Method.Name == "GetValueOrDefault" => (extTarget, extKey, defArg),
                _ => ((Expression?)null, (Expression?)null, (Expression?)null),
            };

            var validGetValueOrDefault = dictCall.Method.Name != "GetValueOrDefault"
                || (explicitDefaultArg is null
                    ? (!dictCall.Type.IsValueType || Nullable.GetUnderlyingType(dictCall.Type) is not null)
                    : (!LiveSubsetTranslator.ContainsParameter(explicitDefaultArg, rowParameter)
                        && LiveSubsetTranslator.TryEvaluateConstantOrClosure(explicitDefaultArg, out var defVal)
                        && defVal is null));

            if (validGetValueOrDefault
                && dictTarget is not null
                && keyArg?.Type == typeof(string)
                && IsRowOrRowMember(dictTarget, rowParameter)
                && !LiveSubsetTranslator.ContainsParameter(keyArg, rowParameter)
                && LiveSubsetTranslator.TryEvaluateConstantOrClosure(keyArg, out var rawKey)
                && rawKey is string { Length: > 0 } resolvedKey)
            {
                var effectiveType = UnwrapNullableValueAccess(expression).Type;
                columnName = resolvedKey;
                columnType = effectiveType;
                canBeNull = !columnType.IsValueType || Nullable.GetUnderlyingType(columnType) is not null;
                return true;
            }
        }

        columnName = string.Empty;
        columnType = typeof(object);
        canBeNull = true;
        return false;
    }

    private static bool IsRowOrRowMember(Expression expr, ParameterExpression rowParameter)
    {
        var stripped = StripConvert(expr);
        if (stripped == rowParameter)
        {
            return true;
        }

        return stripped is MemberExpression { Expression: { } inner } && StripConvert(inner) == rowParameter;
    }

    private static Expression UnwrapNullableValueAccess(Expression expr)
    {
        var stripped = StripConvert(expr);
        if (stripped is MemberExpression { Member: PropertyInfo { Name: "Value" } valueProp, Expression: { } nullableTarget }
            && Nullable.GetUnderlyingType(nullableTarget.Type) is not null
            && valueProp.DeclaringType == nullableTarget.Type)
        {
            return nullableTarget;
        }

        return expr;
    }

    private static Expression UnwrapDynamicDictionaryAccess(Expression expr)
    {
        while (true)
        {
            expr = StripConvert(expr);
            if (expr is MemberExpression { Member: PropertyInfo { Name: "Value" } valueProp, Expression: { } nullableTarget }
                && Nullable.GetUnderlyingType(nullableTarget.Type) is not null
                && valueProp.DeclaringType == nullableTarget.Type)
            {
                expr = nullableTarget;
                continue;
            }

            if (expr is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary
                && unary.Operand.Type == typeof(object))
            {
                expr = unary.Operand;
                continue;
            }

            return expr;
        }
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
