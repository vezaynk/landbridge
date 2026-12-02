using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElectricSql.Internal;

/// <summary>Turns Electric's JSON into <see cref="ShapeMessage"/>s, parsing values by schema and applying the column mapper and transformer.</summary>
internal sealed class MessageParser
{
    private readonly IReadOnlyDictionary<string, PgValueParser> _parsers;
    private readonly IColumnMapper? _mapper;
    private readonly Func<JsonObject, JsonObject>? _transformer;

    public MessageParser(ShapeStreamOptions options)
    {
        if (options.Parsers is { Count: > 0 } custom)
        {
            var merged = new Dictionary<string, PgValueParser>(PgParsers.Defaults, StringComparer.Ordinal);
            foreach (var (type, parser) in custom)
            {
                merged[type] = parser;
            }

            _parsers = merged;
        }
        else
        {
            _parsers = PgParsers.Defaults;
        }

        _mapper = options.ColumnMapper;
        _transformer = options.Transformer;
    }

    /// <summary>Parses a JSON array of messages (a long-poll body or snapshot data).</summary>
    public List<ShapeMessage> ParseBatch(ReadOnlySpan<byte> utf8Json, IReadOnlyDictionary<string, ColumnInfo> schema, Uri url)
    {
        if (utf8Json.IsEmpty)
        {
            return [];
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(utf8Json);
        }
        catch (JsonException ex)
        {
            throw new ElectricParseException($"The response from the shape endpoint {url} is not JSON. A proxy may be returning an error page.", null, ex);
        }

        if (node is not JsonArray array)
        {
            throw new ElectricParseException(
                $"Expected a JSON array from the shape endpoint {url} but got {node?.GetValueKind().ToString() ?? "null"}. " +
                "A proxy or CDN may be returning an unexpected response.");
        }

        return ParseArray(array, schema);
    }

    public List<ShapeMessage> ParseArray(JsonArray array, IReadOnlyDictionary<string, ColumnInfo> schema)
    {
        var result = new List<ShapeMessage>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonObject obj && ParseMessage(obj, schema) is { } message)
            {
                result.Add(message);
            }
        }

        return result;
    }

    public ShapeMessage? ParseMessage(string json, IReadOnlyDictionary<string, ColumnInfo> schema)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ElectricParseException("An SSE event from the shape endpoint is not JSON.", null, ex);
        }

        return node is JsonObject obj ? ParseMessage(obj, schema) : null;
    }

    private ShapeMessage? ParseMessage(JsonObject obj, IReadOnlyDictionary<string, ColumnInfo> schema)
    {
        if (obj["headers"] is not JsonObject headers)
        {
            return null;
        }

        obj.Remove("headers");

        if (GetString(headers, "control") is { } control)
        {
            return new ControlMessage(control, headers);
        }

        if (GetString(headers, "event") is { } evt)
        {
            return new EventMessage(evt, headers);
        }

        var operation = GetString(headers, "operation") switch
        {
            "insert" => ChangeOperation.Insert,
            "update" => ChangeOperation.Update,
            "delete" => ChangeOperation.Delete,
            _ => (ChangeOperation?)null,
        };

        if (operation is null || GetString(obj, "key") is not { } key)
        {
            return null;
        }

        var value = obj["value"] as JsonObject;
        var oldValue = obj["old_value"] as JsonObject;
        return new ChangeMessage(
            key,
            operation.Value,
            value is null ? [] : ParseRow(value, schema),
            oldValue is null ? null : ParseRow(oldValue, schema),
            headers);
    }

    public JsonObject ParseRow(JsonObject raw, IReadOnlyDictionary<string, ColumnInfo> schema)
    {
        var row = new JsonObject();
        foreach (var (column, value) in raw)
        {
            var name = _mapper?.Decode(column) ?? column;
            row[name] = ParseValue(column, value, schema);
        }

        return _transformer is null ? row : _transformer(row);
    }

    private JsonNode? ParseValue(string column, JsonNode? value, IReadOnlyDictionary<string, ColumnInfo> schema)
    {
        if (!schema.TryGetValue(column, out var info))
        {
            return value?.DeepClone();
        }

        if (value is null)
        {
            return info.NotNull ? throw new ElectricParseException($"Column \"{column}\" does not allow NULL values.", column) : null;
        }

        if (value.GetValueKind() != JsonValueKind.String)
        {
            // Already typed (for example by a proxy); keep it.
            return value.DeepClone();
        }

        var text = value.GetValue<string>();
        var parser = _parsers.TryGetValue(info.Type, out var p) ? p : PgParsers.Text;

        if (info.Dimensions > 0)
        {
            return PgParsers.ParseArray(text, element => element is null ? null : parser(element, info));
        }

        return parser(text, info);
    }

    private static string? GetString(JsonObject obj, string name) =>
        obj[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
