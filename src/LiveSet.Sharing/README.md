# LiveSet.Sharing

Shares a LiveSet table's synced rows across Blazor Server circuits. By default every table is per scope: each circuit,
WebAssembly app or test scope syncs and holds its own rows. `.Shared()` pools them process-wide instead.

```csharp
using LiveSet.Sharing;

builder.Services.AddLiveSet()
    .AddElectricTable<Project, Guid>(p => p.Id, t => t
        .Shape(ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project))
        .Shared());
```

- **What is shared:** the synced rows and the sync behind them, one collection per source key (for Electric, per
  shape) for the whole process. Collections are reference-counted and released when no scope uses them.
- **What stays per circuit:** pending optimistic changes, `VisibleWhen` filtering and every query.
- **When to use it:** large tables read by many circuits, where a copy per circuit costs too much memory. Small tables
  and WebAssembly apps (one scope per browser tab) don't need it.
- **Singleton read access** for trusted server code (hosted services, background jobs): inject
  `ILiveCollection<TRow, TKey>` for a fixed source, or `ILiveCollectionSource<TRow, TKey>` and
  `using var lease = source.Acquire(user)` for a user-dependent one. These bypass `VisibleWhen` and have no overlay;
  never render a user's view from them. Always dispose leases.
- Local and browser-storage tables can't be shared: their rows belong to one scope.

See `docs/liveset-spec.md` §4.1–§4.2.
