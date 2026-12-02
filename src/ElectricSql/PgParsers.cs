using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElectricSql;

/// <summary>
/// Converts the text form of a Postgres value, as Electric sends it, into JSON that a
/// <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo{T}"/> can deserialize.
/// </summary>
/// <param name="value">The value as Electric sent it. Never <see langword="null"/>; NULL is handled before parsers run.</param>
/// <param name="column">The column's type information.</param>
public delegate JsonNode? PgValueParser(string value, ColumnInfo column);

/// <summary>
/// Built-in value parsers. The .NET counterpart of the TypeScript client's <c>defaultParser</c>,
/// extended so that rows deserialize into ordinary .NET types.
/// </summary>
public static class PgParsers
{
    /// <summary>Parses integers as JSON numbers. Used for <c>int2</c>, <c>int4</c>, <c>int8</c> and <c>oid</c>.</summary>
    public static PgValueParser Integral { get; } = (value, _) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : JsonValue.Create(value);

    /// <summary>
    /// Parses floats and <c>numeric</c> as JSON numbers, keeping the exact digits whatever their magnitude.
    /// <c>NaN</c> and infinities, which JSON cannot represent, stay strings.
    /// </summary>
    public static PgValueParser Number { get; } = (value, _) =>
        IsJsonNumber(value) ? JsonNode.Parse(value) : JsonValue.Create(value);

    /// <summary>
    /// Parses <c>bytea</c> into a Base64 JSON string, which deserializes into <see cref="byte"/>[] and
    /// <see cref="ReadOnlyMemory{T}"/> of bytes. Handles both Postgres output formats: hex (<c>\xdeadbeef</c>, the default)
    /// and escape (<c>abc\000\\</c>). Malformed values stay as sent.
    /// </summary>
    public static PgValueParser Bytea { get; } = (value, _) =>
        TryDecodeBytea(value, out var bytes) ? JsonValue.Create(Convert.ToBase64String(bytes)) : JsonValue.Create(value);

    private static bool TryDecodeBytea(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.StartsWith(@"\x", StringComparison.Ordinal))
        {
            try
            {
                bytes = Convert.FromHexString(value.AsSpan(2));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // Escape format: printable ASCII as is, "\\" for a backslash, "\ooo" (octal) for any other byte.
        var result = new List<byte>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c != '\\')
            {
                if (c > 0x7f)
                {
                    return false;
                }

                result.Add((byte)c);
                continue;
            }

            if (i + 1 < value.Length && value[i + 1] == '\\')
            {
                result.Add((byte)'\\');
                i++;
                continue;
            }

            if (i + 3 < value.Length && IsOctal(value[i + 1]) && IsOctal(value[i + 2]) && IsOctal(value[i + 3]))
            {
                result.Add((byte)(((value[i + 1] - '0') << 6) | ((value[i + 2] - '0') << 3) | (value[i + 3] - '0')));
                i += 3;
                continue;
            }

            return false;
        }

        bytes = [.. result];
        return true;

