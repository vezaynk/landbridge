# LiveSet

Reactive client tables for .NET in the spirit of TanStack DB. See `docs/liveset-spec.md`.

Sources are connectors:

- **Electric** (`LiveSet.ElectricSql`): `.Shape(...)` syncs a Postgres shape; mutations go to your API and hand off with `WaitForTxAsync(txid)`.
- **Fetch / REST** (this package): `.Fetch(...)` pulls snapshots from any async delegate (e.g. `HttpClient`), diffs with `EditDiff`, optionally polls with `.PollEvery(...)`, and hands off mutations via `ctx.RefetchAsync()` or `table.RefreshAsync()`.
- **Local** (this package): `.Local(initialData)` keeps rows in memory for the scope; `.Local(services => store)` backs
  them with an `ILocalStore<TRow>`.
- **Browser storage** (`LiveSet.BrowserStorage`): `.LocalStorage(key, typeInfo)` / `.SessionStorage(key, typeInfo)`.

Queries and transactions:

- **Incremental queries**: `Where` (static or with `ReactiveVar<T>`), `Select`, O(1) `LeftJoin` / `InnerJoin`, `Watch(key)`, and AOT-safe `LiveOrder.By(...)` / `.ThenBy(...)`.
- **Optimistic mutations & actions**: single-row `Insert` / `Update` / `Delete`, multi-row `table.Batch(...)`, cross-table `ILiveTransactions.Execute(...)`, and reusable `LiveAction<TInput>` (`AddAction` / `CreateAction`).

`LiveSet.Testing.InMemoryLiveSource` is a test double for exercising sync, fences and identity switches; apps should
use `.Local()`.
