using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Postgrest;

/// <summary>
/// Writes a <see cref="LiveWhereNode"/> in PostgREST's logic syntax (<c>and=(a.eq."x",or(b.is.null,b.gt."3"))</c>). What
/// can't be said exactly is widened, never narrowed: the table filters the rows again in memory.
/// </summary>
internal static class PostgrestFilter
{
    /// <summary>Servers and the proxies in front of them refuse URLs from about 8000 characters. This leaves room for the rest of it.</summary>
    private const int MaxReadCharacters = 6000;

    /// <summary>A rendered condition. Null text means "every row".</summary>
    /// <param name="Text">The condition, not URL-encoded.</param>
    /// <param name="IsExact">Whether it matches exactly the rows the node matches, so the server may cut a page from them.</param>
    /// <param name="CanNegate">Whether <c>not</c> in front of it is still wide enough.</param>
    internal readonly record struct Rendered(string? Text, bool IsExact, bool CanNegate)
    {
        public static Rendered Everything { get; } = new(null, false, false);
    }

    public static bool IsAlwaysEmpty(LiveSubset subset) =>
        subset.Where is LiveWhereConstant { Value: false } or LiveWhereIn { Values.Count: 0 };

    public static Rendered Render(LiveWhereNode? where, JsonTypeInfo? rowContract)
    {
        return where is null ? new(null, true, false) : Node(where, rowContract);
    }

    /// <summary>
    /// Splits a condition whose URL would be too long at its lists of values, so that each part fits and together they
    /// match the same rows. A list inside an "or" or a "not" can't be split. If that alone is too long, the condition stays whole.
    /// </summary>
    public static IReadOnlyList<LiveWhereNode?> Split(LiveWhereNode? where, JsonTypeInfo? rowContract)
    {
        if (where is null || Fits(where, rowContract))
        {
            return [where];
        }

        IReadOnlyList<LiveWhereNode> clauses = where is LiveWhereAnd and ? and.Clauses : [where];
        LiveWhereNode[] shortest = [.. clauses.Select(static c => c is LiveWhereIn { Values.Count: > 1 } list ? list with { Values = [list.Values[0]] } : c)];
        if (!Fits(new LiveWhereAnd(shortest), rowContract))
        {
            return [where];
        }

        var parts = new List<LiveWhereNode?>();
        SplitInto(parts, [.. clauses], rowContract);
        return parts;
    }

    private static void SplitInto(List<LiveWhereNode?> parts, LiveWhereNode[] clauses, JsonTypeInfo? rowContract)
    {
        var where = new LiveWhereAnd(clauses);
        var longest = Fits(where, rowContract)
            ? -1
            : Enumerable.Range(0, clauses.Length)
                .Where(i => clauses[i] is LiveWhereIn { Values.Count: > 1 })
                .OrderByDescending(i => Node(clauses[i], rowContract).Text?.Length ?? 0)
                .FirstOrDefault(-1);
        if (longest < 0)
        {
            parts.Add(where);
            return;
        }

        var list = (LiveWhereIn)clauses[longest];
        var half = list.Values.Count / 2;
        foreach (var values in new object[][] { [.. list.Values.Take(half)], [.. list.Values.Skip(half)] })
        {
            LiveWhereNode[] part = [.. clauses];
            part[longest] = list with { Values = values };
            SplitInto(parts, part, rowContract);
        }
    }

    private static bool Fits(LiveWhereNode where, JsonTypeInfo? rowContract) =>
        Node(where, rowContract).Text is not { } text || Uri.EscapeDataString(text).Length <= MaxReadCharacters;

    /// <summary>The <c>order</c> parameter, with nulls where .NET sorts them and the key last so that pages don't overlap.</summary>
    public static string Order(IReadOnlyList<LiveOrderClause> clauses, IReadOnlyList<string> keyColumns)
    {
        var order = new StringBuilder();
        foreach (var clause in clauses)
        {
            var descending = clause.Direction == LiveSortDirection.Descending;
            order.Append(order.Length > 0 ? "," : string.Empty)
                .Append(Column(clause.Column))
                .Append(descending ? ".desc.nullslast" : ".asc.nullsfirst");
        }

        foreach (var column in keyColumns.Where(column => !clauses.Any(c => c.Column == column)))
        {
            order.Append(order.Length > 0 ? "," : string.Empty).Append(Column(column)).Append(".asc");
        }

        return order.ToString();
    }

