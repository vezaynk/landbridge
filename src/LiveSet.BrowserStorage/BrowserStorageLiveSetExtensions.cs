using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage;

/// <summary>
/// Local tables persisted in the browser (TanStack DB's <c>localStorageCollectionOptions</c> and
/// <c>indexedDBCollectionOptions</c>). Built on <see cref="LocalLiveSetExtensions"/>: the rows live in the scope (one
/// per WebAssembly app, or per Server circuit), are loaded from storage when the table is first used, and are saved after
/// each mutation. Changes other tabs make to <c>localStorage</c> or IndexedDB appear as synced rows.
/// </summary>
public static class BrowserStorageLiveSetExtensions
{
    /// <summary>
    /// Persists the table in <c>localStorage</c> under <paramref name="key"/>. <paramref name="formatKey"/> turns a row
    /// key into its stored property name (default: its invariant-culture string form); it must be unique per key.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> LocalStorage<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder, string key, JsonTypeInfo<TRow> typeInfo, Func<TKey, string>? formatKey = null)
        where TRow : notnull
        where TKey : notnull =>
        BrowserStorage(builder, BrowserStorageKind.Local, key, typeInfo, formatKey);

    /// <summary>Persists the table in <c>sessionStorage</c> under <paramref name="key"/> (see <see cref="LocalStorage"/>).</summary>
    public static LiveTableBuilder<TRow, TKey> SessionStorage<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder, string key, JsonTypeInfo<TRow> typeInfo, Func<TKey, string>? formatKey = null)
        where TRow : notnull
        where TKey : notnull =>
        BrowserStorage(builder, BrowserStorageKind.Session, key, typeInfo, formatKey);

    /// <summary>
    /// Persists the table in the IndexedDB database <paramref name="database"/>, one record per row. Each mutation writes
    /// only the rows it changed, and other tabs read only those rows. Prefer it to <see cref="LocalStorage"/> for larger
    /// tables. <paramref name="formatKey"/> turns a row key into its record key (default: its invariant-culture string
    /// form); it must be unique per key.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> IndexedDB<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder, string database, JsonTypeInfo<TRow> typeInfo, Func<TKey, string>? formatKey = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(database);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var keySelector = builder.Options.KeySelector;
        return builder.Local(services => new IndexedDbStore<TRow, TKey>(
            services.GetRequiredService<IJSRuntime>(),
            database,
            typeInfo,
            keySelector,
            services.GetService<ILoggerFactory>()?.CreateLogger("LiveSet.BrowserStorage"),
            formatKey));
    }

    /// <summary>Persists the table in the given browser storage area under <paramref name="key"/>.</summary>
    public static LiveTableBuilder<TRow, TKey> BrowserStorage<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder, BrowserStorageKind kind, string key, JsonTypeInfo<TRow> typeInfo, Func<TKey, string>? formatKey = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var keySelector = builder.Options.KeySelector;
        return builder.Local(services => new BrowserStorageStore<TRow, TKey>(
            services.GetRequiredService<IJSRuntime>(),
            kind,
            key,
            typeInfo,
            keySelector,
            services.GetService<ILoggerFactory>()?.CreateLogger("LiveSet.BrowserStorage"),
            formatKey));
    }
}
