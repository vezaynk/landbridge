# LiveSet: Architecture & Implementation Specification

Status: v1. Settled items are listed in §13.

## 1. Vision

`LiveSet` is a reactive, in-memory relational state layer for .NET and Blazor, modelled on TanStack DB and built on
`DynamicData` and `System.Reactive`. It keeps normalized tables in sync with an external source, lets components run
incremental relational queries over them with the full DynamicData operator set, applies optimistic mutations with
TanStack DB's semantics, and re-renders a component only when the final output of its query changes.

The first sync source is the `ElectricSql` package in this repository. `ElectricSql.Blazor` stays for now; whether it is
removed or rebuilt as a thin layer over `LiveSet` and the Electric connector is undecided (§11).

## 2. Principles

1. **Sync-agnostic core.** The core knows nothing about HTTP, Postgres or Electric. Sources plug in through a small
   delta contract (§5).
2. **Plain DynamicData and Rx.** Tables expose `IObservable<IChangeSet<TRow, TKey>>`. No query DSL, no wrapper types.
   LiveSet adds extension methods only where DynamicData has a real gap, and documents the DynamicData pattern
   everywhere else (joins: §7.3).
3. **Shared truth, scoped intent.** Synced data lives in collections shared by every scope that uses the same source.
   What belongs to one circuit or tab (optimistic changes, queries, subscriptions) lives in a scoped table on top (§4).
4. **The source decides visibility.** What a user may see is expressed in the source definition (for Electric, the
   shape's `where`), not reconstructed in memory. An in-memory predicate exists only as a fallback (§4.3).
5. **Isomorphic components.** Component code and table registrations are identical on Blazor Server, Blazor
   WebAssembly and Auto render mode (§9.3).
6. **No phantom renders.** A component re-renders only when its final projected output changes, or when a table status
   it observes (`IsSynced`, `Error`, `PendingCount`) changes.
7. **AOT and trimming clean.** Target `net10.0`, mark packages `IsAotCompatible`. No reflection, no
   expression-tree compilation; serialization through source-generated `JsonSerializerContext`.

## 3. Packages

| Package | Depends on | Contents |
| --- | --- | --- |
| `LiveSet` | `DynamicData` (>= 9.5.0), `System.Reactive` (>= 7.0.0) | Sync contracts, `LiveCollection`, collection pool, `LiveTable`, optimistic transactions, `Batch` / `ILiveTransactions` / `LiveAction<TInput>`, `.Fetch(...)` & `.Local(...)` sources, status, `ReactiveVar<T>`, query extensions, `InMemoryLiveSync` |
| `LiveSet.Blazor` | `LiveSet`, `Microsoft.AspNetCore.Components` (10.0), `LiveSet.Blazor.Analyzers` | `LiveComponentBase`, `LiveBinder`, `UseLiveQuery`, `UseLiveRow`, `UseLiveValue`, `UseReactiveVar`, status observation, identity stream, prerender seeding, bundled `LIVESET001` analyzer |
| `LiveSet.ElectricSql` | `LiveSet`, `ElectricSql` | Electric connector, `ITxFence<ulong>` + `ITxFenceDeliveryProbe<ulong>`, DI registration |
| `LiveSet.BrowserStorage` | `LiveSet`, `Microsoft.JSInterop` (10.0) | Local tables persisted in `localStorage` / `sessionStorage` (§9.6) |

Repository conventions: projects live under `src/` and `tests/`; `Directory.Build.props` already enables nullable,
implicit usings, `TreatWarningsAsErrors` and XML docs. Packable projects import `src/Package.props`
for `net10.0` targeting, package validation, SourceLink and the MIT license.
The repo does not use Central Package Management; versions are set per project as today.

AOT check (done): a Native AOT publish using `SourceCache`, `RightJoin`, `Filter(IObservable<Func<T,bool>>)`,
`IgnoreUpdateWhen` and `SortAndBind` with DynamicData 9.5.0 produced no trim or AOT warnings, with per-member warnings
enabled, on `net10.0` and with both System.Reactive 6.1.0 and 7.0.0. The `net10.0` native binary ran
and produced the same output as the JIT build. Each package's test run repeats this with the real code (§12.6).

## 4. Architecture

```
          process-wide pool (singleton), keyed by source         per circuit / per tab (scoped)
 ┌──────────────┐  SyncBatch  ┌───────────────────────┐        ┌───────────────────────────────────────┐
 │ ILiveSync    │ ──────────▶ │ LiveCollection        │ ─────▶ │ LiveTable                             │
 │ (one shape)  │             │ synced rows           │        │  (optional VisibleWhen predicate)     │
 └──────────────┘             │ SourceCache, refcount │        │  + optimistic overlay (§6)            │
        ▲                     └───────────────────────┘        │  = effective rows ──▶ Connect()       │
        │ ITxFence                                             └───────────────────────────────────────┘
        └────────────────────────────────────────────────────────── transactions await the fence ──┘
```

### 4.1 Collections and the pool

- **`LiveCollection<TRow, TKey>`**: the synced truth for exactly one source (for Electric, one shape). Owns one
  `SourceCache<TRow, TKey>`, connects to its `ILiveSync` lazily on first subscriber, and exposes status. Rows are
  immutable records shared by reference; scoped tables hold references, never copies.
- **Pool.** Collections live in a singleton `LiveCollectionPool`, keyed by the source's identity (for Electric,
  value-equal `ShapeStreamOptions`). Every scope that resolves an equal key gets the same collection:
  - a shared shape (`table = projects`) → one collection for the whole process;
  - a team shape (`team_id = $1`) → one collection per active team, shared by its members' circuits;
  - a per-user shape (`owner_id = $1`) → one collection per active user, shared by that user's tabs and circuits.

  Users, teams or tenants with no active scope hold no rows in the process.
- **Lifetime.** A pooled collection is reference-counted by its active subscriptions (`Connect()`, status streams),
  not by lookups. When the count reaches zero it stops observing its source; the Electric connector's idle policy then
  disconnects the stream and later evicts the shape (`ElectricClientOptions.Cache`: 30 s / 10 min). The pool drops a
  collection when its source is evicted, so a later lookup builds a fresh one.
- **Source lifetime.** `Source(factory)` is `Singleton`: the factory is built once from the root provider and its
  collections live in the process-wide pool, as above. `Source(factory, ServiceLifetime.Scoped)` builds the factory per
  scope with a pool of its own, so collections are shared by the tables of one scope and by nothing else. Local sources
  (§9.6) use it: in WebAssembly the app has one scope, on Server each circuit does. `Transient` is rejected.
- **Invariant: one table, one collection, one shape.** A scoped `LiveTable` reads from exactly one collection at a time;
  LiveSet never merges several sources into one table. Merging would deliver a row that moves between sources as a
  remove from one and an add from another (a flash, or a lost row if the add lands first). When a user's view of a
  table spans several owners, express it as one shape (§9.3).

### 4.2 `LiveTable` and injection

Every registered table is resolvable two ways:

