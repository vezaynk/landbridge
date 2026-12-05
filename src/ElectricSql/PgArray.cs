using System.Globalization;
using System.Text;

namespace ElectricSql;

/// <summary>
/// Builds Postgres array literals for shape parameters, for <c>where</c> clauses such as <c>team_id = ANY($1)</c> with
/// <c>WhereParams = [PgArray.Literal(teamIds)]</c>. One parameter for a variable-length list keeps the <c>where</c> text
/// identical across users, so only the parameters differ.
/// </summary>
public static class PgArray
{
    /// <summary>
    /// Returns the array literal for <paramref name="values"/>, for example <c>{"a","b \"c\""}</c>. Every element is
    /// double-quoted, with <c>\</c> and <c>"</c> escaped, so values such as <c>NULL</c>, the empty string, whitespace,
    /// braces and commas keep their literal meaning. A <see langword="null"/> element becomes SQL <c>NULL</c>. An empty
    /// sequence gives <c>{}</c>.
    /// </summary>
    public static string Literal(IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sb = new StringBuilder("{");
        var first = true;
        foreach (var value in values)
        {
            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            if (value is null)
            {
                sb.Append("NULL");
                continue;
            }

            sb.Append('"');
            foreach (var c in value)
            {
                if (c is '\\' or '"')
                {
                    sb.Append('\\');
                }

                sb.Append(c);
            }

            sb.Append('"');
        }

        return sb.Append('}').ToString();
    }

    /// <summary>Formats each element with the invariant culture, then builds the literal as <see cref="Literal(IEnumerable{string?})"/> does.</summary>
    public static string Literal<T>(IEnumerable<T> values)
        where T : IFormattable
    {
        ArgumentNullException.ThrowIfNull(values);
        return Literal(values.Select(v => (string?)v.ToString(null, CultureInfo.InvariantCulture)));
    }
}
