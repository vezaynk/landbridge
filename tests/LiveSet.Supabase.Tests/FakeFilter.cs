using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace LiveSet.Supabase.Tests;

/// <summary>
/// Parses and evaluates PostgREST's logic syntax the way PostgREST does (its QueryParams parser): quoting, backslashes,
/// not, in-lists, * as %, and SQL's three-valued logic. A filter the parser rejects fails the request, as it would there.
/// </summary>
internal sealed class FakeFilter
{
    private readonly string _text;
    private int _at;

    private FakeFilter(string text) => _text = text;

    /// <summary>Parses the value of an <c>and=</c> parameter, parentheses included.</summary>
    public static Func<JsonObject, bool> Parse(string group)
    {
        var parser = new FakeFilter("and" + group);
        var node = parser.Tree();
        if (parser._at != parser._text.Length)
        {
            throw new FormatException($"Unexpected '{parser._text[parser._at..]}' in {group}.");
        }

        return row => node(row) == true;
    }

    public static string[] Columns(string list)
    {
        var parser = new FakeFilter(list);
        var names = new List<string>();
        do
        {
            names.Add(parser.Field());
        }
        while (parser.Take(","));
        return parser._at == list.Length ? [.. names] : throw new FormatException(list);
    }

    public static Comparison<JsonObject> Order(string order)
    {
        var parser = new FakeFilter(order);
        var terms = new List<(string Column, bool Descending, bool NullsFirst)>();
        do
        {
            var column = parser.Field();
            var descending = parser.Take(".desc");
            if (!descending)
            {
                parser.Take(".asc");
            }

            var nullsFirst = parser.Take(".nullsfirst") || (!parser.Take(".nullslast") && descending);
            terms.Add((column, descending, nullsFirst));
        }
        while (parser.Take(","));
        if (parser._at != order.Length)
        {
            throw new FormatException(order);
        }

        return (a, b) =>
        {
            foreach (var (column, descending, nullsFirst) in terms)
            {
                var (x, y) = (Get(a, column), Get(b, column));
                if (x is null || y is null)
                {
                    if (x is null && y is null)
                    {
                        continue;
                    }

                    return x is null == nullsFirst ? -1 : 1;
                }

                var order = Compare(x, Text(y));
                if (order != 0)
                {
                    return descending ? -order : order;
                }
            }

            return 0;
        };
    }

    private Func<JsonObject, bool?> Tree()
    {
        var start = _at;
        var isNegated = Take("not.");
        foreach (var op in (string[])["and", "or"])
        {
            if (Take(op + "("))
            {
                var parts = new List<Func<JsonObject, bool?>>();
                do
                {
                    parts.Add(Tree());
                }
                while (Take(","));
                Expect(")");
                return row =>
                {
                    var results = parts.Select(p => p(row)).ToList();
                    bool? result = op == "and"
                        ? results.Contains(false) ? false : results.Contains(null) ? null : true
                        : results.Contains(true) ? true : results.Contains(null) ? null : false;
                    return isNegated ? !result : result;
                };
            }
        }

        _at = start;
        return Condition();
    }

