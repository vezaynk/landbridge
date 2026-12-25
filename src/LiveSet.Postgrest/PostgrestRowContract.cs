using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Postgrest;

/// <summary>Reads and writes rows and keys with the app's JSON contract, whose property names are the column names.</summary>
internal sealed class PostgrestRowContract<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly JsonTypeInfo[] _keyInfos;
    private readonly Func<object[], TKey>? _createKey;
    private readonly HashSet<string> _writable = new(StringComparer.Ordinal);
    private readonly List<string> _required = [];

    public PostgrestRowContract(
        JsonTypeInfo<TRow> rowInfo, IReadOnlyList<string> keyColumns, Func<object[], TKey>? createKey, IReadOnlySet<string> readOnlyColumns)
    {
        RowInfo = rowInfo;
        KeyColumns = keyColumns;
        _createKey = createKey;
        _keyInfos = new JsonTypeInfo[keyColumns.Count];
        foreach (var property in rowInfo.Properties)
        {
            if (property.IsExtensionData)
            {
                continue;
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

        for (var i = 0; i < _keyInfos.Length; i++)
        {
            var property = rowInfo.Properties.FirstOrDefault(p => string.Equals(p.Name, keyColumns[i], StringComparison.Ordinal));
            var type = keyColumns.Count == 1 ? typeof(TKey) : property?.PropertyType
                ?? throw new InvalidOperationException($"The JSON contract of {typeof(TRow).Name} has no '{keyColumns[i]}', which is part of its key.");
            var options = rowInfo.Options;
            if (property?.CustomConverter is { } converter)
            {
                options = new JsonSerializerOptions(options);
                options.Converters.Insert(0, converter);
            }

            try
            {
                _keyInfos[i] = options.GetTypeInfo(type);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"The JSON context of {typeof(TRow).Name} has no contract for its key type {type.Name}. Add [JsonSerializable(typeof({type.Name}))] to it.", ex);
            }
        }
    }

    public JsonTypeInfo<TRow> RowInfo { get; }

    /// <summary>The columns of the key, in its order.</summary>
    public IReadOnlyList<string> KeyColumns { get; }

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
        if (json.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var parts = new object[KeyColumns.Count];
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                if (!json.TryGetProperty(KeyColumns[i], out var value) || value.Deserialize(_keyInfos[i]) is not { } part)
                {
                    return false;
                }

                parts[i] = part;
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return false;
        }

        key = _createKey is null ? (TKey)parts[0] : _createKey(parts);
        return true;
    }

    /// <summary>The key's parts as filter values.</summary>
    public string[] FormatKey(TKey key) =>
        [.. _keyInfos.Select((info, i) => Text(JsonSerializer.SerializeToElement(_createKey is null ? key : ((ITuple)key)[i], info)))];

    /// <summary>The key a returned row holds, exactly as the server wrote it.</summary>
    public string[] KeyText(JsonElement row) =>
    [
        .. KeyColumns.Select(column => row.TryGetProperty(column, out var part)
            ? Text(part)
            : throw new PostgrestException($"The server's rows have no '{column}' column, which is in the key of {typeof(TRow).Name}.")),
    ];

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

    /// <summary>Whether a new row is sent with its key. Not when the database makes the key up.</summary>
    public bool WritesKey => KeyColumns.All(_writable.Contains);

    /// <summary>
    /// The columns of an upserted row. One the contract doesn't write (an ignored null) but <paramref name="original"/> has a
    /// value for was set to null.
    /// </summary>
    public Dictionary<string, JsonElement> UpsertColumns(TRow row, TRow? original)
    {
        var columns = InsertColumns(row);
        if (original is not null)
        {
            foreach (var name in InsertColumns(original).Keys)
            {
                columns.TryAdd(name, JsonElement.Parse("null"));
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
