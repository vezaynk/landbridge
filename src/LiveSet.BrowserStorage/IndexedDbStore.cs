using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage;

/// <summary>
/// A local store in IndexedDB (TanStack DB's <c>indexedDBCollectionOptions</c>): one database per table, one record
/// per row keyed by the row key's name. Each mutation writes only the rows it changed, in one IndexedDB transaction,
/// and tells the origin's other tabs which rows changed (over a <c>BroadcastChannel</c>); they read just those rows.
/// Rows are (de)serialized with the given <see cref="JsonTypeInfo{T}"/> and each record holds the row's JSON text as
/// written, so a reload reads exactly what was saved (a JS object would round numbers beyond 2^53).
/// </summary>
internal sealed class IndexedDbStore<TRow, TKey> : IIncrementalLocalStore<TRow, TKey>, IWatchableLocalStore<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly IJSRuntime _js;
    private readonly string _database;
    private readonly RowCodec<TRow, TKey> _codec;
    private readonly ILogger _logger;

    // Row name -> key, for every readable row this tab knows is stored. Turns another tab's deleted names back into
    // keys, and catches two keys with the same name. Used only under the local source's write lock.
    private readonly Dictionary<string, TKey> _names = new(StringComparer.Ordinal);

    private StorageWatch? _watch;

    /// <summary>Creates the store over the IndexedDB database <paramref name="database"/>.</summary>
    public IndexedDbStore(
        IJSRuntime js,
        string database,
        JsonTypeInfo<TRow> typeInfo,
        Func<TRow, TKey> keySelector,
        ILogger? logger = null,
        Func<TKey, string>? formatKey = null)
    {
        ArgumentNullException.ThrowIfNull(js);
        ArgumentException.ThrowIfNullOrEmpty(database);
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(keySelector);
        _js = js;
        _database = database;
        _logger = logger ?? NullLogger.Instance;
        _codec = new RowCodec<TRow, TKey>(typeInfo, keySelector, formatKey, _logger, "indexedDB", database);
    }

    /// <summary>Reads every row. Rows that don't deserialize are skipped with a warning and left in the database.</summary>
    public async ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken)
    {
        // Read only once other tabs' writes are heard: one landing in between would otherwise be missed.
        if (_watch is { } watch)
        {
            await watch.Listening.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var module = await BrowserStorageModule.ImportAsync(_js).ConfigureAwait(false);
        var json = await module.InvokeAsync<string>("idbReadAll", cancellationToken, _database).ConfigureAwait(false);
        _names.Clear();
        return Read(json);
    }

    /// <summary>Writes the changed rows and removes the deleted ones in one IndexedDB transaction.</summary>
    public async ValueTask ApplyAsync(IReadOnlyCollection<TRow> upserts, IReadOnlyCollection<TKey> deletes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(deletes);
        var written = new List<(string Name, TKey Key)>(upserts.Count);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (var row in upserts)
            {
                var key = _codec.KeyOf(row);
                var name = _codec.Name(key);
                if (!names.Add(name) || (_names.TryGetValue(name, out var existing) && !EqualityComparer<TKey>.Default.Equals(existing, key)))
                {
                    throw RowCodec<TRow, TKey>.DuplicateName(name);
                }

                writer.WriteString(name, _codec.Text(row));
                written.Add((name, key));
            }

            writer.WriteEndObject();
        }

        var deleted = deletes.Select(_codec.Name).ToArray();
        var module = await BrowserStorageModule.ImportAsync(_js).ConfigureAwait(false);

        // Cancelled before the transaction starts: nothing is written. Once started, wait for it: abandoning the call
        // would leave it running in the page, where an undo could commit before it.
        cancellationToken.ThrowIfCancellationRequested();
        await module.InvokeVoidAsync("idbApply", CancellationToken.None, _database, Encoding.UTF8.GetString(buffer.WrittenSpan), deleted)
            .ConfigureAwait(false);

        foreach (var name in deleted)
        {
            _names.Remove(name);
        }

        foreach (var (name, key) in written)
        {
            _names[name] = key;
        }
    }

    /// <summary>
    /// Makes the stored rows <paramref name="rows"/>: writes them all and removes the other readable rows. (The local
    /// source writes incrementally and doesn't call this.)
    /// </summary>
    public ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        HashSet<TKey> keep = [.. rows.Select(_codec.KeyOf)];
        return ApplyAsync(rows, [.. _names.Values.Where(key => !keep.Contains(key))], cancellationToken);
    }

    /// <summary>Reports other tabs' writes to <paramref name="changed"/>; only the rows they changed are read.</summary>
    public IDisposable Watch(Func<LocalStoreChangeReader<TRow, TKey>, Task> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        var watch = StorageWatch.Start(_js, "idbWatch", _database, $"indexedDB \"{_database}\"", names => changed(cancellationToken => ReadChangesAsync(names, cancellationToken)), _logger);
        _watch = watch;
        return watch;
    }

    private async ValueTask<LocalStoreChanges<TRow, TKey>> ReadChangesAsync(string? namesJson, CancellationToken cancellationToken)
    {
        if (namesJson is null)
        {
            return new LocalStoreChanges<TRow, TKey>(await LoadAsync(cancellationToken).ConfigureAwait(false), isComplete: true);
        }

        string[] names;
        using (var document = JsonDocument.Parse(namesJson))
        {
            names = [.. document.RootElement.EnumerateArray().Select(name => name.GetString()!)];
        }

        var module = await BrowserStorageModule.ImportAsync(_js).ConfigureAwait(false);
        var json = await module.InvokeAsync<string>("idbRead", cancellationToken, _database, names).ConfigureAwait(false);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var rows = Read(json, found);
        List<TKey> deleted = [];
        foreach (var name in names)
        {
            if (!found.Contains(name) && _names.Remove(name, out var key))
            {
                deleted.Add(key);
            }
        }

        return new LocalStoreChanges<TRow, TKey>(rows, deleted);
    }

    // Parses an object of row name -> record, recording each readable row's name. A record this tab can't read counts
    // as absent, as on a full load: its previous row leaves the table (the record itself stays in the database), and
    // this tab no longer writes over it by name.
    private List<TRow> Read(string json, HashSet<string>? found = null)
    {
        List<TRow> rows = [];
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (_codec.TryReadRecord(property, out var row, out var key))
            {
                found?.Add(property.Name);
                _names[property.Name] = key;
                rows.Add(row);
            }
        }

        return rows;
    }
}