    public static string Column(string name)
    {
        var plain = name.Length > 0 && !char.IsAsciiDigit(name[0]) && name is not ("and" or "or" or "not");
        foreach (var c in name)
        {
            plain &= char.IsAsciiLetterOrDigit(c) || c == '_';
        }

        return plain ? name : Quote(name);
    }

    public static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    public static string In(string column, IEnumerable<string> values) =>
        $"{Column(column)}.in.({string.Join(',', values.Select(Quote))})";

    /// <summary>The rows with these keys. A key has a value for each column.</summary>
    public static string Keys(IReadOnlyList<string> columns, IReadOnlyList<string[]> keys)
    {
        if (keys.Count == 1)
        {
            return string.Join(',', columns.Select((column, i) => $"{Column(column)}.eq.{Quote(keys[0][i])}"));
        }

        return columns.Count == 1
            ? In(columns[0], keys.Select(static key => key[0]))
            : $"or({string.Join(',', keys.Select(key => $"and({Keys(columns, [key])})"))})";
    }

    /// <summary>The rows after this key, in the order of the key's columns.</summary>
    public static string After(IReadOnlyList<string> columns, string[] key)
    {
        var parts = columns.Select((column, i) =>
        {
            var after = $"{Column(column)}.gt.{Quote(key[i])}";
            return i == 0 ? after : $"and({string.Join(',', columns.Take(i).Select((c, j) => $"{Column(c)}.eq.{Quote(key[j])}"))},{after})";
        }).ToList();
        return Join("or", parts);
    }

    private static Rendered Node(LiveWhereNode node, JsonTypeInfo? contract)
    {
        switch (node)
        {
            case LiveWhereConstant { Value: true }:
                return new(null, true, false);

            case LiveWhereIsNull isNull:
                return new($"{Column(isNull.Column)}.is.null", true, true);

            case LiveWhereComparison comparison:
                return Comparison(comparison, contract);

            case LiveWhereIn { Values.Count: > 0 } list:
                return List(list, contract);

            case LiveWhereString text:
                return Text(text);

            case LiveWhereNot { Operand: LiveWhereIsNull isNull }:
                return new($"{Column(isNull.Column)}.not.is.null", true, true);

            case LiveWhereNot not:
            {
                var inner = Node(not.Operand, contract);
                return inner is { Text: { } operand, IsExact: true, CanNegate: true }
                    ? new(Negate(operand), true, true)
                    : Rendered.Everything;
            }

            case LiveWhereAnd and:
            {
                var parts = new List<string>(and.Clauses.Count);
                bool exact = true, canNegate = true;
                foreach (var clause in and.Clauses)
                {
                    var part = Node(clause, contract);
                    exact &= part.IsExact;
                    canNegate &= part.CanNegate;
                    if (part.Text is { } text)
                    {
                        parts.Add(text);
                    }
                }

                return parts.Count == 0 ? new(null, exact, false) : new(Join("and", parts), exact, canNegate);
            }

            case LiveWhereOr or:
            {
                var parts = new List<string>(or.Clauses.Count);
                bool exact = true, canNegate = true;
                foreach (var clause in or.Clauses)
                {
                    if (clause is LiveWhereConstant { Value: false } or LiveWhereIn { Values.Count: 0 })
                    {
                        // Matches nothing. Its opposite is not "everything", though: an empty list leaves out nulls.
                        canNegate &= clause is LiveWhereConstant;
                        continue;
                    }

                    var part = Node(clause, contract);
                    if (part.Text is not { } text)
                    {
                        return Rendered.Everything;
                    }

                    exact &= part.IsExact;
                    canNegate &= part.CanNegate;
                    parts.Add(text);
                }

                return parts.Count == 0 ? Rendered.Everything : new(Join("or", parts), exact, canNegate);
            }

            default:
                return Rendered.Everything;
        }
    }

