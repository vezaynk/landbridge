using System.Globalization;
using System.Text;
using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// Translates a normalized <see cref="LiveSubset"/> into Electric's <see cref="SubsetParams"/> (<see cref="SubsetExpression"/>,
/// parameterized <c>$n</c> bindings, <see cref="SubsetOrderBy"/>, <c>Limit</c>, and <c>Offset</c>), broadening conservatively
/// whenever a SQL construct could evaluate narrower than .NET semantics.
/// </summary>
public static class ElectricSubsetTranslator
{
    /// <summary>
    /// Converts <paramref name="subset"/> into Electric <see cref="SubsetParams"/>. Returns <c>IsAlwaysEmpty = true</c> when
    /// the subset's predicate statically evaluates to <see langword="false"/> so callers can short-circuit with zero rows
    /// instead of sending untyped SQL parameters.
    /// </summary>
    public static (bool IsAlwaysEmpty, SubsetParams Params) Translate(LiveSubset subset)
    {
        var (isAlwaysEmpty, _, subsetParams) = TranslateCore(subset);
        return (isAlwaysEmpty, subsetParams);
    }

    internal static (bool IsAlwaysEmpty, bool IsWhereExact, SubsetParams Params) TranslateCore(LiveSubset subset, ElectricEnumFormatter? enums = null)
    {
        ArgumentNullException.ThrowIfNull(subset);
        if (subset.Where is LiveWhereConstant { Value: false } or LiveWhereIn { Values.Count: 0 })
        {
            return (true, true, new SubsetParams());
        }

        var parameters = new List<string>();
        SubsetExpression? whereExpr = null;
        var whereExact = true;
        if (subset.Where is not null)
        {
            var (expr, isExact) = TranslateWhere(subset.Where, parameters, enums);
            whereExact = isExact;
            whereExpr = expr;
        }

        List<SubsetOrderBy>? orderExpr = null;
        if (subset.OrderBy.Count > 0)
        {
            orderExpr = new List<SubsetOrderBy>(subset.OrderBy.Count);
            foreach (var clause in subset.OrderBy)
            {
                var isDesc = clause.Direction == LiveSortDirection.Descending;
                orderExpr.Add(new SubsetOrderBy(
                    clause.Column,
                    isDesc ? SortDirection.Descending : SortDirection.Ascending,
                    isDesc ? NullsOrder.Last : NullsOrder.First));
            }
        }

        // Electric requires subset__order_by whenever subset__limit or subset__offset is sent, and we must omit
        // server-side slicing whenever the SQL WHERE clause had to broaden a conjunct.
        var canSlice = whereExact && orderExpr is { Count: > 0 };
        var result = new SubsetParams
        {
            WhereExpr = whereExpr,
            Params = parameters.Count > 0 ? parameters : null,
            OrderByExpr = orderExpr,
            Limit = canSlice ? subset.Limit : null,
            Offset = canSlice ? subset.Offset : null,
        };

        return (false, whereExact, result);
    }

