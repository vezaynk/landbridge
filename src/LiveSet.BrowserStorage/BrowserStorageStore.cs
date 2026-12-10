using System.Buffers;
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
/// For <c>localStorage</c>, another tab's writes are picked up through the <c>storage</c> event and applied as synced
/// rows. Two tabs saving at nearly the same moment still race: the later save replaces the earlier one, and both tabs
/// then show it.
/// Row keys become property names through their invariant-culture string form, or the given key format; they must be
/// unique.
/// Rows are (de)serialized with the given <see cref="JsonTypeInfo{T}"/>, so it is trimming- and AOT-safe and needs no
/// JavaScript file.
/// </summary>
public sealed class BrowserStorageStore<TRow, TKey> : IWatchableLocalStore<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly Action<ILogger, string, string, string, Exception?> LogUnreadable = LoggerMessage.Define<string, string, string>(
        LogLevel.Warning, new EventId(1, "UnreadableStorage"),
        "LiveSet data in {Area}[\"{Key}\"] is unreadable; starting empty. The original was copied to the same area under \"{Aside}\".");

    private static readonly Action<ILogger, string, string, string, string, Exception?> LogDuplicateRow = LoggerMessage.Define<string, string, string, string>(
        LogLevel.Warning, new EventId(3, "DuplicateRow"),
        "{Area}[\"{Key}\"] stores \"{Name}\" more than once; only the first is used. The original was copied to the same area under \"{Aside}\".");

    private readonly IJSRuntime _js;
    private readonly string _area;
    private readonly string _key;
    private readonly BrowserStorageKind _kind;
    private readonly RowCodec<TRow, TKey> _codec;
    private readonly ILogger _logger;
    // Rows kept as stored because they don't read, written back on save. Replaced only by a load that succeeded.
    private Dictionary<string, string> _unreadableRows = new(StringComparer.Ordinal);
    private StorageWatch? _watch;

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
        _kind = kind;
        _key = key;
        _logger = logger ?? NullLogger.Instance;
        _codec = new RowCodec<TRow, TKey>(typeInfo, keySelector, formatKey, _logger, _area, key);
    }

    /// <summary>
    /// For <c>localStorage</c>, reports other tabs' writes to <paramref name="changed"/> (their <c>storage</c> events);
    /// the whole key is read again. <c>sessionStorage</c> belongs to one tab, so there is nothing to watch.
    /// </summary>
    public IDisposable Watch(Func<LocalStoreChangeReader<TRow, TKey>, Task> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (_kind != BrowserStorageKind.Local)
        {
            return NoWatch.Instance;
        }

        var watch = StorageWatch.Start(_js, "watchStorage", _key, $"{_area}[\"{_key}\"]", _ => changed(async cancellationToken =>
            new LocalStoreChanges<TRow, TKey>(await LoadAsync(cancellationToken).ConfigureAwait(false), isComplete: true)), _logger);
        _watch = watch;
        return watch;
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
        // Read only once other tabs' writes are heard: one landing in between would otherwise be missed.
        if (_watch is { } watch)
        {
            await watch.Listening.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var json = await _js.InvokeAsync<string?>(_area + ".getItem", cancellationToken, _key).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            _unreadableRows = new(StringComparer.Ordinal);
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
            _unreadableRows = new(StringComparer.Ordinal);
            return [];
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                await SetAsideAsync(json, new JsonException("Expected a JSON object of rows."), cancellationToken).ConfigureAwait(false);
                _unreadableRows = new(StringComparer.Ordinal);
                return [];
            }

            List<TRow> rows = [];
            Dictionary<string, string> unreadable = new(StringComparer.Ordinal);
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

                if (_codec.TryRead(property, out var row, out _))
                {
                    rows.Add(row);
                    continue;
                }

                unreadable[property.Name] = property.Value.GetRawText();
            }

            _unreadableRows = unreadable;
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
                var name = _codec.Name(_codec.KeyOf(row));
                if (!names.Add(name))
                {
                    throw RowCodec<TRow, TKey>.DuplicateName(name);
                }

                _codec.Write(writer, name, row);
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

        // Cancelled before the write: nothing is written. Once started, wait for it rather than abandon it in the page.
        cancellationToken.ThrowIfCancellationRequested();
        await _js.InvokeVoidAsync(_area + ".setItem", CancellationToken.None, _key, json).ConfigureAwait(false);
    }

    private async ValueTask SetAsideAsync(string json, Exception error, CancellationToken cancellationToken)
    {
        var aside = _key + ".unreadable";
        LogUnreadable(_logger, _area, _key, aside, error);
        await _js.InvokeVoidAsync(_area + ".setItem", cancellationToken, aside, json).ConfigureAwait(false);
    }
}

internal sealed class NoWatch : IDisposable
{
    public static readonly NoWatch Instance = new();

    public void Dispose()
    {
    }
}