    private static string Join(string op, List<string> parts) => parts.Count == 1 ? parts[0] : $"{op}({string.Join(',', parts)})";

    private static string Negate(string condition)
    {
        // not goes in front of a group, but after the column of a single condition.
        if (condition.StartsWith("and(", StringComparison.Ordinal) || condition.StartsWith("or(", StringComparison.Ordinal))
        {
            return "not." + condition;
        }

        return $"not.and({condition})";
    }

    private static Rendered Comparison(LiveWhereComparison node, JsonTypeInfo? contract)
    {
        var column = Column(node.Column);
        if (!TryFormat(node.Column, node.Value, contract, out var value, out var isEnumName, out var isFloored))
        {
            return Rendered.Everything;
        }

        if (isEnumName && node.Operator is not (LiveComparisonOperator.Equal or LiveComparisonOperator.NotEqual))
        {
            // The database would compare the names, not the numbers behind them.
            return Rendered.Everything;
        }

        // A row's float can be rounded from what the column holds, so equality here could miss rows that are equal in .NET.
        var isRounded = node.Value is float or double or Half;
        switch (node.Operator)
        {
            case LiveComparisonOperator.Equal:
                return isRounded || isFloored ? Rendered.Everything : new($"{column}.eq.{Quote(value)}", true, true);

            case LiveComparisonOperator.NotEqual:
                if (isFloored)
                {
                    return Rendered.Everything;
                }

                var differs = $"{column}.neq.{Quote(value)}";
                return new(node.ColumnCanBeNull ? $"or({column}.is.null,{differs})" : differs, !isRounded, !isRounded);

            // Postgres keeps microseconds. Between two of them, "after 1.5" is "after 1" and "before 1.5" is "up to 1".
            case LiveComparisonOperator.GreaterThan:
                return Relational("gt");
            case LiveComparisonOperator.GreaterThanOrEqual:
                return Relational(isFloored ? "gt" : "gte");
            case LiveComparisonOperator.LessThan:
                return Relational(isFloored ? "lte" : "lt");
            case LiveComparisonOperator.LessThanOrEqual:
                return Relational("lte");
            default:
                return Rendered.Everything;
        }

        // Rounding can move a float across the limit, so ask for no less than "or equal".
        Rendered Relational(string op) => isRounded
            ? Rendered.Everything
            : new($"{column}.{op}.{Quote(value)}", true, true);
    }

    private static Rendered List(LiveWhereIn node, JsonTypeInfo? contract)
    {
        var values = new List<string>(node.Values.Count);
        foreach (var item in node.Values)
        {
            if (item is float or double or Half
                || !TryFormat(node.Column, item, contract, out var value, out _, out var isFloored)
                || isFloored)
            {
                return Rendered.Everything;
            }

            values.Add(value);
        }

        // Older PostgREST versions read in.("") as an empty list.
        return new(values.Count == 1 ? $"{Column(node.Column)}.eq.{Quote(values[0])}" : In(node.Column, values), true, true);
    }