- **`ILiveTable<TRow, TKey>` (scoped):** for components and per-request code. Its effective view is its current
  collection, restricted by the optional `VisibleWhen` predicate (§4.3), with this scope's optimistic overlay (§6) on
  top. Per-scope memory is the overlay plus the reference indexes that DynamicData operators keep.
- **Singleton access, read-only** (`Connect()`, `Lookup(TKey)`, `IsSynced`, `Error`; no mutations, no visibility
  filter):
  - `ILiveCollection<TRow, TKey>` for tables registered with a fixed source (`.Shape(ShapeDefinition)`);
  - `ILiveCollectionSource<TRow, TKey>` for tables whose source depends on the user
    (`.Shape(Func<ClaimsPrincipal, ShapeDefinition>)`): `ILiveCollectionLease<TRow, TKey> Acquire(ClaimsPrincipal user)`
    or `Acquire(ShapeDefinition<TRow> shape)`. A lease holds one reference on the pooled collection until disposed,
    and exposes the read-only surface. Background code must dispose leases; an undisposed lease pins the collection
    against idle eviction, which the docs call out.

  Singleton access is for trusted server code (hosted services, background jobs, cross-user aggregates). It bypasses
  `VisibleWhen` and must never render a user's view.

Scoped and singleton access compose freely in queries (they are all change streams), but a singleton service must not
take an `ILiveTable` dependency; DI scope validation rejects that as a captive dependency.

### 4.3 Visibility

Visibility comes from the source: a user-dependent shape (§9.3) syncs only what that user may see, enforced by
Electric on the server and by the app's auth proxy in the browser.

`VisibleWhen((user, row) => bool)` is an optional, additional in-memory restriction for rules a shape's `where` can't
express, or to narrow a shared shape. It applies to every way of reaching a row, not only `Connect()`: `Lookup` returns
`Optional.None` for an invisible row; `Update`/`Delete` throw `KeyNotFoundException` before any optimistic change or
handler runs; `Insert` of a row the user couldn't see is rejected the same way. Each scope filters its whole
collection: O(N) on connect and every write evaluated per scope. Documented as such.

### 4.4 Identity

The current user comes from `AuthenticationStateProvider`, consumed as a stream (`GetAuthenticationStateAsync()` then
`AuthenticationStateChanged`); tables never block on it during DI resolution.

- Until the first state resolves, a table with a user-dependent shape or a `VisibleWhen` predicate is empty and
  `IsSynced = false`.
- On each new principal, the table re-evaluates its shape factory:
  - **Equal `ShapeDefinition`** (a token refresh with unchanged claims): nothing happens. `VisibleWhen` is
    re-evaluated with the new principal and its result applied as one diff, if it changed.
  - **Different `ShapeDefinition`** (sign-in, sign-out, a different user, changed team claims): the table releases its
    old collection, acquires the new one from the pool, reconciles its visible rows with `EditDiff` (old rows → new
    rows, no empty flash), and fails every pending transaction with `LiveIdentityChangedException`, so no optimistic
    change survives into another identity's view.
- On WebAssembly, "shared" and "scoped" are the same lifetime; the model holds unchanged.

## 5. Core contracts (`LiveSet`)

```csharp
public sealed record SyncBatch<TRow, TKey>(
    IReadOnlyList<TRow> Upserts,     // a key appears at most once across Upserts and Deletes
    IReadOnlyList<TKey> Deletes,
    bool IsReset,      // replace everything: the batch is the complete new state
    bool IsSynced);    // caught up with the source (Electric: up-to-date)

public interface ILiveSync<TRow, TKey> : IAsyncDisposable where TKey : notnull
{
    // Hot stream; connects on first subscription, disconnects when the last unsubscribes.
    // OnError means the source stopped; the collection surfaces it as Error.
    IObservable<SyncBatch<TRow, TKey>> Batches { get; }
}

public interface ITxFence<in TTxToken>
{
    // Completes after the batch containing the token has been applied to the LiveCollection.
    Task WaitForTxAsync(TTxToken token, TimeSpan timeout, CancellationToken cancellationToken = default);
}
```

Rules:

- **Reset is atomic.** A `LiveCollection` applies an `IsReset` batch with `SourceCache.EditDiff`, so subscribers see only
  the rows that actually changed, never a clear-then-refill. It always passes the table's row comparer (§7.1) to
  `EditDiff`: a reset delivers freshly deserialized instances for unchanged rows, and only structural comparison keeps
  them from surfacing as updates. The collection-member caveat in §7.1 applies with more force here: without a suitable
  comparer, every row with an array or `jsonb` member updates on every reset.
- **Fence ordering.** `WaitForTxAsync` must complete *after* the collection has applied the batch carrying the token.
  This is what makes the optimistic handoff glitch-free (§6.4). Connectors guarantee it.