    private static (SubsetExpression? Expr, bool IsExact) TranslateWhere(LiveWhereNode node, List<string> parameters, ElectricEnumFormatter? enums)
    {
        switch (node)
        {
            case LiveWhereConstant { Value: true }:
                return (null, true);

            case LiveWhereIsNull isNull:
                return (SubsetExpression.Function("isNull", SubsetExpression.Column(isNull.Column)), true);

            case LiveWhereComparison cmp:
            {
                if (!TryFormatValue(cmp.Column, cmp.Value, enums, out var formatted, out var isEnumName))
                {
                    return (null, false);
                }

                if (isEnumName && cmp.Operator is not (LiveComparisonOperator.Equal or LiveComparisonOperator.NotEqual))
                {
                    // The database would compare names alphabetically (or in its enum's own order), not by value.
                    return (null, false);
                }

                var col = SubsetExpression.Column(cmp.Column);
                var param = AddParam(parameters, formatted);

                if (cmp.Operator == LiveComparisonOperator.NotEqual)
                {
                    var notEq = SubsetExpression.Function("not", SubsetExpression.Eq(col, param));
                    if (cmp.ColumnCanBeNull)
                    {
                        return (SubsetExpression.Or(SubsetExpression.Function("isNull", col), notEq), true);
                    }

                    return (notEq, true);
                }

                var fn = cmp.Operator switch
                {
                    LiveComparisonOperator.Equal => "eq",
                    LiveComparisonOperator.GreaterThan => "gt",
                    LiveComparisonOperator.GreaterThanOrEqual => "gte",
                    LiveComparisonOperator.LessThan => "lt",
                    LiveComparisonOperator.LessThanOrEqual => "lte",
                    _ => null,
                };

                return fn is null
                    ? (null, false)
                    : (SubsetExpression.Function(fn, col, param), true);
            }

            case LiveWhereIn inNode:
            {
                var elements = new string?[inNode.Values.Count];
                for (var i = 0; i < inNode.Values.Count; i++)
                {
                    if (!TryFormatValue(inNode.Column, inNode.Values[i], enums, out var formatted, out _))
                    {
                        return (null, false);
                    }

                    elements[i] = formatted;
                }

                var arrayLiteral = PgArray.Literal(elements);
                var param = AddParam(parameters, arrayLiteral);
                return (SubsetExpression.Function("in", SubsetExpression.Column(inNode.Column), param), true);
            }

            case LiveWhereString str:
                return TranslateString(str, parameters);

            case LiveWhereNot not:
            {
                var checkpoint = parameters.Count;
                var (inner, innerExact) = TranslateWhere(not.Operand, parameters, enums);
                if (inner is null || !innerExact)
                {
                    // Never negate a broadened approximation: roll back its parameters and broaden to unconditional.
                    if (parameters.Count > checkpoint)
                    {
                        parameters.RemoveRange(checkpoint, parameters.Count - checkpoint);
                    }

                    return (null, false);
                }

                return (SubsetExpression.Function("not", inner), true);
            }

            case LiveWhereAnd and:
            {
                var children = new List<SubsetExpression>(and.Clauses.Count);
                var allExact = true;
                foreach (var clause in and.Clauses)
                {
                    var checkpoint = parameters.Count;
                    var (expr, exact) = TranslateWhere(clause, parameters, enums);
                    if (expr is not null)
                    {
                        children.Add(expr);
                        allExact &= exact;
                    }
                    else
                    {
                        if (parameters.Count > checkpoint)
                        {
                            parameters.RemoveRange(checkpoint, parameters.Count - checkpoint);
                        }

                        allExact = false;
                    }
                }

                return children.Count switch
                {
                    0 => (null, allExact),
                    1 => (children[0], allExact),
                    _ => (SubsetExpression.And([.. children]), allExact),
                };
            }

            case LiveWhereOr or:
            {
                var checkpoint = parameters.Count;
                var children = new List<SubsetExpression>(or.Clauses.Count);
                var allExact = true;
                foreach (var clause in or.Clauses)
                {
                    var (expr, exact) = TranslateWhere(clause, parameters, enums);
                    if (expr is null)
                    {
                        // An unconditional branch inside OR makes the whole OR unconditional.
                        if (parameters.Count > checkpoint)
                        {
                            parameters.RemoveRange(checkpoint, parameters.Count - checkpoint);
                        }

                        return (null, false);
                    }

                    children.Add(expr);
                    allExact &= exact;
                }

                return children.Count switch
                {
                    0 => (null, false),
                    1 => (children[0], allExact),
                    _ => (SubsetExpression.Or([.. children]), allExact),
                };
            }

            default:
                return (null, false);
        }
    }

    private static (SubsetExpression? Expr, bool IsExact) TranslateString(LiveWhereString str, List<string> parameters)
    {
        var ignoreCase = str.Comparison is StringComparison.OrdinalIgnoreCase
            or StringComparison.InvariantCultureIgnoreCase
            or StringComparison.CurrentCultureIgnoreCase;

        var cultureSensitive = str.Comparison is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase);

