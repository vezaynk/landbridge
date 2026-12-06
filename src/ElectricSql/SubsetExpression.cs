using System.Text.Json.Nodes;

namespace ElectricSql;

/// <summary>
/// A structured <c>WHERE</c> expression for subset snapshots. The TypeScript <c>SerializedExpression</c>.
/// Unlike a SQL string, column references are renamed by the column mapper reliably.
/// </summary>
public abstract record SubsetExpression
{
    private protected SubsetExpression()
    {
    }

    /// <summary>A column reference.</summary>
    public static SubsetExpression Column(string name) => new ColumnRef(name);

    /// <summary>A <c>$n</c> placeholder bound from <see cref="SubsetParams.Params"/> (1-based).</summary>
    public static SubsetExpression Param(int index) => new ParamRef(index);

    /// <summary>A function or operator: <c>eq</c>, <c>gt</c>, <c>gte</c>, <c>lt</c>, <c>lte</c>, <c>and</c>, <c>or</c>, <c>not</c>,
    /// <c>in</c>, <c>like</c>, <c>ilike</c>, <c>isNull</c>, <c>upper</c>, <c>lower</c>, <c>length</c>, <c>concat</c>, <c>coalesce</c>.</summary>
    public static SubsetExpression Function(string name, params ReadOnlySpan<SubsetExpression> args) => new FunctionCall(name, [.. args]);

    /// <summary><c>left = right</c>.</summary>
    public static SubsetExpression Eq(SubsetExpression left, SubsetExpression right) => Function("eq", left, right);

    /// <summary>All of <paramref name="args"/>.</summary>
    public static SubsetExpression And(params ReadOnlySpan<SubsetExpression> args) => Function("and", args);

    /// <summary>Any of <paramref name="args"/>.</summary>
    public static SubsetExpression Or(params ReadOnlySpan<SubsetExpression> args) => Function("or", args);

    /// <summary>Compiles to SQL, encoding column names with <paramref name="mapper"/>. The TypeScript <c>compileExpression</c>.</summary>
    public abstract string ToSql(IColumnMapper? mapper = null);

    internal abstract JsonObject ToJson();

    /// <summary>A column reference.</summary>
    /// <param name="Name">The application-side column name.</param>
    public sealed record ColumnRef(string Name) : SubsetExpression
    {
        /// <inheritdoc />
        public override string ToSql(IColumnMapper? mapper = null) => ColumnMapper.QuoteIdentifier(mapper?.Encode(Name) ?? Name);

        internal override JsonObject ToJson() => new() { ["type"] = "ref", ["column"] = Name };
    }

    /// <summary>A <c>$n</c> placeholder.</summary>
    /// <param name="Index">The 1-based parameter index.</param>
    public sealed record ParamRef(int Index) : SubsetExpression
    {
        /// <inheritdoc />
        public override string ToSql(IColumnMapper? mapper = null) => "$" + Index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        internal override JsonObject ToJson() => new() { ["type"] = "val", ["paramIndex"] = Index };
    }

    /// <summary>A function or operator applied to arguments.</summary>
    /// <param name="Name">The function name.</param>
    /// <param name="Args">The arguments.</param>
    public sealed record FunctionCall(string Name, IReadOnlyList<SubsetExpression> Args) : SubsetExpression
    {
        /// <inheritdoc />
        public override string ToSql(IColumnMapper? mapper = null)
        {
            var a = Args.Select(arg => arg.ToSql(mapper)).ToArray();
            return Name switch
            {
                "eq" => $"{a[0]} = {a[1]}",
                "gt" => $"{a[0]} > {a[1]}",
                "gte" => $"{a[0]} >= {a[1]}",
                "lt" => $"{a[0]} < {a[1]}",
                "lte" => $"{a[0]} <= {a[1]}",
                "and" => string.Join(" AND ", a.Select(x => $"({x})")),
                "or" => string.Join(" OR ", a.Select(x => $"({x})")),
                "not" => $"NOT ({a[0]})",
                "in" => $"{a[0]} = ANY({a[1]})",
                "like" => $"{a[0]} LIKE {a[1]}",
                "ilike" => $"{a[0]} ILIKE {a[1]}",
                "isNull" or "isUndefined" => $"{a[0]} IS NULL",
                "upper" => $"UPPER({a[0]})",
                "lower" => $"LOWER({a[0]})",
                "length" => $"LENGTH({a[0]})",
                "concat" => $"CONCAT({string.Join(", ", a)})",
                "coalesce" => $"COALESCE({string.Join(", ", a)})",
                _ => throw new NotSupportedException($"Unknown function: {Name}"),
            };
        }

        internal override JsonObject ToJson() => new()
        {
            ["type"] = "func",
            ["name"] = Name,
            ["args"] = new JsonArray([.. Args.Select(arg => (JsonNode)arg.ToJson())]),
        };
    }
}

/// <summary>Sort direction for <see cref="SubsetOrderBy"/>.</summary>
public enum SortDirection
{
    /// <summary>Ascending.</summary>
    Ascending,

    /// <summary>Descending.</summary>
    Descending,
}

/// <summary>Where NULLs sort for <see cref="SubsetOrderBy"/>.</summary>
public enum NullsOrder
{
    /// <summary>NULLs first.</summary>
    First,

    /// <summary>NULLs last.</summary>
    Last,
}

/// <summary>One structured <c>ORDER BY</c> clause. The TypeScript <c>SerializedOrderByClause</c>.</summary>
/// <param name="Column">The application-side column name.</param>
/// <param name="Direction">The sort direction.</param>
/// <param name="Nulls">Where NULLs sort; the database default when <see langword="null"/>.</param>
public sealed record SubsetOrderBy(string Column, SortDirection Direction = SortDirection.Ascending, NullsOrder? Nulls = null)
{
    /// <summary>Compiles clauses to SQL. The TypeScript <c>compileOrderBy</c>.</summary>
    public static string ToSql(IEnumerable<SubsetOrderBy> clauses, IColumnMapper? mapper = null)
    {
        ArgumentNullException.ThrowIfNull(clauses);
        return string.Join(", ", clauses.Select(c =>
        {
            var sql = ColumnMapper.QuoteIdentifier(mapper?.Encode(c.Column) ?? c.Column);
            if (c.Direction == SortDirection.Descending)
            {
                sql += " DESC";
            }

            return c.Nulls switch
            {
                NullsOrder.First => sql + " NULLS FIRST",
                NullsOrder.Last => sql + " NULLS LAST",
                _ => sql,
            };
        }));
    }

    internal static JsonArray ToJson(IEnumerable<SubsetOrderBy> clauses) => new([.. clauses.Select(c =>
    {
        var obj = new JsonObject { ["column"] = c.Column };
        if (c.Direction == SortDirection.Descending)
        {
            obj["direction"] = "desc";
        }

        if (c.Nulls is { } nulls)
        {
            obj["nulls"] = nulls == NullsOrder.First ? "first" : "last";
        }

        return (JsonNode)obj;
    })]);
}