- **Timeout.** A fence wait that exceeds `timeout` throws `TimeoutException`. Default 15 s (TanStack's default),
  configurable per table.
- **`InMemoryLiveSync<TRow, TKey>`** ships in the core: tests and samples seed rows, push upserts/deletes, trigger
  resets, flip `IsSynced`, fail the stream, and complete fence tokens deterministically. It also implements
  `ITxFence<long>`. An `InMemoryLiveSource` keyed by an arbitrary value lets tests exercise the pool and identity
  switches without Electric.

## 6. Tables and optimistic mutations (`LiveSet`)

Transaction ordering, rollback scope and the handoff follow TanStack DB (`@tanstack/db` 1.0 RC, `transactions.ts` and
`collection/state.ts`); how an overlaid row is computed deliberately differs (§6.3).

### 6.1 Status

`LiveCollection` and `LiveTable` expose:

- `bool IsSynced` / `IObservable<bool> IsSyncedChanged`
- `Exception? Error` / `IObservable<Exception?> ErrorChanged`
- `LiveTable` only: `int PendingCount` / `IObservable<int> PendingCountChanged`, and `IObservable<IReadOnlySet<TKey>> PendingKeys`

Status changes notify even when no rows change (an empty table becoming synced must clear a loading state). All status
observables replay their current value on subscribe and emit only on change. A table's status follows its current
collection, and resets to not synced while it switches collections (§4.4).

### 6.2 Transactions

```csharp
public interface ILiveTable<TRow, TKey> where TKey : notnull
{
    IObservable<IChangeSet<TRow, TKey>> Connect();
    IObservable<IChangeSet<LiveItem<TRow>, TKey>> ConnectWithMetadata();
    Optional<TRow> Lookup(TKey key);

    LiveTransaction Insert(TRow row);
    LiveTransaction Update(TKey key, Func<TRow, TRow> change);   // must be pure; replayed on recompute (§6.3)
    LiveTransaction Delete(TKey key);
}

public readonly record struct LiveItem<TRow>(TRow Value, bool IsOptimistic);
```

- **Persistence handlers** are configured on the table (`OnInsert`, `OnUpdate`, `OnDelete`), as in TanStack. A handler
  receives a `MutationContext<TRow, TKey>` with the key, `Original` (the effective row the mutation was made against),
  `Modified` (the result at that moment) and the table's fence, performs the write and, when the source supports it,
  awaits the fence itself: `await ctx.WaitForTxAsync(result.TxId)`. Returning without awaiting drops the optimistic row
  as soon as the handler completes (documented, same as TanStack).
- **Missing handlers throw.** As in TanStack DB (`MissingInsertHandlerError` / `MissingUpdateHandlerError` /
  `MissingDeleteHandlerError`), a direct `Insert`, `Update` or `Delete` on a table without the matching handler throws
  `LiveMissingHandlerException` synchronously, before any optimistic change and before the key is checked; otherwise the
  change would show and then silently revert. The check is per operation (a table with only `OnUpdate` accepts updates).
  `Batch` and `ILiveTransactions.Execute` without a `persist` callback (TanStack's transactions require a `mutationFn`)
  throw the same way when a staged mutation's table has no `OnBatch`, isn't a local table, and has no handler for that
  mutation's kind. Local tables (§9.6) always provide their handlers.
- **Persist the intent, not the row.** Because updates stack (§6.3), `Modified` can include another pending
  transaction's change that later fails. Handlers write only the fields their own mutation changes (for example
  `api.SetDone(ctx.Key, ctx.Modified.Done)`), never `Modified` as a whole row. Documented prominently; a
  source-generated change diff that makes this automatic is a v1.1 candidate.
- **`LiveTransaction`** has `State` (`Pending`, `Persisting`, `Completed`, `Failed`), `Task IsPersisted` (faults with the
  handler's exception) and an id. Transactions apply their optimistic changes synchronously and begin persistence
  immediately:
  - **Single-row mutations:** `table.Insert(row)`, `table.Update(key, change)` and `table.Delete(key)` invoke `OnInsert`,
    `OnUpdate` and `OnDelete`.
  - **Single-table batches:** `table.Batch(mutate, persist?)` stages multiple inserts/updates/deletes in one atomic diff
    and persists them via `persist` or the table's `OnBatch` handler, rolling back every staged entry on failure.
  - **Cross-table transactions & domain actions:** `ILiveTransactions.Execute(mutate, persist?)` and reusable
    `LiveAction<TInput>` (`CreateAction` / `AddAction<TInput>`) stage mutations atomically across one or more tables
    (using two-phase commit automatically when all touched tables are `.Local(...)` / browser-storage sources, or an
    explicit `persist` callback for custom backend APIs) and coordinate cross-table rollback on failure or identity switch.

### 6.3 Overlay rules

TanStack overlays a stored full row; LiveSet replays the pending mutations, so a rollback in the middle of a stack is
exact.

- **Stored intent.** An insert stores its row; an update stores its `change` lambda; a delete stores a tombstone. Each
  also records `Modified` at creation time for the handler (§6.2).
- **Recompute.** The effective row for a key with active transactions is computed from the synced row (or none) by
  applying the active transactions in order (creation time, then sequence number):
  - insert → its row (replacing whatever is there);
  - update → `change(current)`; skipped if there is no current row (the row was deleted upstream or by an earlier
    tombstone);
  - delete → no row.

  A key is recomputed whenever its synced row changes or a transaction on it is added, completes or fails, and the
  result is published only if it differs (row comparer).
- **Consequence.** Synced changes to columns a pending update doesn't touch become visible immediately (TanStack hides
  them until the overlay drops). Update lambdas must be pure and cheap; they run on every recompute of their key.
- **Example.** Synced `{ Title = "A", Done = false }`; Tx1 sets `Done = true`; Tx2 sets `Title = "B"`; Tx1 fails. The
  overlay replays only Tx2 over the synced row: `{ Title = "B", Done = false }`.
- **Rollback.** When a transaction fails (handler throws, fence times out, identity changes), it is removed across all
  participating tables, and so is every other transaction still in `Pending` state that touches any of its keys (one
  level, no cascade). Affected keys are then recomputed.
- **Stacking & upstream echo retirement.** Several transactions on one key coexist; each drops independently when it
  completes or fails. When an upstream `SyncBatch` delivers the synced echo of a persisting mutation before its fence
  continuation completes (or delivers a server-normalized post-image in the batch identified by
  `ITxFenceDeliveryProbe<TTxToken>`), `ObserveUpstreamEcho` retires that mutation's replay step so relative updates
  (such as `x => x with { Count = x.Count + 1 }`) are never double-applied over their own synced echo.

### 6.4 Handoff

When a transaction completes, it is removed and each affected key is recomputed (§6.3) in one `SourceCache` edit.
Because the fence completes only after the synced batch has been applied, the recomputed value is already the synced
one:

- If the synced row equals the optimistic row (`EqualityComparer<TRow>.Default`, or the table's comparer), `Connect()`
  emits nothing for that key; `ConnectWithMetadata()` emits one update flipping `IsOptimistic` to `false`.
- Otherwise `Connect()` emits a single update to the synced value.

Overlays are per scope: two circuits of the same user share a collection but not each other's pending changes.

### 6.5 Paced mutations

`ILiveTransactions.CreatePacedMutations(onMutate, persist, strategy)` mirrors TanStack DB's `createPacedMutations`
(`LiveBinder.UsePacedMutations` / `LiveComponentBase.UsePacedMutations` mirror `usePacedMutations`, disposed with the
component, following the latest render's `onMutate` and `persist`; a different strategy starts a new instance). Each
`Mutate(input)` runs `onMutate` through `Execute`, so its optimistic changes apply at once; only
persistence is paced. The returned transaction completes or fails when its persist does.

- **`LivePacingStrategy.Debounce(wait, leading = false, trailing = true)`:** calls merge into one pending transaction,
  persisted once no call has arrived for `wait`. With `leading`, the first call of a burst persists at once; a call that
  is neither leading nor trailing is dropped.
- **`LivePacingStrategy.Throttle(wait, leading = true, trailing = true)`:** at most one persist per window; calls inside a
  window merge into the trailing run, which starts the next window. Without `trailing` they are dropped.
- **`LivePacingStrategy.Queue(wait, order, maxSize)`:** each call persists on its own, one at a time, FIFO or LIFO,
  `wait` apart (start to start); a failure fails only that call. A call is dropped when `maxSize` calls are already
  waiting (admitted, persist not started).

`persist` receives a `LivePacedContext` with every merged call's `LiveTransactionContext` (`MutationsFor(table)` concatenates
them in call order; several may change the same key, so persist the intent, usually the latest value). Merged calls
complete or fail, and roll back, together. Calls apply, sequence and merge in the order they are made. Persists never
overlap: a call made while one is in flight joins the next run, which starts after it settles, and a run keeps taking
calls until its persist starts (debounce restarts its quiet period). Throttle and queue start persists at least `wait`
apart; debounce starts as soon as the previous persist settled. A dropped call returns a failed transaction (`LivePacedCallDroppedException`)
without applying anything; a validation error throws, as with `Execute`. Disposing persists what is pending and rejects
new calls; timers run on the scope's `TimeProvider`.

## 7. Query extensions (`LiveSet`)

### 7.1 `DistinctRecords`

```csharp
public static IObservable<IChangeSet<T, TKey>> DistinctRecords<T, TKey>(
    this IObservable<IChangeSet<T, TKey>> source, IEqualityComparer<T>? comparer = null)
    => source.IgnoreUpdateWhen((current, previous) => (comparer ?? EqualityComparer<T>.Default).Equals(current, previous));
```

Applied inside `LiveTable.Connect()` (so every pipeline benefits, not only Blazor) and again by `UseLiveQuery` after
the user's projection, so updates to unprojected columns never reach a component. Documented caveat: records compare
collection members by reference; a row with an array or `jsonb` member deserialized afresh on every update always
counts as changed. Pass a comparer for such types.

### 7.2 `ReactiveVar<T>`

A reactive value for component-local query parameters: `T Value { get; set; }` (usable with `@bind`),
`IObservable<T>` that replays the current value and emits on change (gated by `EqualityComparer<T>.Default`).
Extensions:

```csharp
source.Filter(search, (row, text) => row.Title.Contains(text, StringComparison.OrdinalIgnoreCase));
source.Filter((status, owner), (row, s, o) => row.Status == s && row.OwnerId == o);   // 2- and 3-var overloads
```

implemented on DynamicData's `Filter(IObservable<Func<T, bool>>)`.

### 7.3 LINQ operators, `LiveStream`, `LiveOrder` and Joins

`LiveStream<T, TKey>` wraps `IObservable<IChangeSet<T, TKey>>` while carrying `IReadOnlyList<ILiveStatus> Sources` across
query operators so `UseLiveQuery` automatically infers which tables' loading and error status to track.

- **Filtering, projection, ordering, and single-row watch:**
  - `Where` (static predicate or with 1–3 `IObservable<TVar>` / `ReactiveVar<T>` parameters) and `Select` on tables,
    collections, `LiveStream<T, TKey>`, and raw DynamicData change sets.
  - `Watch(key)` returns `IObservable<Optional<TRow>>` for one key (replaying the current `Optional` immediately and
    suppressing unchanged updates).
  - `LiveOrder.By` / `ByDescending` / `ThenBy` / `ThenByDescending` / `Reverse` constructs AOT-safe `IComparer<T>` chains.
- **Incremental many-to-one joins (`LeftJoin`, `LeftJoinOptional`, `InnerJoin`):**
  Built-in O(1) per-change hash-indexed many-to-one joins keyed by the left (child) stream, handling child-before-parent
  arrival, parent rename across all matching children in one batch, parent removal, and nullable struct foreign keys
  (`TFk?`) without sentinel collisions:

```csharp
todos
    .Where(search, (t, s) => t.Title.Contains(s, StringComparison.OrdinalIgnoreCase))
    .LeftJoin(projects, t => t.ProjectId, (t, p) => new TodoView(t, p));
```

For one-to-many grouping from the parent side, DynamicData's `LeftJoinMany` / `InnerJoinMany` / `RightJoinMany` remain
available on `Connect()`. Don't use DynamicData's `RightJoin` for many-to-one: in DynamicData 9.5.0 a parent rename or
delete reaches only one of the parent's children (`tests/LiveSet.Tests/DynamicDataJoinTests.cs` keeps the repro as a
skipped test; unskip it when upgrading DynamicData).

Joins between tables are unaffected by the one-shape-per-table invariant (§4.1): each side is its own table.

### 7.4 Equality indexes

`LiveIndex<TRow, TValue>` declares an equality index on one value of a row, like TanStack DB's `createIndex`. Declare
it once and query with `Where(index.Is(value))` on a table or collection, with a fixed value or an
`IObservable<TValue>` / `ReactiveVar<T>`:

```csharp
static readonly LiveIndex<Todo, Guid> ByProject = new(t => t.ProjectId);

todos.Where(ByProject.Is(projectId));   // LiveStream<Todo, Guid>
todos.Where(ByProject.Is(selected));    // follows a ReactiveVar<Guid>
```

- **What it buys.** A predicate `Where` runs every row change through every live query's filter, and re-filters every
  row when its parameter changes. An index groups the rows by value once (DynamicData `Group`); each query subscribes
  to one group, so a row change touches only the groups it leaves and joins, and switching the value swaps one group's
  rows for another's. With 100k rows, 1,000 values and 200 live per-value queries:

  | | `Where` (JIT / WASM) | Index (JIT / WASM) |
  | --- | --- | --- |
  | Build the index (once) | n/a | ~40 ms / ~125 ms |
  | Create 200 per-value queries | ~670 ms / ~6.4 s | ~4 ms / ~16 ms |
  | One row update, 200 queries live | ~55–100 µs / ~320 µs | ~4 µs / ~36 µs |
  | Switch a reactive value | ~3.3 ms / ~16 ms | ~0.01 ms / ~0.1 ms |

  It does not help a query that matches a large share of the table: the change is that large either way.
- **Lifetime.** Each table or collection instance builds an index the first time a query on it uses the index, shares
  it between all such queries, and drops it when the last one unsubscribes. Identity is the `LiveIndex` instance, so
  share one (a `static readonly` field) rather than creating one per query.
- **What it indexes.** On a table, the effective rows (§6): visible rows with this scope's optimistic changes, so the
  index lives per scope like the table's own rows. On an `ILiveCollection`, the synced rows of the pooled collection,
  shared by every caller of that collection instance.
- **Failures stay with their query.** The shared groups never stop for one row or one query. A row whose value is null
  joins no group (no lookup matches it). A selector that throws for a row puts it in no group and fails the queries on
  that index with the exception, as a throwing `Where` predicate fails its query; the table's own `Error` is not set,
  and new queries work again once the row changes or leaves. A query whose subscriber throws ends alone.
- **Toward #409.** `ByProject.Is(x)` is an equality condition on a known value with a parameter, the shape the
  query-driven sync design needs to send a condition to the source. `Where(t => t.ProjectId == p)` does not pick an
  index automatically yet; TanStack does this by inspecting
  its query expressions, which needs the expression-based `Where` in issue #409. Range and ordered indexes are not
  provided.

## 8. Blazor (`LiveSet.Blazor`)

### 8.1 Hooks

`LiveComponentBase : ComponentBase, IDisposable` provides hooks keyed by call site (`[CallerFilePath]` +
`[CallerLineNumber]`, with an explicit `key` override for loops), carried over from `ElectricComponentBase`. Components
that cannot inherit use `LiveBinder`, a disposable helper constructed with the component's `InvokeAsync` and
`StateHasChanged`.

```csharp
LiveQuery<TRow> UseLiveQuery<TRow, TKey>(ILiveTable<TRow, TKey> table,
                                         IComparer<TRow>? order = null, int? limit = null, object? dependencies = null);
LiveQuery<TView> UseLiveQuery<TView, TKey>(Func<LiveStream<TView, TKey>> query,
                                           IComparer<TView>? order = null, int? limit = null, object? dependencies = null);
LiveQuery<TView> UseLiveQuery<TView, TKey>(Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
                                           IComparer<TView>? order = null, object? dependencies = null);
LiveQuery<TView> UseLiveQuery<TView, TKey>(Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
                                           IReadOnlyList<ILiveStatus> waitFor,
                                           IComparer<TView>? order = null, object? dependencies = null);
LiveRow<TRow> UseLiveRow<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey rowKey);
ReactiveVar<T> UseReactiveVar<T>(T value, IEqualityComparer<T>? comparer = null);
LiveValue<T> UseLiveValue<T>(Func<IObservable<T>> value, T initial, object? dependencies = null);
void TrackMutation(LiveTransaction transaction, Action<Exception>? onError = null);
void ObserveStatus(params ReadOnlySpan<ILiveStatus> tables);
```

- The query/pipeline factory runs once per call site; it is rebuilt only when `dependencies` (or `limit`, or the
  watched `table` / `rowKey`) changes. Reactive filter parameters go through `UseReactiveVar<T>` / `ReactiveVar<T>`, not
  `dependencies`.
- **Exhaustive dependencies analyzer (`LIVESET001`).** `LiveSet.Blazor` ships a bundled Roslyn analyzer
  (`ExhaustiveDependenciesAnalyzer` in `analyzers/dotnet/cs`) that inspects `UseLiveQuery` (`query`/`pipeline`,
  `waitFor`, `order`, `comparer`), `UseLiveRow` (`comparer`) and `UseLiveValue` (`value`, `initial`) arguments (including `.razor` markup via
  source-generated `#line` mappings) and warns (`LIVESET001`) when an outer parameter, mutable field/property or local is
  captured without wrapping it in `UseReactiveVar(...)` at the render site or passing it in `dependencies` (single value,
  tuple or anonymous object; member-access prefixes such as `Filter` cover `Filter.CategoryId`, stopping at stable
  reactive/table instances so `dependencies: search` does not silence `search.Value`). `[Inject]` services,
  `readonly`/`static`/`const` members, comparers, delegates, and reactive objects/streams (`ILiveTable`,
  `ILiveCollection`, `LiveStream`, `ReactiveVar<T>`, `IObservable<T>`, DynamicData caches/lists, and observable status
  members such as `IsSyncedChanged` / `PendingCountChanged` / `ErrorChanged` / `PendingKeys` / `Changes`) are exempt when
  subscribed directly, whereas synchronous snapshot reads (`Value`, `IsSynced`, `PendingCount`, `Error`) warn unless
  listed in `dependencies`.
- `LiveQuery<TView>` exposes `IReadOnlyList<TView> Items`, `int Count`, `bool IsLoading` and `Exception? Error`. When
  `limit` is set, `Items` slices the top `limit` ordered items and suppresses renders for edits outside that window.
- Every query overload takes an optional `IEqualityComparer<TView>? comparer` for the post-projection `DistinctRecords`
  (§7.1). Projections usually produce a view type the table's row comparer doesn't cover, so the comparer is per query;
  the table's comparer still governs the table itself (`Connect()`, resets, the handoff).
- Loading is tracked automatically on the `ILiveTable` and `LiveStream` overloads (via `LiveStream.Sources`) and
  explicitly on the raw `IChangeSet` `waitFor` overload (on the raw `IChangeSet` overload without `waitFor`, `IsLoading`
  is `false`). `IsLoading` stays `true` until every tracked table reports `IsSynced`, driven by their status streams so
  it clears for empty tables too, and latches `false` once synced so an identity switch doesn't flash a loading state;
  use `ObserveStatus` for live status.
- `UseLiveRow` binds a single key via `Watch(key)` and exposes `Value`, `HasValue`, `IsLoading` and `Error`.
- `TrackMutation` observes `LiveTransaction.IsPersisted` without `async void`, surfacing the latest fault in
  `MutationError` (cleared by newer settled mutations or `ClearMutationError()`).
- `UseLiveValue` gates with `EqualityComparer<T>.Default`; it binds DynamicData aggregates (`Count()`, `TrueForAll`)
  and status streams.
- `ObserveStatus` re-renders on `IsSynced`, `Error` and `PendingCount` changes of the given tables, including an empty
  table becoming synced.

### 8.2 Threading and rendering

- **One thread per scope.** A scope's tables, transactions and paced mutations share one serial gate, so a scope
  runs one thing at a time and its tables need no locks of their own or ordering between them. The scope's own calls
  (lookups, mutations, subscriptions, handler completions) wait for the gate and re-enter it freely. Background work
  never waits: a collection's sync batch (delivered to every scope reading the collection) and timers run at once if the
  gate is free, and otherwise queue for the thread holding it, which runs them in arrival order before leaving. A
  circuit busy with its own work therefore never holds up a shared collection's delivery to other circuits. Entering the
  gate first runs whatever was posted before, so posted work is never overtaken.
- **Snapshot swap.** The pipeline maintains its list off the render thread; `Items` is an immutable snapshot replaced on
  the renderer's dispatcher, so `@foreach (var item in query.Items)` never observes a mutation. The snapshot is built on
  the first read after a change (O(rows)), not on every change, so several changes before a render cost one build (as in
  TanStack DB's `useLiveQuery`); repeated reads in one render return the same instance. A `limit` query keeps its eager
  O(limit) slice, which is what lets it skip renders for edits outside the window.
- **Ordering.** An ordered query keeps a sorted list: a small change set re-places each row with a binary search and one
  shift (an edit that keeps its sort key is replaced in place, keeping its place among ties). A change set of more than
  16 changes takes the moved rows out and merges them back, sorted, in one pass (O(rows + k log k); TanStack DB's
  `SortedMap.restoreOrder` does the same), so a large load or a filter flip doesn't cost one O(rows) shift per row.
- **Synchronous fast path.** A change raised on the dispatcher during an event handler or an initial render (an
  optimistic mutation, a `ReactiveVar` set from `@oninput`, a synchronously replaying subscription) is applied inline
  with no extra dispatch, so it shows in the same render. Ported from `LiveValue` in `ElectricSql.Blazor`.
- **Coalescing.** Background changes set a "render queued" flag and post one `InvokeAsync(StateHasChanged)`; further
  changes before it runs only replace the pending snapshot. No timers.
- **Circuit loss.** Dispatching to a disposed renderer is swallowed (`ObjectDisposedException`), dispatch faults are
  observed.
- **Teardown.** Component disposal disposes every subscription synchronously, so pooled collections see their
  reference count drop immediately and idle eviction can start (§4.1).

### 8.3 Prerender seeding

`LiveSet.Blazor` persists table snapshots across prerendering with `PersistentComponentState`,
serialized through a `JsonTypeInfo<TRow>` the app supplies.

- The snapshot holds the table's visible synced rows, the source key, and an opaque connector resume token (for
  Electric: shape handle and offset).
- On the interactive side, a table seeded from a snapshot shows the rows immediately and reports `IsSynced = false`
  until its own source catches up.
- **Resume.** Because the prerender and the interactive side build the source from the same registration (§9.3), the
  source keys match for shared and per-user tables alike. When they match, the interactive side resumes from the
  token instead of resyncing. Resume requires seeded shapes (§9.5) and, in the browser, an auth proxy that forwards to
  the same Electric and produces the same shape. If the token is rejected (409, rotated or unknown handle) or the keys
  differ (the user changed in between), the source syncs from scratch and its first reset replaces the seed via
  `EditDiff` (no flash).
- On Blazor Server no seeding is needed: prerender and circuit share the same pooled collection.
- **Trimming/AOT.** `PersistentComponentState` only offers reflection-based JSON (its byte API is internal), so the
  seeding entry points (`LiveSeedState.Persist`, `LiveComponentBase.UsePersistedTable`) carry
  `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`. Seeds themselves are written with the app's
  `JsonTypeInfo<TRow>`; only the outer string goes through the framework. Blazor Server and WebAssembly support this;
  Native AOT hosts don't use seeding.

## 9. Electric connector (`LiveSet.ElectricSql`)

### 9.1 Reading deltas without O(N) scans

`Shape<TRow>` already publishes per-version deltas: `ShapeState<TRow>.Changes` (`ShapeChange<TRow>`: operation, key,
row, previous row), `IsReset`, `IsUpToDate` and `Version`. The connector subscribes with `client.ObserveShape(...)` and:

- treats the first state of every subscription as a rebuild (version numbers are only comparable within one
  subscription: a re-created shape restarts at version 1);
- after that, applies `Changes` when `state.Version == last + 1`, collapsed per key: a key can appear several times in
  one version (insert then update during a catch-up, delete then re-insert), so for each distinct key the batch carries
  an upsert of `state.Value[key]` if present, otherwise a delete (key from `PreviousRow ?? Row`). If the table's key
  selector gives a different `TKey` for `PreviousRow` than for the new row (a table keyed by a mutable column rather
  than the primary key), the batch also deletes the old `TKey`. O(changes);
- emits a reset batch built from `state.Value` on the first state, on any other version, and on `IsReset`; the
  collection applies it with `EditDiff`. O(N) work happens only there;
- maps `IsUpToDate` to `IsSynced` and the shape's error to `OnError`.

### 9.2 Fence

`ITxFence<ulong>` delegates to `shape.WaitForTxIdAsync(txid, ct)` with the timeout applied. The fence-ordering rule in
§5 holds because the shape notifies observers before it resolves txid waits, and waiter continuations run
asynchronously. The connector must therefore apply each batch to its collection synchronously
inside `OnNext`, with no `ObserveOn`, scheduler or queue in between; a test pins this down (§12.5).

Txid waits must also resolve from snapshot visibility, not only from change messages: snapshot rows carry no txids, so
a write committed before a shape's snapshot (cold shape, 409 rotation, re-created shape) would otherwise time out and
report a false failure. Requires the `ElectricSql` change in §9.5.

Limitation (documented): a txid resolves only if the write touched a row in the shape. Writes that move a row out of
the shape's `where`, or touch only other tables, never resolve and roll back on timeout; handlers for such writes
should not await the fence.

### 9.3 Shapes and visibility

Each table is registered with one of two `.Shape(...)` overloads; the same registration runs on both hosts.

```csharp
.Shape(ShapeDefinition<Project> shape)                                  // fixed: shared by every scope
.Shape(Func<ClaimsPrincipal, ShapeDefinition<Todo>> shapeFactory)       // user-dependent
```

- **Blazor Server.** The trusted server evaluates `shapeFactory(user)` from the circuit's identity stream (§4.4) and
  acquires the matching collection from the pool, which observes the shape through the singleton `IElectricClient`.
  Electric applies the `where`, so the process only holds rows some active scope may see.
- **WebAssembly.** The tab evaluates the same factory and syncs through the app's auth proxy, which must enforce (or
  overwrite) the same restriction server-side; the browser is not trusted. Including the user's parameters in the
  shape keeps the client-side cache key distinct per identity, so a user switch never reuses the previous user's
  cached shape.
