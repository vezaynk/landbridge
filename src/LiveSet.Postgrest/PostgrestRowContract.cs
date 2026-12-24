using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Postgrest;

/// <summary>Reads and writes rows and keys with the app's JSON contract, whose property names are the column names.</summary>
internal sealed class PostgrestRowContract<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly JsonTypeInfo<TKey> _keyInfo;
    private readonly HashSet<string> _writable = new(StringComparer.Ordinal);
    private readonly List<string> _required = [];

    public PostgrestRowContract(JsonTypeInfo<TRow> rowInfo, string keyColumn, IReadOnlySet<string> readOnlyColumns)
    {
        RowInfo = rowInfo;
        KeyColumn = keyColumn;
        var options = rowInfo.Options;
        foreach (var property in rowInfo.Properties)
        {
            if (property.IsExtensionData)
            {
                continue;
            }

            if (string.Equals(property.Name, keyColumn, StringComparison.Ordinal) && property.CustomConverter is { } converter)
            {
                options = new JsonSerializerOptions(options);
                options.Converters.Insert(0, converter);
            }

            // A property that JSON can't set is computed in .NET: it is no column to read or write.
            if (property.Set is null && property.AssociatedParameter is null)
            {
                continue;
            }

            _required.Add(property.Name);
            if (property.Get is not null && !readOnlyColumns.Contains(property.Name))
            {
                _writable.Add(property.Name);
            }
        }

        try
        {
            _keyInfo = (JsonTypeInfo<TKey>)options.GetTypeInfo(typeof(TKey));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The JSON context of {typeof(TRow).Name} has no contract for its key type {typeof(TKey).Name}. Add [JsonSerializable(typeof({typeof(TKey).Name}))] to it.", ex);
        }
    }

    public JsonTypeInfo<TRow> RowInfo { get; }

    public string KeyColumn { get; }

    public TRow ReadRow(JsonElement json) =>
        json.Deserialize(RowInfo) ?? throw new JsonException($"The server returned null for a {typeof(TRow).Name}.");

    /// <summary>
    /// The row of a change event, or null when the event doesn't carry all of it: a large record is cut, an unchanged
    /// large value is left out, and some types are written differently than PostgREST writes them.
    /// </summary>
    public TRow? TryReadEventRow(JsonElement json, out bool isComplete)
    {
        isComplete = false;
        foreach (var name in _required)
        {
            if (!json.TryGetProperty(name, out _))
            {
                return default;
            }
        }

        try
        {
            var row = ReadRow(json);
            isComplete = true;
            return row;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return default;
        }
    }

    public bool TryReadKey(JsonElement json, out TKey key)
    {
        key = default!;
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(KeyColumn, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        try
        {
            key = value.Deserialize(_keyInfo)!;
            return key is not null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    /// <summary>The key as a filter value.</summary>
    public string FormatKey(TKey key) => Text(JsonSerializer.SerializeToElement(key, _keyInfo));

    /// <summary>The key a returned row holds, exactly as the server wrote it.</summary>
    public string KeyText(JsonElement row) => row.TryGetProperty(KeyColumn, out var key)
        ? Text(key)
        : throw new PostgrestException($"The server's rows have no '{KeyColumn}' column, which is the key of {typeof(TRow).Name}.");

    /// <summary>The columns of a new row.</summary>
    public Dictionary<string, JsonElement> InsertColumns(TRow row)
    {
        var columns = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in JsonSerializer.SerializeToElement(row, RowInfo).EnumerateObject())
        {
            if (_writable.Contains(property.Name))
            {
                columns[property.Name] = property.Value;
            }
        }

        return columns;
    }

    /// <summary>The columns an update changed. A value the contract no longer writes (an ignored null) was set to null.</summary>
    public Dictionary<string, JsonElement> ChangedColumns(TRow original, TRow modified)
    {
        var before = InsertColumns(original);
        var after = InsertColumns(modified);
        var changed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in after)
        {
            if (!before.TryGetValue(name, out var old) || !JsonElement.DeepEquals(old, value))
            {
                changed[name] = value;
            }
        }

        foreach (var name in before.Keys)
        {
            if (!after.ContainsKey(name))
            {
                changed[name] = JsonElement.Parse("null");
            }
        }

        return changed;
    }

    public static byte[] Write(IReadOnlyDictionary<string, JsonElement> columns)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObject(writer, columns);
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] Write(IEnumerable<IReadOnlyDictionary<string, JsonElement>> rows)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
            {
                WriteObject(writer, row);
            }

            writer.WriteEndArray();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteObject(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> columns)
    {
        writer.WriteStartObject();
        foreach (var (name, value) in columns)
        {
            writer.WritePropertyName(name);
            value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
}