    private Func<JsonObject, bool?> Condition()
    {
        var column = Field();
        Expect(".");
        var isNegated = Take("not.");
        var end = _text.IndexOf('.', _at);
        var op = _text[_at..end];
        _at = end + 1;
        Func<JsonObject, bool?> test;
        if (op == "in")
        {
            Expect("(");
            var values = new List<string>();
            do
            {
                values.Add(Value());
            }
            while (Take(","));
            Expect(")");

            // Parsed once: a long list is compared with every row.
            var texts = values.ToHashSet(StringComparer.Ordinal);
            var numbers = new Lazy<HashSet<decimal>>(() => [.. values.Select(v => decimal.Parse(v, CultureInfo.InvariantCulture))]);
            test = row => Get(row, column) switch
            {
                null => null,
                var value when value.GetValueKind() == System.Text.Json.JsonValueKind.Number =>
                    numbers.Value.Contains(decimal.Parse(value.ToJsonString(), CultureInfo.InvariantCulture)),
                var value => texts.Contains(Text(value)),
            };
        }
        else
        {
            var operand = Value();
            test = row =>
            {
                var value = Get(row, column);
                if (op == "is")
                {
                    return operand == "null" ? value is null : throw new FormatException(op);
                }

                if (value is null)
                {
                    return null;
                }

                return op switch
                {
                    "eq" => Compare(value, operand) == 0,
                    "neq" => Compare(value, operand) != 0,
                    "gt" => Compare(value, operand) > 0,
                    "gte" => Compare(value, operand) >= 0,
                    "lt" => Compare(value, operand) < 0,
                    "lte" => Compare(value, operand) <= 0,
                    "like" => Like(Text(value), operand.Replace('*', '%')),
                    "ilike" => Like(Text(value).ToLowerInvariant(), operand.Replace('*', '%').ToLowerInvariant()),
                    _ => throw new FormatException(op),
                };
            };
        }

        return row => isNegated ? !test(row) : test(row);
    }

    private string Field()
    {
        if (_at < _text.Length && _text[_at] == '"')
        {
            return Quoted();
        }

        var start = _at;
        while (_at < _text.Length && (char.IsLetterOrDigit(_text[_at]) || _text[_at] is '_' or '$' or ' ' or '-'))
        {
            _at++;
        }

        return _at > start ? _text[start.._at] : throw new FormatException($"No field name at {start} in {_text}.");
    }

    private string Value()
    {
        if (_text[_at] == '"')
        {
            var value = Quoted();
            return _at == _text.Length || _text[_at] is ',' or ')' ? value : throw new FormatException(_text);
        }

        var start = _at;
        while (_at < _text.Length && _text[_at] is not (',' or ')'))
        {
            _at++;
        }

        return _text[start.._at];
    }

    private string Quoted()
    {
        var value = new StringBuilder();
        _at++;
        while (_text[_at] != '"')
        {
            if (_text[_at] == '\\')
            {
                _at++;
            }

            value.Append(_text[_at++]);
        }

        _at++;
        return value.ToString();
    }

    private bool Take(string token)
    {
        if (string.CompareOrdinal(_text, _at, token, 0, token.Length) != 0)
        {
            return false;
        }

        _at += token.Length;
        return true;
    }

    private void Expect(string token)
    {
        if (!Take(token))
        {
            throw new FormatException($"Expected '{token}' at {_at} in {_text}.");
        }
    }

    private static JsonNode? Get(JsonObject row, string column) =>
        row.TryGetPropertyValue(column, out var value) ? value : throw new FormatException($"column {column} does not exist");

    private static string Text(JsonNode value) => value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();

    private static int Compare(JsonNode value, string operand) => value.GetValueKind() switch
    {
        System.Text.Json.JsonValueKind.Number => decimal.Parse(value.ToJsonString(), CultureInfo.InvariantCulture).CompareTo(decimal.Parse(operand, CultureInfo.InvariantCulture)),
        System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => value.GetValue<bool>().CompareTo(bool.Parse(operand)),
        _ => string.CompareOrdinal(Text(value), operand),
    };

    private static bool Like(string text, string pattern)
    {
        if (pattern.Length == 0)
        {
            return text.Length == 0;
        }

        switch (pattern[0])
        {
            case '%':
                return Enumerable.Range(0, text.Length + 1).Any(i => Like(text[i..], pattern[1..]));
            case '_':
                return text.Length > 0 && Like(text[1..], pattern[1..]);
            case '\\':
                return text.Length > 0 && text[0] == pattern[1] && Like(text[1..], pattern[2..]);
            default:
                return text.Length > 0 && text[0] == pattern[0] && Like(text[1..], pattern[1..]);
        }
    }
}