    private static Rendered Text(LiveWhereString node)
    {
        var ignoreCase = node.Comparison is StringComparison.OrdinalIgnoreCase
            or StringComparison.InvariantCultureIgnoreCase
            or StringComparison.CurrentCultureIgnoreCase;
        var ordinal = node.Comparison is StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase;

        // Outside ASCII, case folding and culture rules differ between .NET and the database's collation.
        if (((ignoreCase || !ordinal) && !IsPrintableAscii(node.Value)) || !IsSendable(node.Value))
        {
            return Rendered.Everything;
        }

        if (node.Operator == LiveStringOperator.Equals && !ignoreCase)
        {
            return new($"{Column(node.Column)}.eq.{Quote(node.Value)}", true, ordinal);
        }

        var pattern = new StringBuilder(node.Value.Length + 2);
        var exact = true;
        foreach (var c in node.Value)
        {
            if (c == '*')
            {
                // PostgREST turns every * into % and has no escape for it. "Any one character" is the closest superset.
                pattern.Append('_');
                exact = false;
                continue;
            }

            if (c is '\\' or '%' or '_')
            {
                pattern.Append('\\');
            }

            pattern.Append(c);
        }

        if (node.Operator is LiveStringOperator.Contains or LiveStringOperator.EndsWith)
        {
            pattern.Insert(0, '%');
        }

        if (node.Operator is LiveStringOperator.Contains or LiveStringOperator.StartsWith)
        {
            pattern.Append('%');
        }

        // ilike can fold a few letters that .NET does not, which is fine for a match and wrong for its opposite.
        return new($"{Column(node.Column)}.{(ignoreCase ? "ilike" : "like")}.{Quote(pattern.ToString())}", exact, exact && ordinal && !ignoreCase);
    }

    private static bool TryFormat(string column, object value, JsonTypeInfo? contract, out string text, out bool isEnumName, out bool isFloored)
    {
        isEnumName = false;
        isFloored = false;
        text = string.Empty;
        switch (value)
        {
            case string s when IsSendable(s):
                text = s;
                return true;
            case char c when IsSendable(c.ToString()):
                text = c.ToString();
                return true;
            case bool b:
                text = b ? "true" : "false";
                return true;
            case Guid guid:
                text = guid.ToString("D");
                return true;
            case DateTimeOffset at:
                text = Floor(at.UtcDateTime, out isFloored).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
                return true;
            case DateTime { Kind: DateTimeKind.Unspecified } at:
                text = Floor(at, out isFloored).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
                return true;
            case DateTime at:
                text = Floor(at.ToUniversalTime(), out isFloored).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
                return true;
            case DateOnly date:
                text = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            case TimeOnly time:
                isFloored = time.Ticks % TimeSpan.TicksPerMicrosecond != 0;
                text = time.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
                return true;
            case Enum e:
                return TryFormatEnum(column, e, contract, out text, out isEnumName);
            case float or double or Half:
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                text = ((IFormattable)value).ToString("R", CultureInfo.InvariantCulture);
                return double.IsFinite(number);
            case byte or sbyte or short or ushort or int or uint or long or ulong or nint or nuint or Int128 or UInt128 or decimal:
                text = ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    private static DateTime Floor(DateTime value, out bool isFloored)
    {
        var rest = value.Ticks % TimeSpan.TicksPerMicrosecond;
        isFloored = rest != 0;
        return value.AddTicks(-rest);
    }

    /// <summary>The column holds what the row's JSON contract reads, so an enum is sent as that contract writes it.</summary>
    private static bool TryFormatEnum(string column, Enum value, JsonTypeInfo? contract, out string text, out bool isName)
    {
        text = string.Empty;
        isName = false;
        if (contract is null)
        {
            return false;
        }

        try
        {
            var options = contract.Options;
            foreach (var property in contract.Properties)
            {
                if (property.CustomConverter is { } converter && string.Equals(property.Name, column, StringComparison.Ordinal))
                {
                    options = new JsonSerializerOptions(options);
                    options.Converters.Insert(0, converter);
                    break;
                }
            }

            var json = JsonSerializer.SerializeToElement(value, options.GetTypeInfo(value.GetType()));
            isName = json.ValueKind == JsonValueKind.String;
            text = isName ? json.GetString()! : json.GetRawText();
            return isName || json.ValueKind == JsonValueKind.Number;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Postgres text has no NUL (PostgREST drops it), and half a surrogate pair can't be encoded.</summary>
    private static bool IsSendable(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\0')
            {
                return false;
            }

            if (char.IsSurrogate(value[i]) && (!char.IsHighSurrogate(value[i]) || i + 1 >= value.Length || !char.IsLowSurrogate(value[++i])))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPrintableAscii(string value)
    {
        foreach (var c in value)
        {
            if (c is < ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}