- **One shape per table per scope** (§4.1). Two patterns:
  - *Combined view:* one shape with a compound `where` (`owner_id = $1 OR team_id = ANY($2)`), so a row moving between
    teams stays on one stream (verified: a team change arrives as one `update`). Each user's shape is unique, so
    teammates don't share it. Use `= ANY($n)` with an array-literal parameter for variable-length lists, so the
    `where` text is identical for every user; `ElectricSql` provides `PgArray.Literal(IEnumerable<string?>)` to
    quote elements correctly. Electric 1.8.1 also accepts `IN ($1, $2)`, `IN ('a','b')` and `ANY($1::text[])`.
  - *Shared team view:* register the table at team or workspace scope (`team_id = $1`) when sharing one shape across
    teammates matters more than a unified cross-team list. A user in several teams then uses one table registration
    per scope (for example the selected workspace), never one table merging several shapes.

**Operational notes.**

- *Transport.* On Blazor Server every active user-dependent shape is a live long-poll (or SSE stream) from the server
  to Electric: 1,000 active users × 3 per-user tables is about 3,000 concurrent requests. Use HTTP/2 to Electric
  (TLS with ALPN `h2`, or `h2c` with prior knowledge on a trusted internal network: Electric 1.8.1 serves prior-knowledge
  HTTP/2 but doesn't upgrade from 1.1, so set `DefaultRequestVersion = HttpVersion.Version20` and
  `DefaultVersionPolicy = RequestVersionExact` on the named client) and set
  `SocketsHttpHandler.EnableMultipleHttp2Connections = true`. HTTP/2 servers cap concurrent streams per connection
  (commonly 100–250); with multiple connections enabled .NET opens additional connections as streams fill, so
  thousands of polls run over a handful of sockets instead of thousands of HTTP/1.1 connections. The idle disconnect
  (§4.1) bounds active streams to online users. Requires the `ElectricSql` change in §9.5.
