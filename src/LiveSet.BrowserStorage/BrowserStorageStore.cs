using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage;

/// <summary>Which browser storage area a table uses.</summary>
public enum BrowserStorageKind
{
    /// <summary><c>window.localStorage</c>: kept across reloads and browser restarts, shared by the origin's tabs.</summary>
    Local,

    /// <summary><c>window.sessionStorage</c>: kept across reloads of one tab, cleared when the tab closes.</summary>
    Session,
}

/// <summary>
/// An <see cref="ILocalStore{TRow}"/> over <c>localStorage</c> or <c>sessionStorage</c>. All rows are stored under one
/// key as a JSON object of row key → row, read once when the table is first used and rewritten after each mutation.
/// Each save writes this scope's rows over the whole key, so it replaces anything another tab saved in between.
/// Row keys become property names through their invariant-culture string form, or the given key format; they must be
/// unique.
/// Rows are (de)serialized with the given <see cref="JsonTypeInfo{T}"/>, so it is trimming- and AOT-safe and needs no
/// JavaScript file.
/// </summary>
public sealed class BrowserStorageStore<TRow, TKey> : ILocalStore<TRow>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly Action<ILogger, string, string, string, Exception?> LogUnreadable = LoggerMessage.Define<string, string, string>(
        LogLevel.Warning, new EventId(1, "UnreadableStorage"),
        "LiveSet data in {Area}[\"{Key}\"] is unreadable; starting empty. The original was copied to the same area under \"{Aside}\".");

    private static readonly Action<ILogger, string, string, string, Exception?> LogUnreadableRow = LoggerMessage.Define<string, string, string>(
        LogLevel.Warning, new EventId(2, "UnreadableRow"),
        "Skipping unreadable row \"{Name}\" in {Area}[\"{Key}\"]; it is kept in storage as-is.");

    private static readonly Action<ILogger, string, string, string, string, Exception?> LogDuplicateRow = LoggerMessage.Define<string, string, string, string>(
        LogLevel.Warning, new EventId(3, "DuplicateRow"),
        "{Area}[\"{Key}\"] stores \"{Name}\" more than once; only the first is used. The original was copied to the same area under \"{Aside}\".");

    private readonly IJSRuntime _js;
    private readonly string _area;
    private readonly string _key;
    private readonly JsonTypeInfo<TRow> _typeInfo;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<TKey, string> _formatKey;
    private readonly ILogger _logger;
    private readonly Dictionary<string, string> _unreadableRows = new(StringComparer.Ordinal);

    /// <summary>Creates the store.</summary>
    public BrowserStorageStore(
        IJSRuntime js,
        BrowserStorageKind kind,
        string key,
        JsonTypeInfo<TRow> typeInfo,
        Func<TRow, TKey> keySelector,
        ILogger? logger = null,
        Func<TKey, string>? formatKey = null)
    {
        ArgumentNullException.ThrowIfNull(js);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(keySelector);
        _js = js;
        _area = kind switch
        {
            BrowserStorageKind.Local => "localStorage",
            BrowserStorageKind.Session => "sessionStorage",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        _key = key;
        _typeInfo = typeInfo;
        _keySelector = keySelector;
        _formatKey = formatKey ?? DefaultFormatKey;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Reads the stored rows. Missing data loads as empty. Nothing stored is thrown away:
    /// <list type="bullet">
    /// <item>A row that doesn't deserialize, or whose key doesn't format to the property name it is stored under (a
    /// missing or unbound key field, a row filed under another name), is skipped with a warning and kept as-is, and
    /// written back on every save unless a row with the same key has replaced it.</item>
    /// <item>A property name that appears more than once: only its first occurrence counts (loaded or kept as above).
    /// The original value is copied to <c>"{key}.unreadable"</c> first, so the later occurrences survive the next save.</item>
    /// <item>Data that isn't a JSON object of rows loads as empty with a warning, after being copied to
    /// <c>"{key}.unreadable"</c> in the same storage area, so the next save can't destroy it.</item>
    /// </list>
    /// </summary>
    public async ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken)
    {
        _unreadableRows.Clear();
        var json = await _js.InvokeAsync<string?>(_area + ".getItem", cancellationToken, _key).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            await SetAsideAsync(json, ex, cancellationToken).ConfigureAwait(false);
            return [];
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                await SetAsideAsync(json, new JsonException("Expected a JSON object of rows."), cancellationToken).ConfigureAwait(false);
                return [];
            }

            List<TRow> rows = [];
            HashSet<string> seen = new(StringComparer.Ordinal);
            var setAside = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    // A repeated name: the first occurrence owns it (it is what loads and what the save writes). The
                    // others can't be written back under that name, so the original goes aside once, before any save.
                    if (!setAside)
                    {
                        setAside = true;
                        var aside = _key + ".unreadable";
                        LogDuplicateRow(_logger, _area, _key, property.Name, aside, null);
                        await _js.InvokeVoidAsync(_area + ".setItem", cancellationToken, aside, json).ConfigureAwait(false);
                    }

                    continue;
                }

                try
                {
                    if (property.Value.Deserialize(_typeInfo) is { } row)
                    {
                        // Only a row stored under its own key's name is loaded. Anything else (a missing or unbound key
                        // field, a row filed under another name) would be saved back under a different name, and could
                        // replace the row that really has that key.
                        var key = _keySelector(row);
                        var name = key is null ? null : _formatKey(key);
                        if (string.Equals(name, property.Name, StringComparison.Ordinal))
                        {
                            rows.Add(row);
                            continue;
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

                _unreadableRows[property.Name] = property.Value.GetRawText();
            }

            return rows;
        }
    }

    /// <summary>
    /// Writes every row, plus any unreadable rows kept from the load. A failure (for example, the storage quota is
    /// full, or two keys format to the same property name) rolls the mutation back.
    /// </summary>
    public async ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        HashSet<string> names = new(StringComparer.Ordinal);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var row in rows)
            {
                var key = _keySelector(row);
                var name = _formatKey(key);
                if (!names.Add(name))
                {
                    throw new InvalidOperationException(
                        $"Two {typeof(TRow).Name} keys are stored under the same name '{name}'. " +
                        $"Give {typeof(TKey).Name} a unique, stable ToString(), or pass a key format to LocalStorage/SessionStorage.");
                }

                writer.WritePropertyName(name);
                JsonSerializer.Serialize(writer, row, _typeInfo);
            }

            foreach (var (name, raw) in _unreadableRows)
            {
                if (names.Add(name))
                {
                    writer.WritePropertyName(name);
                    writer.WriteRawValue(raw, skipInputValidation: true);
                }
            }

            writer.WriteEndObject();
        }

        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        await _js.InvokeVoidAsync(_area + ".setItem", cancellationToken, _key, json).ConfigureAwait(false);
    }

    private async ValueTask SetAsideAsync(string json, Exception error, CancellationToken cancellationToken)
    {
        var aside = _key + ".unreadable";
        LogUnreadable(_logger, _area, _key, aside, error);
        await _js.InvokeVoidAsync(_area + ".setItem", cancellationToken, aside, json).ConfigureAwait(false);
    }

    private static string DefaultFormatKey(TKey key) => key switch
    {
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => key.ToString() ?? string.Empty,
    };
}
