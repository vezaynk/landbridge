# LiveSet

Reactive client tables for .NET in the spirit of TanStack DB. See `docs/liveset-spec.md`.

Sources are connectors:

- **Electric** (`LiveSet.ElectricSql`): `.Shape(...)` syncs a Postgres shape; mutations go to your API.
- **Local** (this package): `.Local(initialData)` keeps rows in memory for the scope; `.Local(services => store)` backs
  them with an `ILocalStore<TRow>`.
- **Browser storage** (`LiveSet.BrowserStorage`): `.LocalStorage(key, typeInfo)` / `.SessionStorage(key, typeInfo)` /
  `.IndexedDB(database, typeInfo)`.
- **Pull** (`LiveSet.Fetch`): `.Fetch(load)` snapshots from an async delegate, with polling and a refetch after mutations.
  Scopes of the same user share one pull; `.Public()` is one pull for everyone.

Sync modes and queries:

- **Sync modes:** `Eager` (default), `.OnDemand()` (loads only active query subsets with ref-counted row eviction and
  stale-while-revalidate reactive switches), and `.Progressive()` (loads requested query subsets immediately for fast
  first paint while syncing the full source in the background).
- **`Where` vs `Filter` vs `Query(LiveSubset)`:** `table.Where(t => ...)` inspects an `Expression<Func<TRow, bool>>` (capturing `ReactiveVar<T>.Value`
  or explicit reactive parameters) and composes `.OrderBy(...)` / `.Limit(...)` / `.Offset(...)` into a normalized
  `LiveSubset` for connector pushdown while always enforcing the full C# predicate in memory; `table.Query(LiveSubset)`
  (and `table.Query(IObservable<LiveSubset>)`) drives subsets directly from runtime filter/grid ASTs (supporting
  `.DynamicColumns(...)`, `LiveSubsetOptions.TrustSourceOrdering`, and `LiveWhereNode.Custom(...)` connector predicates);
  `table.Filter(t => ...)` runs arbitrary C# delegates strictly in memory without `Where` pushdown.
- **Named tables:** `AddTable<TRow, TKey>(name, keySelector, configure)` registers keyed DI tables (`[FromKeyedServices(name)] ILiveTable<TRow, TKey>`)
  when multiple tables share the same row contract.

`LiveSet.Testing.InMemoryLiveSource` is a test double for exercising sync, subsets, fences and context switches; apps should
use `.Local()`.