- *Cold shapes.* A shape no one has requested recently costs Electric an initial Postgres snapshot query plus shape-log
  storage, which is standard Electric behavior; a burst of sign-ins becomes a burst of snapshot queries. Tables with
  heavy cross-user overlap should prefer team or tenant shapes.
- *Credentials.* A per-scope header value must never come from a singleton delegate reading scoped state. The browser
  builds shape options inside the scope; the server needs no per-user credentials toward Electric, since it is
  trusted. `RequestValue` factories compare by reference, so per-scope factories also defeat pooling; the registration
  API does not accept them. Pool keys omit credential values (`secret`, `api_secret`, `token`, `access_token`,
  `api_key`, `password`), whether they arrive in `Params` or the URL query string; other query values appear only as
  a truncated SHA-256. Two shapes that differ only by a credential therefore share one collection. Put identity in
  `where` / `whereParams`. A proxy that shows each user a different slice by a per-user token would pool those users
  together, and each would see the other's rows. The prerender seed embeds the key, so a raw secret in it would also
  land in WebAssembly HTML.

### 9.4 Registration

```csharp
builder.Services.AddLiveSet()
    .AddElectricTable<Project, Guid>(project => project.Id, t => t
        .Shape(new ShapeDefinition<Project>("projects", AppJson.Default.Project)))                // fixed, shared
    .AddElectricTable<Todo, Guid>(todo => todo.Id, t => t
        .Shape(user => ShapeDefinition.ForTable(
            "todos", where: "owner_id = $1", whereParams: [user.GetUserId().ToString()], AppJson.Default.Todo))
        .OnUpdate(async ctx =>
        {
            var result = await api.SetDone(ctx.Key, ctx.Modified.Done);                         // persist the intent
            await ctx.WaitForTxAsync(result.TxId);
        }));
```

