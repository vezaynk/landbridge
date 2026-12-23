# LiveSet.BrowserStorage

Local [LiveSet](https://github.com/vezaynk/landbridge/blob/master/src/LiveSet/README.md) tables persisted in the browser's `localStorage`, `sessionStorage` or IndexedDB, like TanStack DB's
`localStorageCollectionOptions` and `indexedDBCollectionOptions`, with cross-tab sync. See the [LiveSet User Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md).

```csharp
builder.Services.AddLiveSet()
    .AddBlazor()
    .AddTable<Todo, Guid>(todo => todo.Id, table => table.LocalStorage("todos", AppJson.Default.Todo))
    // or, for larger tables: one record per row, and only changed rows are written
    .AddTable<Note, Guid>(note => note.Id, table => table.IndexedDB("notes", AppJson.Default.Note));
```

- **Built on `.Local()`.** Queries, optimistic mutations and rollback work as for any LiveSet table. The rows load
  from storage when the table is first used in a scope and are saved after each mutation. A failed save, such as a
  full quota, rolls the mutation back. A save changes only the rows the mutation changed; every other stored row stays
  as it is, including fields a newer version of the app added.
- **Storage format.** One storage key holds a JSON object mapping row key → row. Rows are written with the given
  `JsonTypeInfo<TRow>`, so the package is trimming- and AOT-safe. A row key becomes a property
  name through its invariant-culture string form; for a key type without a unique `ToString()`, pass a key format
  (`LocalStorage("todos", typeInfo, key => ...)`). Two keys with the same name fail the save instead of overwriting.
- **Unreadable data is never discarded.** A row that doesn't deserialize, or whose key doesn't format to the name
  it is stored under (a missing or unbound key field, a row filed under another key), is skipped and kept
  unchanged by each save. If a name appears more than once, only the first occurrence counts, and the original value is
  copied to `"{key}.unreadable"`. If the whole value is unreadable, it is copied there too and the table starts empty.
- **IndexedDB.** `.IndexedDB(database, typeInfo)` uses one database per table and one record per row. Each mutation
  writes only the rows it changed, in one IndexedDB transaction. Unreadable records are skipped and left in place.
- **Cross-tab sync.** Writes another tab makes to `localStorage` (the `storage` event) or IndexedDB (a
  `BroadcastChannel` naming the changed rows) appear in this tab as synced rows, under pending optimistic changes.
  `localStorage` is read in full again; IndexedDB reads only the changed records. Tabs that save at the same moment, or
  that missed each other's writes, keep each other's rows; if they change the same row, the later save of that row
  wins. On Blazor Server, changes made while the circuit reconnects are picked up once it is back.
  `sessionStorage` belongs to one tab, so it isn't watched.
- **JavaScript.** The package ships a small module as a static web asset
  (`_content/LiveSet.BrowserStorage/liveset-browser-storage.js`), loaded on first use. Without it `localStorage` and
  `sessionStorage` tables still work, minus cross-tab sync (a warning is logged) and minus the lock (Web Locks) that
  keeps two tabs from saving a `localStorage` key at the same instant. Web Locks also need a secure origin (HTTPS or
  localhost). IndexedDB reads and writes go through
  the module, so an IndexedDB table without it fails to load (its `Error` says why).
- **Scope.** The source is scoped, so a WebAssembly app has one set of rows. On Blazor Server each circuit has its
  own, read through that circuit's JS interop. Storage can't be read during prerendering; turn it off for pages that
  use a browser-storage table, or show a loading state.
- **Blazor Server message size.** On Server the stored value comes back to the server over SignalR, and messages from
  the browser over `HubOptions.MaximumReceiveMessageSize` (32 KB by default) drop the circuit. Raise it for anything but
  small tables: `AddInteractiveServerComponents().AddHubOptions(o => o.MaximumReceiveMessageSize = 1024 * 1024)`.
  WebAssembly has no such limit.