        static bool IsOctal(char c) => c is >= '0' and <= '7';
    }

    /// <summary>Parses <c>bool</c> (<c>t</c>/<c>true</c>, <c>f</c>/<c>false</c>).</summary>
    public static PgValueParser Boolean { get; } = (value, _) => value switch
    {
        "t" or "true" => JsonValue.Create(true),
        "f" or "false" => JsonValue.Create(false),
        _ => JsonValue.Create(value),
    };

    /// <summary>Parses <c>json</c> and <c>jsonb</c> into JSON.</summary>
    public static PgValueParser Json { get; } = (value, column) =>
    {
        try
        {
            return JsonNode.Parse(value);
        }
        catch (JsonException ex)
        {
            throw new ElectricParseException($"Invalid {column.Type} value.", null, ex);
        }
    };

    /// <summary>
    /// Parses <c>timestamptz</c> with <see cref="DateTimeOffset.TryParse(string, IFormatProvider, DateTimeStyles, out DateTimeOffset)"/>
    /// so it deserializes into <see cref="DateTimeOffset"/>. Values .NET cannot represent (<c>infinity</c>, BC dates, years past 9999)
    /// stay strings.
    /// </summary>
    public static PgValueParser TimestampWithTimeZone { get; } = (value, _) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? JsonValue.Create(parsed)
            : JsonValue.Create(value);

    /// <summary>
    /// Parses <c>timestamp</c> (without time zone) into an unspecified-kind <see cref="DateTime"/>.
    /// Values .NET cannot represent stay strings.
    /// </summary>
    public static PgValueParser Timestamp { get; } = (value, _) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? JsonValue.Create(parsed)
            : JsonValue.Create(value);

    /// <summary>Leaves the value as a JSON string.</summary>
    public static PgValueParser Text { get; } = (value, _) => JsonValue.Create(value);

    /// <summary>The parsers applied by default, keyed by Postgres type name.</summary>
    public static IReadOnlyDictionary<string, PgValueParser> Defaults { get; } = new Dictionary<string, PgValueParser>(StringComparer.Ordinal)
    {
        ["int2"] = Integral,
        ["int4"] = Integral,
        ["int8"] = Integral,
        ["oid"] = Integral,
        ["float4"] = Number,
        ["float8"] = Number,
        ["numeric"] = Number,
        ["bool"] = Boolean,
        ["bytea"] = Bytea,
        ["json"] = Json,
        ["jsonb"] = Json,
        ["timestamp"] = Timestamp,
        ["timestamptz"] = TimestampWithTimeZone,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static bool IsJsonNumber(string value)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(value));
        try
        {
            return reader.Read() && reader.TokenType == JsonTokenType.Number && !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a Postgres array literal such as <c>{1,NULL,"a \"b\""}</c> into a JSON array, converting each element with
    /// <paramref name="parseElement"/> (which receives <see langword="null"/> for NULL).
    /// </summary>
    internal static JsonNode ParseArray(string value, Func<string?, JsonNode?> parseElement)
    {
        try
        {
            return new PgArrayReader(value, parseElement).Read();
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException)
        {
            throw new ElectricParseException($"Invalid Postgres array literal: {value}", null, ex);
        }
    }

    /// <summary>
    /// Reads Postgres' array text format:
    /// <c>array = "{" [ item { "," item } ] "}"</c>, <c>item = array | quoted | NULL | bare</c>,
    /// where quoted strings escape <c>"</c> and <c>\</c> with a backslash.
    /// </summary>
    private sealed class PgArrayReader(string text, Func<string?, JsonNode?> parseElement)
    {
        private int _pos;

        public JsonArray Read()
        {
            // Arrays with non-default bounds are prefixed with their dimensions, e.g. "[0:2]={1,2,3}".
            if (text.StartsWith('['))
            {
                _pos = text.IndexOf('=', StringComparison.Ordinal) + 1;
            }

            var result = ReadArray();
            return _pos == text.Length ? result : throw new FormatException("Unexpected text after the array.");
        }

        private JsonArray ReadArray()
        {
            Expect('{');
            var items = new JsonArray();
            if (TryConsume('}'))
            {
                return items;
            }

            do
            {
                items.Add(text[_pos] == '{' ? ReadArray() : ReadElement());
            }
            while (TryConsume(','));

            Expect('}');
            return items;
        }

        private JsonNode? ReadElement()
        {
            if (TryConsume('"'))
            {
                var sb = new StringBuilder();
                while (text[_pos] != '"')
                {
                    if (text[_pos] == '\\')
                    {
                        _pos++;
                    }

                    sb.Append(text[_pos++]);
                }

                _pos++;
                return parseElement(sb.ToString());
            }

            var start = _pos;
            while (text[_pos] is not (',' or '}'))
            {
                _pos++;
            }

            var token = text[start.._pos];
            return parseElement(token == "NULL" ? null : token);
        }

        private bool TryConsume(char c)
        {
            if (_pos < text.Length && text[_pos] == c)
            {
                _pos++;
                return true;
            }

            return false;
        }

        private void Expect(char c)
        {
            if (!TryConsume(c))
            {
                throw new FormatException($"Expected '{c}' at position {_pos}.");
            }
        }
    }
}
