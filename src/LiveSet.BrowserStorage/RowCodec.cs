using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

namespace LiveSet.BrowserStorage;

/// <summary>Rows as JSON properties named by their key: how every browser store holds them.</summary>
internal sealed class RowCodec<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly Action<ILogger, string, string, string, Exception?> LogUnreadableRow = LoggerMessage.Define<string, string, string>(
        LogLevel.Warning, new EventId(2, "UnreadableRow"),
        "Skipping unreadable row \"{Name}\" in {Area}[\"{Key}\"]; it is kept in storage as-is.");

    private readonly JsonTypeInfo<TRow> _typeInfo;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<TKey, string> _formatKey;
    private readonly ILogger _logger;
    private readonly string _area;
    private readonly string _key;

    public RowCodec(JsonTypeInfo<TRow> typeInfo, Func<TRow, TKey> keySelector, Func<TKey, string>? formatKey, ILogger logger, string area, string key)
    {
        _typeInfo = typeInfo;
        _keySelector = keySelector;
        _formatKey = formatKey ?? DefaultFormatKey;
        _logger = logger;
        _area = area;
        _key = key;
    }

    public TKey KeyOf(TRow row) => _keySelector(row);

    public string Name(TKey key) => _formatKey(key);

    /// <summary>
    /// Reads the row stored under <paramref name="property"/>. Only a row stored under its own key's name counts: anything
    /// else (a missing or unbound key field, a row filed under another name) would be written back under a different name
    /// and could replace the row that really has that key. Unreadable rows are logged.
    /// </summary>
    public bool TryRead(JsonProperty property, out TRow row, out TKey key) => TryRead(property.Name, property.Value, out row, out key);

    /// <summary>Reads an IndexedDB record: the row's JSON text as written (a string, so numbers keep every digit).</summary>
    public bool TryReadRecord(JsonProperty property, out TRow row, out TKey key)
    {
        try
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("The record is not the row's JSON text.");
            }

            using var document = JsonDocument.Parse(property.Value.GetString()!);
            return TryRead(property.Name, document.RootElement, out row, out key);
        }
        catch (JsonException ex)
        {
            LogUnreadableRow(_logger, property.Name, _area, _key, ex);
            row = default!;
            key = default!;
            return false;
        }
    }

    /// <summary>The row's JSON text, as stored in an IndexedDB record.</summary>
    public string Text(TRow row) => JsonSerializer.Serialize(row, _typeInfo);

    private bool TryRead(string propertyName, JsonElement value, out TRow row, out TKey key)
    {
        var property = (Name: propertyName, Value: value);
        try
        {
            if (property.Value.Deserialize(_typeInfo) is { } read)
            {
                var readKey = _keySelector(read);
                var name = readKey is null ? null : _formatKey(readKey);
                if (string.Equals(name, property.Name, StringComparison.Ordinal))
                {
                    row = read;
                    key = readKey!;
                    return true;
                }

                LogUnreadableRow(_logger, property.Name, _area, _key, new JsonException(name is null
                    ? $"The row stored under '{property.Name}' has no key. It is kept as stored and not loaded."
                    : $"The row stored under '{property.Name}' has the key '{name}'. It is kept as stored and not loaded."));
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            LogUnreadableRow(_logger, property.Name, _area, _key, ex);
        }

        row = default!;
        key = default!;
        return false;
    }

    public void Write(Utf8JsonWriter writer, string name, TRow row)
    {
        writer.WritePropertyName(name);
        JsonSerializer.Serialize(writer, row, _typeInfo);
    }

    public static InvalidOperationException DuplicateName(string name) => new(
        $"Two {typeof(TRow).Name} keys are stored under the same name '{name}'. " +
        $"Give {typeof(TKey).Name} a unique, stable ToString(), or pass a key format to the storage connector.");

    private static string DefaultFormatKey(TKey key) => key switch
    {
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => key.ToString() ?? string.Empty,
    };
}
