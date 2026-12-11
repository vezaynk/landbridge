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

`LiveSet.Testing.InMemoryLiveSource` is a test double for exercising sync, fences and context switches; apps should
use `.Local()`.