`.VisibleWhen((user, row) => …)` adds the optional in-memory restriction (§4.3) to either overload.

Each registration adds a scoped `ILiveTable<TRow, TKey>` and either a singleton `ILiveCollection<TRow, TKey>` (fixed
shape) or a singleton `ILiveCollectionSource<TRow, TKey>` (user-dependent shape) (§4.2). An app can group tables in a
typed scoped context class (`AppDb.Todos`, `AppDb.Projects`). The host is detected at registration
(`OperatingSystem.IsBrowser()`), overridable for tests; it only selects where the identity stream comes from and
whether the Electric base URL is the proxy.

### 9.5 `ElectricSql` changes

Done (2026-12-05), with tests in `tests/ElectricSql.Tests/LiveSetPrepTests.cs` and the live Docker test:

- **Seeded shapes.** `Shape<TRow>.CreateSeed()` returns a `ShapeSeed<TRow>` (handle, offset, rows) once the shape is
  up to date; `IElectricClient.GetShape(options, typeInfo, seed)` starts a new cached stream from it, so the shape
  begins with the seed's rows and catches up from its offset. If a stream is already cached for the options, the seed
  is ignored. An expired handle gets a 409 and a normal refetch, which replaces the seeded rows. Full-log shapes only.
  Used by §8.3 resume.
