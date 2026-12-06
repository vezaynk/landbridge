# LiveSet.BrowserStorage

Local LiveSet tables persisted in the browser's `localStorage` or `sessionStorage`, like TanStack DB's
`localStorageCollectionOptions`.

```csharp
builder.Services.AddLiveSet()
    .AddBlazor()
    .AddTable<Todo, Guid>(todo => todo.Id, table => table.LocalStorage("todos", AppJson.Default.Todo));
```

- **Built on `.Local()`.** Queries, optimistic mutations and rollback work as for any LiveSet table. The rows load
  from storage when the table is first used in a scope and are saved after each mutation. A failed save, such as a
  full quota, rolls the mutation back.
- **Storage format.** One storage key holds a JSON object mapping row key → row. Rows are written with the given
  `JsonTypeInfo<TRow>`, so the package is trimming- and AOT-safe and ships no JavaScript. A row key becomes a property
  name through its invariant-culture string form; for a key type without a unique `ToString()`, pass a key format
  (`LocalStorage("todos", typeInfo, key => ...)`). Two keys with the same name fail the save instead of overwriting.
- **Unreadable data is never discarded.** A row that doesn't deserialize, or whose key doesn't format to the name
  it is stored under (a missing or unbound key field, a row filed under another key), is skipped and written back
  unchanged on each save. If a name appears more than once, only the first occurrence counts, and the original value is
  copied to `"{key}.unreadable"`. If the whole value is unreadable, it is copied there too and the table starts empty.
- **One writer per key.** Each save writes this tab's rows over the whole key. Changes from other tabs aren't picked up
  while the table runs, and this tab's next save overwrites them. Use `SessionStorage`, or a key per tab, if several
  tabs edit at once.
- **Scope.** The source is scoped, so a WebAssembly app has one set of rows. On Blazor Server each circuit has its
  own, read through that circuit's JS interop. Storage can't be read during prerendering; turn it off for pages that
  use a browser-storage table, or show a loading state.
- **Blazor Server message size.** On Server the stored value comes back to the server over SignalR, and messages from
  the browser over `HubOptions.MaximumReceiveMessageSize` (32 KB by default) drop the circuit. Raise it for anything but
  small tables: `AddInteractiveServerComponents().AddHubOptions(o => o.MaximumReceiveMessageSize = 1024 * 1024)`.
  WebAssembly has no such limit.
