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
/// key as a JSON object of row key → row, read when the table is first used and written after each mutation. A save
/// changes only the mutation's own rows and keeps every other stored row as it is, character for character.
/// For <c>localStorage</c>, another tab's writes are picked up through the <c>storage</c> event and applied as synced
/// rows. A save that finds rows this tab hasn't heard of (tabs saving at once, a missed event) keeps them and then
/// shows them. When two tabs change the same row, the later save of that row wins.
/// Row keys become property names through their invariant-culture string form, or the given key format; they must be
/// unique.
/// Rows are (de)serialized with the given <see cref="JsonTypeInfo{T}"/>, so it is trimming- and AOT-safe. It works
/// without the package's JavaScript file, minus cross-tab sync and the lock that keeps two tabs' saves apart.
/// </summary>
internal sealed class BrowserStorageStore<TRow, TKey> : IIncrementalLocalStore<TRow, TKey>, IWatchableLocalStore<TRow, TKey>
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

    // What the key held when this tab last read or wrote it. Replaced only by a read or write that succeeded, and used
    // only under the local source's write lock.
    private Contents? _held;

    // Names each read and write for the page, which remembers the text it last exchanged and under which version. A reply
    // that got lost leaves the page's version ahead of _held's, so the next save reads again instead of assuming.
    private int _version;
    private StorageWatch? _watch;

    /// <summary>A read or written value: each row's JSON as stored, and the keys of the rows this tab can read.</summary>
    private sealed record Contents(int Version, string? Text, OrderedDictionary<string, string> Rows, Dictionary<string, TKey> Keys);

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
    /// missing or unbound key field, a row filed under another name), is skipped with a warning and kept as-is by every
    /// save, unless a row with the same key replaces it.</item>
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

        var version = ++_version;
        var text = _watch?.Handle is { } page
            ? await page.InvokeAsync<string?>("read", cancellationToken, version).ConfigureAwait(false)
            : await GetItemAsync(cancellationToken).ConfigureAwait(false);
        List<TRow> rows = [];
        _held = await ParseAsync(version, text, rows, cancellationToken).ConfigureAwait(false);
        return rows;
    }

    /// <summary>
    /// Stores <paramref name="upserts"/> and removes <paramref name="deletes"/>, keeping every other stored row,
    /// including rows other tabs added since this one last read. A failure (for example, the storage quota is full, or
    /// two keys format to the same property name) rolls the mutation back.
    /// </summary>
    public async ValueTask ApplyAsync(IReadOnlyCollection<TRow> upserts, IReadOnlyCollection<TKey> deletes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(deletes);
        if (_held is null)
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        var behind = false;
        while (true)
        {
            var next = Change(_held!, upserts, deletes);

            // Cancelled before the write: nothing is written. Once started, wait for it rather than abandon it in the page.
            cancellationToken.ThrowIfCancellationRequested();
            var (saved, current) = await TryWriteAsync(_held!, next).ConfigureAwait(false);
            if (saved)
            {
                _held = next;
                break;
            }

            // Another tab wrote since this one last read: apply the change to what is stored now.
            behind = true;
            _held = await ParseAsync(next.Version, current, rows: null, cancellationToken).ConfigureAwait(false);
        }

        if (behind)
        {
            // Show what the other tab wrote, in case its storage event never comes. Not awaited: it waits for this write.
            _ = _watch?.OnChanged(null);
        }
    }

    /// <summary>
    /// Makes the stored rows <paramref name="rows"/>: writes them all and removes the other readable rows this tab knows
    /// of. (The local source writes only what changed and doesn't call this.)
    /// </summary>
    public async ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (_held is null)
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        HashSet<TKey> keep = [.. rows.Select(_codec.KeyOf)];
        await ApplyAsync(rows, [.. _held!.Keys.Values.Where(key => !keep.Contains(key))], cancellationToken).ConfigureAwait(false);
    }

    private Contents Change(Contents held, IReadOnlyCollection<TRow> upserts, IReadOnlyCollection<TKey> deletes)
    {
        var rows = new OrderedDictionary<string, string>(held.Rows, StringComparer.Ordinal);
        var keys = new Dictionary<string, TKey>(held.Keys, StringComparer.Ordinal);
        foreach (var key in deletes)
        {
            var name = _codec.Name(key);
            rows.Remove(name);
            keys.Remove(name);
        }

        HashSet<string> written = new(StringComparer.Ordinal);
        foreach (var row in upserts)
        {
            var key = _codec.KeyOf(row);
            var name = _codec.Name(key);
            if (!written.Add(name) || (keys.TryGetValue(name, out var existing) && !EqualityComparer<TKey>.Default.Equals(existing, key)))
            {
                throw RowCodec<TRow, TKey>.DuplicateName(name);
            }

            rows[name] = _codec.Text(row);
            keys[name] = key;
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, json) in rows)
            {
                writer.WritePropertyName(name);
                writer.WriteRawValue(json, skipInputValidation: true);
            }

            writer.WriteEndObject();
        }

        return new Contents(++_version, Encoding.UTF8.GetString(buffer.WrittenSpan), rows, keys);
    }

    // Writes next if the key still holds what this tab last saw; otherwise writes nothing and returns what it holds.
    private async ValueTask<(bool Saved, string? Current)> TryWriteAsync(Contents held, Contents next)
    {
        if (_watch?.Handle is { } page)
        {
            // Compared and written in the page, under a lock the origin's tabs share. Null means written.
            var current = await page.InvokeAsync<string?>("write", CancellationToken.None, held.Version, next.Text, next.Version).ConfigureAwait(false);
            return (current is null, current);
        }

        // sessionStorage has no other tabs to compare with. localStorage without the module: another tab can still get in
        // between these two calls, but not with anything it wrote before them.
        if (_kind == BrowserStorageKind.Local)
        {
            var current = await GetItemAsync(CancellationToken.None).ConfigureAwait(false);
            if (!string.Equals(current, held.Text, StringComparison.Ordinal))
            {
                return (false, current);
            }
        }

        await _js.InvokeVoidAsync(_area + ".setItem", CancellationToken.None, _key, next.Text).ConfigureAwait(false);
        return (true, null);
    }

    private ValueTask<string?> GetItemAsync(CancellationToken cancellationToken) =>
        _js.InvokeAsync<string?>(_area + ".getItem", cancellationToken, _key);

    // Reads a stored value, adding the rows this tab can read to rows. What it can't keep in place, it sets aside first.
    private async ValueTask<Contents> ParseAsync(int version, string? text, List<TRow>? rows, CancellationToken cancellationToken)
    {
        var contents = new Contents(version, text, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        if (string.IsNullOrEmpty(text))
        {
            return contents;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            await SetAsideAsync(text, ex, cancellationToken).ConfigureAwait(false);
            return contents;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                await SetAsideAsync(text, new JsonException("Expected a JSON object of rows."), cancellationToken).ConfigureAwait(false);
                return contents;
            }

            var setAside = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!contents.Rows.TryAdd(property.Name, property.Value.GetRawText()))
                {
                    // A repeated name: the first occurrence owns it (it is what loads and what the save writes). The
                    // others can't be written back under that name, so the original goes aside once, before any save.
                    if (!setAside)
                    {
                        setAside = true;
                        var aside = _key + ".unreadable";
                        LogDuplicateRow(_logger, _area, _key, property.Name, aside, null);
                        await _js.InvokeVoidAsync(_area + ".setItem", cancellationToken, aside, text).ConfigureAwait(false);
                    }

                    continue;
                }

                if (_codec.TryRead(property, out var row, out var key))
                {
                    contents.Keys[property.Name] = key;
                    rows?.Add(row);
                }
            }
        }

        return contents;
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