- **HTTP version.** Every request `ShapeStream` sends (including prefetch and snapshot requests) carries the
  `HttpClient`'s `DefaultRequestVersion` and `DefaultVersionPolicy`. Verified live over h2c with prior knowledge.
- **Snapshot evidence for txid waits.** A shape's `snapshot-end` (`xmin`/`xmax`/`xip_list`) commits with its batch as
  evidence: waiters whose txid is visible in it resolve, and later waits check the last 8 snapshots. Subset snapshots
  (`RequestSnapshotAsync`) don't count, since they cover only their subset. Must-refetch clears the evidence until the
  new shape's snapshot arrives. Verified live: a write committed before the shape existed resolves its wait.
- **`PgArray.Literal`** lives in `ElectricSql` (it is useful without LiveSet): every element is double-quoted with `\`
  and `"` escaped, so `NULL`, `""`, whitespace, braces and commas stay literal; a `null` element is SQL `NULL`; an
  empty sequence is `{}`.

Not needed: a pool eviction signal. The pool drops a collection as soon as its lease count reaches zero. The client
keeps the `Shape` (with its rows) cached for its idle window, so re-acquiring rebuilds from the shape's current rows
without a network fetch.

`ElectricSql.Blazor` is unchanged; its future is open (§11).

### 9.6 Local sources (`LiveSet`, `LiveSet.BrowserStorage`)

TanStack DB's `localOnlyCollectionOptions` and `localStorageCollectionOptions` are connectors like any other; so are
LiveSet's.

- **`.Local(initialData)`** (core): a scoped source over rows held in memory. It sets the table's insert, update and
  delete handlers, which apply the change to the local rows and publish it as the synced batch, so the overlay hands off
  with no fence. An update applies its own `change` to the stored row (not `Modified`, which folds in other pending
  updates that may still roll back). The rows belong to the scope: a collection's source never ends them, only the
  scope's end does. An insert of an existing key or an update of a missing key fails the transaction; deleting a missing
  key succeeds. A write costs O(changed rows): changes are staged over the committed rows (no copy) and committed after
  the handler's save, in TanStack DB's order (save first, then the synced write). Once attached, a local table stays
  attached for the rest of its scope even when nothing observes it, so a write to an unobserved table doesn't reload
  every row.
