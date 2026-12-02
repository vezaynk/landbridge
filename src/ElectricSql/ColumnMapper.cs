using System.Text;

namespace ElectricSql;

/// <summary>Renames columns between database names and application names.</summary>
public interface IColumnMapper
{
    /// <summary>Database column name → application name. Applied to rows received.</summary>
    string Decode(string databaseColumn);

    /// <summary>Application name → database column name. Applied to <c>columns</c> and <c>WHERE</c> clauses sent.</summary>
    string Encode(string applicationColumn);
}

/// <summary>Built-in <see cref="IColumnMapper"/> implementations and helpers.</summary>
public static class ColumnMapper
{
    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "NULLS", "FIRST", "LAST", "TRUE", "FALSE",
        "LIKE", "ILIKE", "BETWEEN", "ASC", "DESC", "LIMIT", "OFFSET", "ORDER", "BY", "GROUP", "HAVING", "DISTINCT",
        "AS", "ON", "JOIN", "LEFT", "RIGHT", "INNER", "OUTER", "CROSS", "CASE", "WHEN", "THEN", "ELSE", "END", "CAST",
        "LOWER", "UPPER", "COALESCE", "NULLIF",
    };

    /// <summary>Maps <c>snake_case</c> columns to <c>camelCase</c> names and back.</summary>
    public static IColumnMapper SnakeCamel { get; } = new DelegateMapper(SnakeToCamel, CamelToSnake);

    /// <summary>
    /// Maps exactly the given database columns to camelCase, and back. The TypeScript <c>snakeCamelMapper(schema)</c>:
    /// unlike <see cref="SnakeCamel"/>, names that don't round-trip (such as <c>html_parser</c>) still encode correctly.
    /// </summary>
    public static IColumnMapper SnakeCamelFor(IEnumerable<string> databaseColumns)
    {
        ArgumentNullException.ThrowIfNull(databaseColumns);
        return FromMapping(databaseColumns.Distinct(StringComparer.Ordinal).ToDictionary(c => c, SnakeToCamel, StringComparer.Ordinal));
    }

    /// <summary>Maps the listed database columns to application names. Unlisted names pass through.</summary>
    /// <param name="databaseToApplication">Database column name → application name.</param>
    public static IColumnMapper FromMapping(IReadOnlyDictionary<string, string> databaseToApplication)
    {
        ArgumentNullException.ThrowIfNull(databaseToApplication);
        var decode = new Dictionary<string, string>(databaseToApplication, StringComparer.Ordinal);
        var encode = decode.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);
        return new DelegateMapper(
            db => decode.TryGetValue(db, out var app) ? app : db,
            app => encode.TryGetValue(app, out var db) ? db : app);
    }

    /// <summary>Converts <c>snake_case</c> to <c>camelCase</c>, keeping leading and trailing underscores.</summary>
    public static string SnakeToCamel(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var start = 0;
        while (start < value.Length && value[start] == '_')
        {
            start++;
        }

        var end = value.Length;
        while (end > start && value[end - 1] == '_')
        {
            end--;
        }

        var sb = new StringBuilder(value.Length);
        sb.Append(value, 0, start);
        var core = value[start..end].ToLowerInvariant();
        for (var i = 0; i < core.Length; i++)
        {
            if (core[i] == '_')
            {
                var run = i;
                while (run < core.Length && core[run] == '_')
                {
                    run++;
                }

                if (run < core.Length && core[run] is >= 'a' and <= 'z')
                {
                    sb.Append('_', run - i - 1).Append(char.ToUpperInvariant(core[run]));
                    i = run;
                    continue;
                }

                sb.Append(core, i, run - i);
                i = run - 1;
                continue;
            }

            sb.Append(core[i]);
        }

        sb.Append(value, end, value.Length - end);
        return sb.ToString();
    }

    /// <summary>Converts <c>camelCase</c> or <c>PascalCase</c> to <c>snake_case</c>.</summary>
    public static string CamelToSnake(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var sb = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsUpper(c) && i > 0)
            {
                var prev = value[i - 1];
                var nextIsLower = i + 1 < value.Length && char.IsLower(value[i + 1]);
                if (prev is (>= 'a' and <= 'z') or '_' || (char.IsUpper(prev) && nextIsLower))
                {
                    sb.Append('_');
                }
            }

            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Encodes the column names in a SQL expression. Leaves alone keywords, string literals (including <c>E'...'</c>
    /// escape strings), quoted identifiers, <c>$n</c> placeholders, type names after <c>::</c> and function names.
    /// </summary>
    public static string EncodeWhereClause(string whereClause, IColumnMapper? mapper)
    {
        ArgumentNullException.ThrowIfNull(whereClause);
        if (mapper is null || whereClause.Length == 0)
        {
            return whereClause;
        }

        var sb = new StringBuilder(whereClause.Length);
        var i = 0;
        while (i < whereClause.Length)
        {
            var c = whereClause[i];
            var escapeString = c is 'E' or 'e'
                && i + 1 < whereClause.Length && whereClause[i + 1] == '\''
                && (i == 0 || !IsIdentifierPart(whereClause[i - 1]));
            if (escapeString)
            {
                sb.Append(c);
                i++;
                c = '\'';
            }

            if (c is '\'' or '"')
            {
                var start = i++;
                while (i < whereClause.Length)
                {
                    if (escapeString && whereClause[i] == '\\')
                    {
                        i = Math.Min(i + 2, whereClause.Length); // a trailing backslash ends the (malformed) literal
                        continue;
                    }

                    if (whereClause[i] == c)
                    {
                        if (i + 1 < whereClause.Length && whereClause[i + 1] == c)
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                sb.Append(whereClause, start, i - start);
                continue;
            }

            if (IsIdentifierStart(c) && (i == 0 || !IsIdentifierPart(whereClause[i - 1]) && whereClause[i - 1] != '$'))
            {
                var start = i;
                while (i < whereClause.Length && IsIdentifierPart(whereClause[i]))
                {
                    i++;
                }

                var word = whereClause[start..i];
                var keep = SqlKeywords.Contains(word) || IsAfterCast(whereClause, start) || IsFunctionName(whereClause, i)
                    || PreviousWordIs(whereClause, start, "AS");
                sb.Append(keep ? word : mapper.Encode(word));
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static bool IsAfterCast(string sql, int start)
    {
        var j = start - 1;
        while (j >= 0 && char.IsWhiteSpace(sql[j]))
        {
            j--;
        }

        return j >= 1 && sql[j] == ':' && sql[j - 1] == ':';
    }

    /// <summary>True when the identifier at <paramref name="start"/> follows <paramref name="keyword"/>, as the type in <c>CAST(x AS type)</c>.</summary>
    private static bool PreviousWordIs(string sql, int start, string keyword)
    {
        var end = start - 1;
        while (end >= 0 && char.IsWhiteSpace(sql[end]))
        {
            end--;
        }

        var begin = end;
        while (begin >= 0 && IsIdentifierPart(sql[begin]))
        {
            begin--;
        }

        return end > begin && end < start - 1 && sql.AsSpan(begin + 1, end - begin).Equals(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFunctionName(string sql, int end)
    {
        var j = end;
        while (j < sql.Length && char.IsWhiteSpace(sql[j]))
        {
            j++;
        }

        return j < sql.Length && sql[j] == '(';
    }

    internal static string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static bool IsIdentifierStart(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_';

    private static bool IsIdentifierPart(char c) => IsIdentifierStart(c) || c is >= '0' and <= '9';

    private sealed class DelegateMapper(Func<string, string> decode, Func<string, string> encode) : IColumnMapper
    {
        public string Decode(string databaseColumn) => decode(databaseColumn);

        public string Encode(string applicationColumn) => encode(applicationColumn);
    }
}