        // Non-ASCII case folding and ICU culture-sensitive comparisons (soft hyphens, ligatures) can differ from Postgres
        // C/ICU collations. Broaden conservatively whenever non-printable-ASCII characters appear in those modes.
        if ((ignoreCase || cultureSensitive) && !IsPrintableAscii(str.Value))
        {
            return (null, false);
        }

        var col = SubsetExpression.Column(str.Column);
        if (str.Operator == LiveStringOperator.Equals)
        {
            var param = AddParam(parameters, str.Value);
            if (!ignoreCase)
            {
                return (SubsetExpression.Eq(col, param), true);
            }

            return (
                SubsetExpression.Eq(
                    SubsetExpression.Function("lower", col),
                    SubsetExpression.Function("lower", param)),
                true);
        }

        var escaped = EscapeLike(str.Value);
        var pattern = str.Operator switch
        {
            LiveStringOperator.StartsWith => escaped + "%",
            LiveStringOperator.Contains => "%" + escaped + "%",
            LiveStringOperator.EndsWith => "%" + escaped,
            _ => null,
        };

        if (pattern is null)
        {
            return (null, false);
        }

        var patParam = AddParam(parameters, pattern);
        return (SubsetExpression.Function(ignoreCase ? "ilike" : "like", col, patParam), true);
    }

    private static SubsetExpression AddParam(List<string> parameters, string value)
    {
        parameters.Add(value);
        return SubsetExpression.Param(parameters.Count);
    }

    private static bool IsPrintableAscii(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is < ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    private static string EscapeLike(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\\' or '%' or '_')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool TryFormatValue(string column, object value, ElectricEnumFormatter? enums, out string formatted, out bool isEnumName)
    {
        isEnumName = false;
        return value is Enum e && enums is not null && enums.TryFormat(column, e, out formatted, out isEnumName)
            || TryFormatScalar(value, out formatted);
    }

    private static bool TryFormatScalar(object value, out string formatted)
    {
        switch (value)
        {
            case string s:
                formatted = s;
                return true;
            case bool b:
                formatted = b ? "true" : "false";
                return true;
            case Guid g:
                formatted = g.ToString("D", CultureInfo.InvariantCulture);
                return true;
            case DateTimeOffset dto:
                formatted = dto.ToString("O", CultureInfo.InvariantCulture);
                return true;
            case DateTime dt:
                formatted = (dt.Kind == DateTimeKind.Unspecified ? dt : dt.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture);
                return true;
            case DateOnly d:
                formatted = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            case TimeOnly t:
                formatted = t.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
                return true;
            case TimeSpan ts:
                formatted = ts.ToString("c", CultureInfo.InvariantCulture);
                return true;
            case float f:
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    formatted = string.Empty;
                    return false;
                }

                formatted = f.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case double d:
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    formatted = string.Empty;
                    return false;
                }

                formatted = d.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case decimal dec:
                formatted = dec.ToString(CultureInfo.InvariantCulture);
                return true;
            case char ch:
                formatted = ch.ToString();
                return true;
            case Enum e:
                formatted = Convert.ToString(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) ?? e.ToString();
                return true;
            case IFormattable formattable when IsIntegralType(value.GetType()):
                formatted = formattable.ToString(null, CultureInfo.InvariantCulture);
                return true;
            default:
                formatted = string.Empty;
                return false;
        }
    }

    private static bool IsIntegralType(Type type) =>
        type == typeof(byte)
        || type == typeof(sbyte)
        || type == typeof(short)
        || type == typeof(ushort)
        || type == typeof(int)
        || type == typeof(uint)
        || type == typeof(long)
        || type == typeof(ulong)
        || type == typeof(nint)
        || type == typeof(nuint)
        || type == typeof(Int128)
        || type == typeof(UInt128);
}