- **`.Local(services => ILocalStore<TRow>)`** (core): the same, backed by a store. `LoadAsync` runs when the table is
  first used in the scope (the table reports not-synced until it completes; a failure becomes the table's `Error`).
  `SaveAsync(rows)` runs after each mutation, serialized; it receives the rows as they will be after the change (a view
  over the committed rows, not a copy). The change is committed and published only after the save succeeds, and a failed
  save rolls the mutation back.
- **`.LocalStorage(key, typeInfo)` / `.SessionStorage(key, typeInfo)`** (`LiveSet.BrowserStorage`): an `ILocalStore`
  over JS interop. One storage key holds a JSON object of row key → row, written with the required
  `JsonTypeInfo<TRow>`; row keys must format to unique property names (an optional key format covers types without a
  useful `ToString()`). Nothing unreadable is discarded: bad rows, and rows whose key doesn't format to the property
  name they are stored under, are kept verbatim and not loaded; only the first occurrence of a repeated name counts; a
  value that is unreadable or repeats a name is copied to `"{key}.unreadable"`. Browser storage can't be read while prerendering, so pages using it render without
  prerendering or show a loading state. On Blazor Server the value crosses SignalR, so tables over 32 KB need a larger
  `MaximumReceiveMessageSize`. Each save rewrites the key. For `localStorage`, other tabs' writes arrive through the
  `storage` event: the key is read again and the difference applied as synced rows, so the next save includes them.
  Two tabs saving at nearly the same moment still race (the later save wins, and both tabs then show it).
- **`.IndexedDB(database, typeInfo)`** (`LiveSet.BrowserStorage`, TanStack DB's `indexedDBCollectionOptions`): one
  IndexedDB database per table, one record per row (a plain object, keyed by the row key's name). It implements
  `IIncrementalLocalStore`, so each mutation writes only its rows, in one IndexedDB transaction, and an aborted write is
  undone the same way. After a write it posts the changed names on a `BroadcastChannel`; other tabs read only those
  records. Unreadable records are skipped and left in place. The JS ships as a static web asset
  (`_content/LiveSet.BrowserStorage/liveset-browser-storage.js`). Without it (prerendering, tests) `localStorage` and
  `sessionStorage` tables work without cross-tab sync; IndexedDB tables fail to load, since their reads and writes go
  through it. Each IndexedDB record holds the row's JSON text as written, so numbers beyond 2^53 survive a reload.
  A watched store reads only once its listener is installed (or failed to install), so a write from another tab is
  either in the first read or reported after it.
- **Store extension points.** `IIncrementalLocalStore<TRow, TKey>.ApplyAsync(upserts, deletes)` replaces
  `SaveAsync` (and the full-save revert) for stores that can write rows individually.
  `IWatchableLocalStore<TRow, TKey>.Watch(changed)` reports changes made elsewhere. It starts before the load. The
  local source runs the returned `LocalStoreChangeReader` under its write lock, so a remote change never interleaves
  with a local save. It diffs the rows read against the committed rows (by `Equals`) and publishes the difference as
  synced data. Pending optimistic changes stay on top, and their handlers later apply to the new rows. A complete
  read (`IsComplete`) also deletes rows it doesn't contain.

### 9.7 Fetch / HTTP pull sources (`LiveSet`)

TanStack DB's `queryCollectionOptions` is covered in core `LiveSet` by `.Fetch(...)`:

- **Fixed and user-partitioned pull sources:** `.Fetch((sp, ct) => ...)` and `.Fetch(keyForUser, (sp, user, ct) => ...)`
  pull full snapshots from any async delegate (such as `HttpClient.GetFromJsonAsync`), apply updates atomically through
  `EditDiff` using the table's row comparer, and optionally poll while active subscribers exist via
  `LiveFetchOptions.PollEvery(interval)` (driven by `TimeProvider`).
- **Scoping:** Defaults to `ServiceLifetime.Singleton` (pooled across scopes by key, creating a fresh `AsyncServiceScope`
  per fetch invocation so scoped `HttpClient` / auth handlers resolve cleanly), or `ServiceLifetime.Scoped` when desired.
- **Refetch fence & prerender revalidation:** `await ctx.RefetchAsync()` inside mutation/batch/transaction handlers (and
  `await table.RefreshAsync()` from components) triggers a fresh fetch started at or after a monotonic sequence token
  (`LiveFetchRefresh` via `ITxFence<LiveFetchRefresh>`) and completes after the post-write snapshot is applied. When
  seeded from prerendering (`RevalidateSeed = true`), seeded rows render immediately (`IsSynced = true`) while a
  background revalidation fetch runs.

## 10. Non-goals for v1

- Deferred manual staging (`tx.commit()` decoupled from `Execute` / `Batch`).
- On-demand subset sync (`RequestSnapshotAsync` pushdown).
- SQLite WASM local persistence, and pending mutations that survive a reload (a durable outbox).
- Browser visibility pausing in `LiveSet.Blazor` (`ElectricSql.Blazor`'s `BrowserVisibility` and `ElectricSql`'s
  `IRuntimeVisibility` hook remain available).
- Merging several sources into one table (§4.1).

## 11. `ElectricSql.Blazor`

`ElectricSql.Blazor` stays in the repository, unchanged, while LiveSet is built. Two outcomes are open, to decide once
`LiveSet.Blazor` and the connector exist:

- **Remove it.** Apps use `LiveSet.Blazor` with the Electric connector directly.
- **Rebuild it on top of LiveSet.** Keep the package as a thin Electric-flavoured layer (`ShapeView`, `ObserveShape`
  conveniences, `BrowserVisibility`) that wires `LiveSet.Blazor` and `LiveSet.ElectricSql` together.

Either way, `LiveSet.Blazor` ports (copies, without removing) call-site keyed hooks, the dispatcher fast path and
circuit-loss handling from `LiveValue`, and the deferred first-render wait used by `ShapeView` (as the `waitFor`
overload's `IsLoading`). Moving the dashboard (`src/Landbridge.Dashboard`) from `ObservableView` / `ObserveShape` to
LiveSet tables and `UseLiveQuery` is optional and waits for that decision.

## 12. Verification

1. **Electric protocol verification** (verified against `ElectricSql` and live Electric 1.8.1): delta extraction, fence ordering, `where` forms
   and transport, folded into
   §5, §9.1–§9.3 and §9.5.
2. **Unit tests (`LiveSet.Tests`).**
   - `InMemoryLiveSync` → table → `Filter(ReactiveVar)` + `RightJoinMany`/`TransformMany` (parent late, rename, delete, several children) + sort.
   - Unprojected column update emits 0 downstream changes.
   - Handoff: `Connect()` emits 0 changes when synced equals optimistic; `ConnectWithMetadata()` flips `IsOptimistic`.
   - Stacked transactions on one key; failure rolls back only its own entry and replays the survivors (the §6.3
     example); fence timeout rolls back; an upstream change to an untouched column shows through a pending update.
   - `VisibleWhen`: `Lookup`/`Update`/`Delete`/`Insert` against an invisible row behave as a missing key and never
     reach a handler.
   - Identity: an equal shape after a token refresh changes nothing; a different shape switches collections via
     `EditDiff` with no empty intermediate state and fails pending transactions with `LiveIdentityChangedException`.
   - Pool: two scopes with equal source keys share one collection (reference count 2) with independent overlays;
     different keys get different collections and never observe each other's rows or overlays; disposing the last
     scope drops the count to 0 and stops the source; a lease pins the collection until disposed and an `Acquire`
     without subscriptions or a lease does not.
   - Singleton access: `ILiveCollection`/leases expose no mutation API and are unaffected by any scope's overlay; a
     singleton depending on `ILiveTable` fails DI scope validation.
   - Reset with unchanged rows (fresh instances) emits no updates; reset applies via `EditDiff` with no empty
     intermediate state.
   - Empty table `IsSynced` false → true notifies.
3. **Oracle fuzz suite.** A naive reference model (dictionaries plus LINQ `Where`/`Join`/`OrderBy`/`Select` from scratch
   every step) implementing §6.3 exactly. 100+ seeds × 200 operations interleaving upserts, deletes, resets,
   `ReactiveVar` changes, identity switches between sources, stacked mutations on one key, out-of-order fence
   completions, handler failures and timeouts. After every step, the materialized output must `SequenceEqual` the
   model's. Seeds are logged for replay.
4. **Blazor tests (`LiveSet.Blazor.Tests`, bUnit, net10.0).**
   - Render counts: filtered-out or unprojected change → 0 renders; visible change → 1; empty table synced → 1.
   - `waitFor`: `IsLoading` clears when an empty table syncs.
   - Concurrent background updates during rendering: no `Collection was modified`.
   - Disposal releases all subscriptions synchronously.
   - Prerender seed round trip, with and without a matching source key.
5. **Electric connector tests.** Against `FakeElectric` fixtures: initial snapshot, partial updates, up-to-date, 409
   rotation, version gap, a key changed several times in one version (collapsed correctly), re-subscription to a
   re-created shape, fence ordering and timeout, a txid resolved by snapshot visibility (write committed before the
   snapshot, and before a 409), pool sharing by equal `ShapeStreamOptions`, re-acquiring a released collection from the cached shape,
   identity isolation (two users, two shapes, neither ever observes the other's rows through `Connect()`, `Lookup`,
   mutations, optimistic or seeded paths), and requests sent with the client's configured HTTP version. One live test
   against the Docker Electric container.
6. **AOT.** `tests/LiveSet.AotCheck`: a Native AOT publish of a console app using all three packages (everything but
   prerender seeding, which is marked as requiring dynamic code, §8.3), failing on any IL2xxx/IL3xxx warning. Passes;
   the binary runs.
7. **Sample.** Todos + Projects page: a fixed `Projects` shape, a per-user `Todos` shape, `Filter(search)`,
   the §7.3 join, `ConnectWithMetadata()` for pending styling, txid-fenced mutations, running on both hosts.

## 13. Resolved items

- **Name.** `LiveSet`, `LiveSet.Blazor` and `LiveSet.ElectricSql` have no packages on nuget.org (checked 2026-12-05);
  nothing in search uses the name. Reserving the `LiveSet` ID prefix on nuget.org at first publish is recommended.
- **System.Reactive floor.** 7.0.0 (unbundles legacy Windows desktop framework references for clean Native AOT and self-contained builds; compatible with DynamicData 9.5.0's >= 6.1.0 floor).
  Verified on 7.0.0 (§3).
- **Comparers.** Per table for the table (§7.1) and per query for projected views (§8.1).
- **Visibility model (v4).** Shape-keyed collection pool instead of an in-memory partition router; `VisibleWhen` as the
  fallback; one shape per table per scope.
