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
/// Rows are (de)serialized with the given <see cref="JsonTypeInfo{T}"/>, so it is trimming- and AOT-safe and needs no
/// JavaScript file.
/// </summary>
public sealed class BrowserStorageStore<TRow, TKey> : ILocalStore<TRow>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly Action<ILogger, string, string, Exception?> LogUnreadable = LoggerMessage.Define<string, string>(
        LogLevel.Warning, new EventId(1, "UnreadableStorage"), "Ignoring unreadable LiveSet data in {Area}[\"{Key}\"].");

    private readonly IJSRuntime _js;
    private readonly string _area;
    private readonly string _key;
    private readonly JsonTypeInfo<TRow> _typeInfo;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly ILogger _logger;

    /// <summary>Creates the store.</summary>
    public BrowserStorageStore(
        IJSRuntime js,
        BrowserStorageKind kind,
        string key,
        JsonTypeInfo<TRow> typeInfo,
        Func<TRow, TKey> keySelector,
        ILogger? logger = null)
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
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Reads the stored rows. Missing data loads as empty. Data that isn't a JSON object of rows also loads as empty
    /// (with a warning); it is overwritten by the next mutation.
    /// </summary>
    public async ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken)
    {
        var json = await _js.InvokeAsync<string?>(_area + ".getItem", cancellationToken, _key).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Expected a JSON object of rows.");
            }

            List<TRow> rows = [];
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.Deserialize(_typeInfo) is { } row)
                {
                    rows.Add(row);
                }
            }

            return rows;
        }
        catch (JsonException ex)
        {
            LogUnreadable(_logger, _area, _key, ex);
            return [];
        }
    }

    /// <summary>Writes every row. A failure (for example, the storage quota is full) rolls the mutation back.</summary>
    public async ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var row in rows)
            {
                writer.WritePropertyName(Convert.ToString(_keySelector(row), CultureInfo.InvariantCulture) ?? string.Empty);
                JsonSerializer.Serialize(writer, row, _typeInfo);
            }

            writer.WriteEndObject();
        }

        var json = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        await _js.InvokeVoidAsync(_area + ".setItem", cancellationToken, _key, json).ConfigureAwait(false);
    }
}
