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
  `JsonTypeInfo<TRow>`, so the package is trimming- and AOT-safe and ships no JavaScript.
- **Scope.** The source is scoped, so a WebAssembly app has one set of rows. On Blazor Server each circuit has its own,
  read through that circuit's JS interop. Storage can't be read during prerendering; turn it off for pages that use a
  browser-storage table, or show a loading state.
- **Not yet.** Changes made in other tabs aren't picked up while the table runs; they appear on the next load.
