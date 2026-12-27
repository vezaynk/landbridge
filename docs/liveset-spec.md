# LiveSet: Architecture & Implementation Specification

Status: v1. Settled items are listed in §13.

## 1. Vision

`LiveSet` is a reactive, in-memory relational state layer for .NET and Blazor, modelled on TanStack DB and built on
`DynamicData` and `System.Reactive`. It keeps normalized tables in sync with an external source, lets components run
incremental relational queries over them with the full DynamicData operator set, applies optimistic mutations with
TanStack DB's semantics, and re-renders a component only when the final output of its query changes.

The first sync source is the `ElectricSql` package in this repository. Apps use `LiveSet.Blazor` with `LiveSet.ElectricSql`
directly (`ElectricSql.Blazor` was retired; §11).

## 2. Principles

1. **Sync-agnostic core.** The core knows nothing about HTTP, Postgres or Electric. Sources plug in through a small
   delta contract (§5).
2. **Plain DynamicData and Rx.** Tables expose `IObservable<IChangeSet<TRow, TKey>>`. No query DSL, no wrapper types.
   LiveSet adds extension methods only where DynamicData has a real gap, and documents the DynamicData pattern
   everywhere else (joins: §7.3).
3. **Tables belong to a scope; sources decide what to share.** Each scope (a Blazor Server circuit, a WebAssembly app,
   a test scope) holds its own rows, overlay and queries, as each browser tab does in TanStack DB. A table creates its
   source and folds its batches; sharing between scopes is the source's business, since only it knows what can be
   shared (the Electric client shares one stream and materialized shape per shape across circuits) (§4).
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
| `LiveSet` | `DynamicData` (>= 9.5.0), `System.Reactive` (>= 7.0.0) | Sync contracts, `LiveTable`, optimistic transactions, status, `ReactiveVar<T>`, query extensions, `InMemoryLiveSync` |
| `LiveSet.Blazor` | `LiveSet`, `Microsoft.AspNetCore.Components` (10.0) | `LiveComponentBase`, `LiveBinder`, `LiveQuery`, `LiveValue`, status observation, identity stream, prerender seeding |
| `LiveSet.ElectricSql` | `LiveSet`, `ElectricSql`, `Microsoft.JSInterop` (10.0) | Electric connector, `ITxFence<ulong>`, DI registration, `BrowserVisibility` (WebAssembly) |
| `LiveSet.BrowserStorage` | `LiveSet`, `Microsoft.JSInterop` (10.0) | Local tables persisted in `localStorage`, `sessionStorage`, or IndexedDB (§9.6) |
| `LiveSet.Fetch` | `LiveSet` | Pull snapshots from an async delegate, polling, refetch after mutations (§9.7) |
| `LiveSet.Postgrest` | `LiveSet.Fetch`, `Microsoft.Extensions.Http` (10.0) | Reads, subsets and writes through a PostgREST API (§9.9) |
| `LiveSet.Supabase` | `LiveSet.Postgrest` | PostgREST as in §9.9, kept live by Realtime `postgres_changes` (§9.8) |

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
   created and owned by the table                         per circuit / per tab (scoped)
 ┌──────────────┐  SyncBatch  ┌───────────────────────────────────────────────────────┐
 │ ILiveSync    │ ──────────▶ │ LiveTable                                             │
 │ (one shape)  │ (posted to  │  synced rows (the batches, folded)                    │
 └──────────────┘  the scope) │  (optional VisibleWhen predicate)                     │
        ▲                     │  + optimistic overlay (§6) = effective rows ──▶ Connect() │
        │ ITxFence            └───────────────────────────────────────────────────────┘
        └──────────────────────────────────────── transactions await the fence ──┘
```

### 4.1 Sources

- **A table owns its source.** When it connects, a table asks its `ILiveSourceFactory` to create the source for the
  current user's `LiveSourceRef`, subscribes to its `SyncBatch`es and folds them into its own synced rows, keeping only
  rows that changed by the table's comparer. A reset is one diff. When the table detaches, it disposes the source.
  Rows are immutable records, held by reference.
- **The factory is per scope.** `Source(factory)` builds the factory from the scope's services, so a table and its
  source belong to one scope: in WebAssembly the app has one scope, on Server each circuit does. A local source
  belongs to its scope (§9.6).
- **Sharing is the source's.** LiveSet doesn't pool anything across scopes. A source shares what it can behind the
  scenes: the Electric client caches one stream and one materialized shape per distinct `ShapeStreamOptions`, so every
  circuit that reads a shape shares one HTTP connection and one set of rows, and a circuit that connects later
  subscribes to the cached shape without a new request:
  - a shared shape (`table = projects`) → one stream for the whole process;
  - a team shape (`team_id = $1`) → one stream per active team, shared by its members' circuits;
  - a per-user shape (`owner_id = $1`) → one stream per active user, shared by that user's tabs and circuits.

  Users, teams or tenants with no active scope hold no subscription, and the client's idle policy drops the shape.
  A connector without its own cache uses `LiveSourceSharing.ByKey<TRow, TKey>()`. It shares one upstream per source
  key, reference-counted, and a scope that connects later gets the current rows. Each table still keeps its own synced
  copy. The last scope to detach disposes the upstream. Fetch uses it (§9.7). Local and IndexedDB do not.
- **Lifetime.** A table keeps its source while it is in use: while anything subscribes to one of its observables or a
  transaction is in flight. Observing it again creates a fresh source. The Electric connector's idle policy then
  disconnects a shape no table reads and later evicts it (`ElectricClientOptions.Cache`: 30 s / 10 min).
- **Errors.** A source error or completion is posted to the scope the same way as a batch. The table keeps its rows
  and sets `Error` (completion leaves `Error` unset and `IsSynced` false). A batch that fails to apply, because the
  comparer or key selector throws, fails that source the same way.
- **Invariant: one table, one source, one shape.** A scoped `LiveTable` reads from exactly one source at a time;
  LiveSet never merges several sources into one table. Merging would deliver a row that moves between sources as a
  remove from one and an add from another (a flash, or a lost row if the add lands first). When a user's view of a
  table spans several owners, express it as one shape (§9.3).

### 4.2 `LiveTable` and injection

- **`ILiveTable<TRow, TKey>` (scoped):** for components and per-request code. Its effective view is its current
  source's rows, restricted by the optional `VisibleWhen` predicate (§4.3), with this scope's optimistic overlay (§6) on
  top. Per-scope memory is the synced rows, the overlay, and the reference indexes that DynamicData operators keep.
  When multiple tables share the same `(TRow, TKey)` contract (such as a dynamic catalog table and an operational entity
  table, or multiple `.Local()` draft tables), register named tables with `AddTable<TRow, TKey>(name, keySelector, configure)`:
  each is registered as a keyed scoped `ILiveTable<TRow, TKey>` (`[FromKeyedServices(name)]`), exposes `table.Name`,
  disambiguates SSR prerender seed keys automatically, and resolves in multi-table transactions via
  `ILiveTransactionBuilder.Table<TRow, TKey>(name)`.
- **Singleton code** (hosted services, background jobs, cross-user aggregates) reads the source directly (for Electric,
  `IElectricClient.GetShape(...)`), or creates a DI scope and resolves the table there. A singleton service must not
  take an `ILiveTable` dependency; DI scope validation rejects that as a captive dependency. Reading a shape from the
  client bypasses `VisibleWhen` and must never render a user's view.

### 4.3 Visibility

Visibility comes from the source: the shape or store a request resolves to (§4.4) syncs only what that context may
see. For Electric that partition is enforced on the server and by the app's auth proxy in the browser. The server
partition (the source's `where` / the request) is the access control.

`VisibleWhen((context, row) => bool)` is defence in depth, not access control. It only filters rows already on the
client, including optimistic rows: rules a shape's `where` can't express, or a narrowing of a shared shape. It applies
to every way of reaching a row, not only `Connect()`: `TryGet` returns `false` for an invisible row;
`Update`/`Delete` throw `KeyNotFoundException` (`TryDelete` returns `false`) before any optimistic change or handler runs; `Insert` of a row the
context couldn't see is rejected the same way. Each scope filters its whole table: O(N) on connect and every write
evaluated per scope.

A context value that only `VisibleWhen` reads (the factory returns an equal source ref) refilters the current rows as
one diff. It does not switch sources and does not fail pending transactions.

### 4.4 Context

A scope's context is the current user plus the values the app registered with `WithContext` (a workspace, tenant, or
locale). `ILiveContext.Context` replays the current `LiveContext` once the user and every context value have emitted,
then emits when any of them changes. Until that first full context, it emits nothing, and tables never block on it
during DI resolution. `AddBlazor` supplies the user from `AuthenticationStateProvider`
(`AuthenticationStateLiveUser`); the core's default user is one anonymous principal. With no `WithContext` bindings
that is one context per principal.

- Until the first context, a table with a request-dependent source or a `VisibleWhen` predicate is empty and
  `IsSynced = false`.
- On each new context the table re-resolves its source (`Resolve(LiveSourceRequest)`):
  - **Equal source ref** (a token refresh, or a context value the factory does not read): no source switch.
    `VisibleWhen` is re-evaluated and applied as one diff, if it changed. Pending transactions stay.
  - **Different source ref** (sign-in, sign-out, a different user, a workspace, tenant, or locale the factory includes
    in the key): the table disposes its old source, creates the new one, reconciles its visible rows as one diff
    (old rows → new rows, no empty flash), and fails every pending single-table transaction with
    `LiveContextChangedException`, so no optimistic change survives into another context's view.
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
    // OnError means the source stopped; the table surfaces it as Error. Rows stay.
    IObservable<SyncBatch<TRow, TKey>> Batches { get; }
}

public interface ITxFence<in TTxToken>
{
    // Completes after the batch containing the token has been delivered (and so posted to every reading table's gate).
    Task WaitForTxAsync(TTxToken token, TimeSpan timeout, CancellationToken cancellationToken = default);
}

public interface ILiveSubsetLoader<TRow, TKey> where TRow : notnull where TKey : notnull
{
    // Subscribes to a normalized query subset (Where, OrderBy, Limit, Offset) for OnDemand and Progressive sync modes.
    IDisposable SubscribeSubset(LiveSubset subset, Action<IReadOnlyList<TRow>> onSnapshot, Action<Exception> onError);
}
```

Rules:

- **Reset is atomic.** A table applies an `IsReset` batch as a diff against its synced rows, so subscribers see only
  the rows that actually changed, never a clear-then-refill. It compares with the table's row comparer (§7.1): a reset
  delivers freshly deserialized instances for unchanged rows, and only structural comparison keeps them from surfacing
  as updates. The collection-member caveat in §7.1 applies with more force here: without a suitable comparer, every row
  with an array or `jsonb` member updates on every reset.
- **Fence ordering.** `WaitForTxAsync` must complete *after* the batch carrying the token was delivered. The table posts
  each batch to its scope's gate (§8.2) when it is delivered, and entering the gate runs posted work first, so the
  handler continuation that follows the fence always sees the batch applied. This is what makes the optimistic handoff
  glitch-free (§6.4). Connectors guarantee the delivery order.
- **Timeout.** A fence wait that exceeds `timeout` throws `TimeoutException`. Default 15 s (TanStack's default),
  configurable per table.
- **A terminated source.** A fence wait on a source that has errored or completed attaches a fresh source once and
  waits on that. The ref does not change. If the fresh source also fails, the wait fails with that error and the
  table's `Error` shows it. Rows already delivered stay when that fresh source ends before a snapshot. The wait does
  not try again. This is how a pull source refetches after a failed load (§9.7); it is the same for every connector.
- **`InMemoryLiveSync<TRow, TKey>`** ships in the core: tests and samples seed rows, push upserts/deletes, trigger
  resets, flip `IsSynced`, fail the stream, and complete fence tokens deterministically. It also implements
  `ITxFence<long>`. An `InMemoryLiveSource` keyed by an arbitrary value lets tests exercise a shared upstream and
  identity switches without Electric.

## 6. Tables and optimistic mutations (`LiveSet`)

Transaction ordering, rollback scope and the handoff follow TanStack DB (`@tanstack/db` 1.0 RC, `transactions.ts` and
`collection/state.ts`); how an overlaid row is computed deliberately differs (§6.3).

### 6.1 Status

`LiveTable` exposes:

- `bool IsSynced` / `IObservable<bool> IsSyncedChanged`
- `Exception? Error` / `IObservable<Exception?> ErrorChanged`
- `int PendingCount` / `IObservable<int> PendingCountChanged`, and `IObservable<IReadOnlySet<TKey>> PendingKeys`
- `string? SourceKey`, the partition the current context resolved, for seeing why two scopes share or don't

Status changes notify even when no rows change (an empty table becoming synced must clear a loading state). All status
observables replay their current value on subscribe and emit only on change. A table's status follows its current
source, and resets to not synced while it switches sources (§4.4).

### 6.2 Transactions

```csharp
public interface ILiveTable<TRow, TKey> where TKey : notnull
{
    IObservable<IChangeSet<TRow, TKey>> Connect();
    IObservable<IChangeSet<LiveItem<TRow>, TKey>> ConnectWithMetadata();
    bool TryGet(TKey key, out TRow row);

    LiveTransaction Insert(TRow row);
    LiveTransaction Upsert(TRow row);                            // replaces the whole row, or adds it
    LiveTransaction Update(TKey key, Func<TRow, TRow> change);   // must be pure (§6.3)
    LiveTransaction Delete(TKey key);
    bool TryDelete(TKey key, [NotNullWhen(true)] out LiveTransaction? transaction); // false: no such row shows in this scope
}

public readonly record struct LiveItem<TRow>(TRow Value, bool IsOptimistic);
```

- **Persistence handlers** are configured on the table (`OnInsert`, `OnUpdate`, `OnDelete`, `OnUpsert`), as in TanStack, which has no upsert. A handler
  receives a `MutationContext<TRow, TKey>` with the key, `Original` (the effective row the mutation was made against),
  `Modified` (the result at that moment) and the table's fence, performs the write and, when the source supports it,
  awaits the fence itself: `await ctx.WaitForTxAsync(result.TxId)`. A handler, or the `persist` of `Batch`, that returns the id
  as a `ulong` or `ulong?` gets the same wait (`null`: nothing to wait for; not in callbacks that can span tables, where an id
  doesn't say which table to wait on); any other result is ignored, since it may be a
  row count. Returning without either drops the optimistic row
  as soon as the handler completes (documented, same as TanStack).
- **Missing handlers throw.** As in TanStack DB (`MissingInsertHandlerError` / `MissingUpdateHandlerError` /
  `MissingDeleteHandlerError`), a direct `Insert`, `Update`, `Delete`, `TryDelete` or `Upsert` on a table without the matching handler throws
  `LiveMissingHandlerException` synchronously, before any optimistic change and before the key is checked; otherwise the
  change would show and then silently revert. The check is per operation (a table with only `OnUpdate` accepts updates).
  `Batch` and `ILiveTransactions.Execute` without a `persist` callback (TanStack's transactions require a `mutationFn`)
  throw the same way when a staged mutation's table has no `OnBatch`, isn't a local table, and has no handler for that
  mutation's kind. Local tables (§9.6) always provide their handlers, for upserts too.
  An upsert never falls back to `OnInsert` or `OnUpdate`. Its overlay is an insert's: the whole row.
- **Persist the intent, not the row.** Because updates stack (§6.3), `Modified` can include another pending
  transaction's change that later fails. Handlers write only the fields their own mutation changes (for example
  `api.SetDone(ctx.Key, ctx.Row.Done)`), never `Modified` as a whole row. Documented prominently; a
  source-generated change diff that makes this automatic is a v1.1 candidate.
- **Atomic batches, multi-table transactions, and actions.** `table.Batch(mutate, persist = null)` stages one or more
  mutations on a table as a single atomic `LiveTransaction`, persisted with `persist` when supplied, otherwise `OnBatch`
  (which `.Local()` and browser-storage tables wire to one store save followed by publish); when `OnBatch` is absent, a
  single staged mutation falls back to `OnInsert` / `OnUpdate` / `OnDelete` / `OnUpsert`, whereas staging multiple mutations with only
  item handlers throws `InvalidOperationException` synchronously (since item handlers cannot roll back an earlier write).
  `ILiveTransactions.Execute(mutate, persist = null)` stages mutations atomically across one or more tables and rolls
  every touched table back together on failure or context switch: when `persist` is `null`, a single mutated table uses
  that table's batch persistence path, multiple mutated built-in local tables commit via two-phase local prepare / save /
  publish, and multi-table mutations over non-local handlers require `persist` (staging multiple mutations on one table
  without `OnBatch` or `persist` likewise throws `InvalidOperationException`).
  `AddLiveSet().AddAction<TInput>(mutate, persist)` registers a reusable domain command as a `LiveAction<TInput>` (`Invoke` / `ExecuteAsync`).
- **`LiveTransaction`** has `State` (`Pending`, `Persisting`, `Completed`, `Failed`), `Error` (the handler's exception,
  or `LiveDraftRolledBackException` when a manual draft is rolled back) and an id. It can be awaited, which throws
  `Error`; `AsTask()` is the same wait as a `Task`. Standard
  mutations auto-commit: `Insert`/`Upsert`/`Update`/`Delete`/`TryDelete`, `Batch`, `ILiveTransactions.Execute`, and `LiveAction` apply their
  optimistic changes atomically and enter `Persisting` immediately.
- **Manual draft transactions (`BeginDraft` / `LiveDraftTransaction`).** `ILiveTransactions.BeginDraft(persist = null)`
  mirrors TanStack DB's `createTransaction({ autoCommit: false })`. Each `draft.Mutate(Action<ILiveTransactionBuilder>)`
  stages an optimistic step in `LiveTransactionState.Pending` (visible immediately across queries, joins, indexes, and
  `ConnectWithMetadata()` in the current scope while isolated from other scopes); a synchronous validation error in a
  later `Mutate` unwinds only that step while keeping earlier steps intact. `draft.Commit(persist = null)` /
  `draft.CommitAsync(persist = null)` transitions all staged steps and `draft.Transaction` to `Persisting`, clears
  intra-draft superseding-delete tombstones, and persists atomically via `persist`, single-table default handlers, or
  two-phase local commit. `draft.Rollback()` (and `draft.Dispose()` while still `Pending`) reverts all steps in reverse
  sequence order and fails `draft.Transaction` with `LiveDraftRolledBackException : OperationCanceledException`.

### 6.3 Overlay rules

TanStack overlays a stored full row; LiveSet overlays what each pending mutation changed, so other columns stay live and
a rollback in the middle of a stack is exact.

- **Stored intent.** An insert stores its row; an update runs its `change` lambda once and stores the properties it
  changed with their new values (its *patch*), plus the lambda for the rollback below; a delete stores a tombstone. Each
  also records `Modified` at creation time for the handler (§6.2).
- **Recompute.** The effective row for a key with active transactions is computed from the synced row (or none) by
  applying the active transactions in order (creation time, then sequence number):
  - insert → its row (replacing whatever is there);
  - update → `current` with its patch; skipped if there is no current row (the row was deleted upstream or by an earlier
    tombstone);
  - delete → no row. If it was made while an insert of the row was still being saved, it hides the row until the source
    reports the removal, as the insert's row can arrive after the delete ends. On a local table it ends with its write: the
    stored rows are there by then, and every scope shows the same ones.

  A key is recomputed whenever its synced row changes or a transaction on it is added, completes or fails, and the
  result is published only if it differs (row comparer).
- **Consequence.** Synced changes to columns a pending update doesn't touch become visible immediately (TanStack hides
  them until the overlay drops). A synced row that already contains the update looks the same as one that doesn't, so
  LiveSet never has to guess which it is: a relative update (`Value + 1`) can't be applied twice. A concurrent change to a
  column the update did touch stays hidden until the transaction ends. Setting a column to the value it already has is
  not a change.
- **Rows a patch can't express.** If setting properties on the row before doesn't give the row after (get-only values,
  private fields, scalar rows), the update has no patch and every recompute runs `change(current)`.
- **Example.** Synced `{ Title = "A", Done = false }`; Tx1 sets `Done = true`; Tx2 sets `Title = "B"`; Tx1 fails. The
  overlay keeps only Tx2 over the synced row: `{ Title = "B", Done = false }`.
- **Rollback.** When a transaction fails (handler throws, fence times out, the resolved source changes), it is removed, and so is
  every other transaction still in `Pending` state that touches any of its keys (one level, no cascade); when a step of a
  `LiveDraftTransaction` is cascaded this way, the draft coordinator rolls back all sibling steps of that draft across
  every touched table so a draft never tears partially. The updates made after it on the same key are made again as if
  it had never been: each lambda runs on the synced row as it was when that update was made, with the other mutations then
  pending over it, and that gives its new patch. (The synced row of now may already contain the update.)
  Affected keys are then recomputed.
- **Stacking.** Several transactions on one key coexist; each drops independently when it completes or fails. One that
  completes before an earlier one keeps its values for the columns both changed until the earlier one ends too, so the
  older value doesn't come back. (Without a patch, that holds for changes that set a value; one that adds to it can't be told from the
  synced row that has it.)

### 6.4 Handoff

When a transaction completes, it is removed and each affected key is recomputed (§6.3) in one `SourceCache` edit.
Because the fence completes only after the synced batch has been applied, the recomputed value is already the synced
one:

- If the synced row equals the optimistic row (`EqualityComparer<TRow>.Default`, or the table's comparer), `Connect()`
  emits nothing for that key; `ConnectWithMetadata()` emits one update flipping `IsOptimistic` to `false`.
- Otherwise `Connect()` emits a single update to the synced value.

Overlays are per scope: two circuits of the same user share a stream (through the source) but neither rows nor pending changes.

### 6.5 Paced mutations

`ILiveTransactions.CreatePacedMutations(onMutate, persist, strategy)` mirrors TanStack DB's `createPacedMutations`
(`LiveBinder.PacedMutations` / `LiveComponentBase.PacedMutations` mirror `usePacedMutations`, disposed with the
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
complete or fail, and roll back, together. Calls apply, sequence and merge in the order they are made; a call's changes
apply when its `onMutate` returns, so a call made from inside `onMutate` applies before the call around it. With debounce
and throttle it joins that call's run (one persist, its mutations first, on the leading edge if that call leads); in a
queue it is its own item, queued ahead of that call and persisted before it in either order (LIFO still takes newer
unrelated items first). A call that fails to stage applies nothing and changes no pacing
state: it opens no burst, window or queue slot, doesn't restart a quiet period, and doesn't take back a run queued
behind an in-flight persist. If its `onMutate` made nested calls before throwing, they fail and roll back with it.
Persists never
overlap: a call made while one is in flight joins the next run, which starts after it settles, and a run keeps taking
calls until its persist starts (debounce restarts its quiet period). Throttle and queue start persists at least `wait`
apart; debounce starts as soon as the previous persist settled. A dropped call returns a failed transaction (`LivePacedCallDroppedException`)
without applying anything; a validation error throws, as with `Execute`. Disposing persists what is pending and rejects
new calls, and a run waiting out the gap starts at once; timers run on the scope's `TimeProvider`.

## 7. Query extensions (`LiveSet`)

### 7.1 `DistinctRecords`

```csharp
public static IObservable<IChangeSet<T, TKey>> DistinctRecords<T, TKey>(
    this IObservable<IChangeSet<T, TKey>> source, IEqualityComparer<T>? comparer = null)
    => source.IgnoreUpdateWhen((current, previous) => (comparer ?? EqualityComparer<T>.Default).Equals(current, previous));
```

Applied inside `LiveTable.Connect()` (so every pipeline benefits, not only Blazor) and again by `LiveQuery` after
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

### 7.3 LINQ operators, `Filter` vs `Where`, `LiveTableQuery`, `LiveStream`, `LiveOrder` and Joins

`LiveStream<T, TKey>` wraps `IObservable<IChangeSet<T, TKey>>` while carrying `IReadOnlyList<ILiveStatus> Sources` (and optional `IComparer<T>? Order`) across
query operators so `LiveQuery` automatically infers which tables or subset loads govern loading, error status, and ordering.

`LiveStream.ToListAsync(ct)` and `ILiveTable.ToListAsync(ct)` read the rows once. They subscribe, wait until every source is
synced, and return the rows sorted by `Order`. They throw a source's error if it comes before that, `OperationCanceledException`
when cancelled and `ObjectDisposedException` when the scope ends first.

- **Table-head `Filter` (in-memory delegate) vs `Where` (expression pushdown + in-memory filter):**
  - Because C# cannot disambiguate `Func<TRow, bool>` and `Expression<Func<TRow, bool>>` overloads for lambdas on the same receiver, `ILiveTable<TRow, TKey>` splits them cleanly by name:
    - `table.Filter(Func<TRow, bool>)` (and 1–3 reactive parameter overloads, also on `LiveTableQuery`) runs strictly in memory with any C# syntax (including statement lambdas and `static` lambdas); on an `OnDemand` table it conservatively requests `LiveSubset.All` without pushing down a `Where` clause.
    - `table.Where(Expression<Func<TRow, bool>>)` (plus 1–3 explicit `IObservable<TVar>` / `ReactiveVar<T>` expression overloads, also on `LiveTableQuery`, automatic detection of captured `ReactiveVar<T>.Value` reads inside the expression, and `table.Where(IObservable<Expression<Func<TRow, bool>>?>)` / `LiveTableQuery.Where(IObservable<Expression<Func<TRow, bool>>?>)` for runtime-built reactive expression trees where `null` matches all rows) inspects the expression tree, translates pushable clauses into a normalized `LiveSubset` (`LiveWhereNode`, `LiveOrderClause`, `Limit`, `Offset`), switches reactive subsets with stale-while-revalidate continuity, and **always** evaluates the full C# predicate in memory as well.
    - Past the table head (on `LiveStream<T, TKey>` and `IObservable<IChangeSet<T, TKey>>`), both `Where(Func<T, bool>)` and `Filter(Func<T, bool>)` remain pure in-memory operators.
  - `LiveTableQuery<TRow, TKey> : LiveStream<TRow, TKey>` composes fluent `.Where(...)`, `.Filter(...)`, `.OrderBy(...)` / `.OrderByDescending(...)`, `.ThenBy(...)` / `.ThenByDescending(...)`, `.Take(n)`, and `.Skip(n)`.
  - **Direct `LiveSubset` AST queries, `.DynamicColumns(...)`, and `TrustSourceOrdering`:**
    - `table.Query(LiveSubset, filter, order)` and `table.Query(IObservable<LiveSubset>, filter, order)` drive subsets directly from runtime filter builders, SDUI engines, and data grids without requiring compile-time C# `Expression` trees, preserving stale-while-revalidate leasing, optimistic window widening, and reactive `OrderBy` updates (`LiveStream.OrderChanges`).
    - `.DynamicColumns(...)` maps runtime dictionary/field-bag columns (`row.Fields["col"]` / `row.Fields.GetValueOrDefault("col")`, including cast/unboxed forms) for both `LiveSubset` pushdown and in-memory filtering/sorting, while keeping explicit `.Column(...)` overrides authoritative.
    - `LiveSubsetOptions.TrustSourceOrdering` opts in to pushing `OrderBy` and `Take`/`Skip` primary-key tie-breakers on `string` and `enum` columns (withheld by default because database collation can differ from ordinal C# comparison).
  - **Conservative translation rule:** expression translation never narrows. Untranslatable conjuncts inside `&&` are dropped from the pushed-down `LiveSubset.Where` (broadening the server request while the full C# predicate filters in memory); untranslatable disjuncts inside `||` (including De Morgan negations `!(A && Untranslated)`) broaden that branch to unconditional (`null`), with optional diagnostics via `LiveSubsetOptions.OnUntranslated` or hard failure via `.OnDemand(o => o.Strict = true)`. Server `Limit`/`Offset` is pushed down only when every `Where` and `OrderBy` clause translated faithfully without broadening.
  - **Sync modes (`LiveSyncMode`):**
    - `Eager` (default): syncs the full shape/source upfront and evaluates queries in memory.
    - `.OnDemand(...)`: starts empty, collapses identical active `LiveSubset` requests across queries and scopes, reference-counts retained rows and evicts unreferenced rows on query disposal (preserving pending optimistic overlays and `VisibleWhen`), and performs **stale-while-revalidate** reactive parameter transitions (keeping the previous subset's rows displayed with zero empty flicker until the new subset's snapshot lands).
    - `.Progressive(...)`: loads requested query subsets immediately for fast first paint while syncing the full source in the background, then releases subset handles and transitions permanently to eager without row flicker.
- **Projection, single-row watch, and ordering:**
  - `Select` on tables, `LiveStream<T, TKey>`, and raw DynamicData change sets.
  - `Watch(key)` returns `IObservable<Optional<TRow>>` for one key (replaying the current `Optional` immediately and
    suppressing unchanged updates); on `OnDemand` / `Progressive` tables with a discoverable non-floating-point primary
    key (including `string`/`char`), `Watch(key)` and `LiveRow(table, key)` push `EqualityKeyColumn == key` rather than
    `LiveSubset.All`.
  - `LiveOrder.By` / `ByDescending` / `ThenBy` / `ThenByDescending` / `Reverse` constructs AOT-safe `IComparer<T>` chains.
- **Incremental many-to-one joins (`LeftJoin`, `LeftJoinOptional`, `InnerJoin`):**
  Built-in O(1) per-change hash-indexed many-to-one joins keyed by the left (child) stream, handling child-before-parent
  arrival, parent rename across all matching children in one batch, parent removal, value-type parent rows via
  `LeftJoinOptional` (`Optional<TRight>`), and nullable struct foreign keys (`TFk?`) without sentinel collisions. When
  joining a `LiveStream` or `ILiveTable` against an `.OnDemand()` or Phase-1 `.Progressive()` `ILiveTable<TRight, TRightKey>`
  whose primary key maps to an equality-pushable column (`EqualityKeyColumn`), the join operator automatically batches the
  active distinct non-null foreign keys into a deterministically sorted `LiveWhereNode.In(keyColumn, keys)` subset lease,
  retains the previous FK lease during reactive revalidation so surviving parent rows never flicker or evict mid-switch,
  and tracks a dedicated per-join `ILiveStatus` in `Sources` (resolving synced immediately with zero parent requests when
  the left side syncs with zero non-null foreign keys; reporting `OnUntranslated` / throwing in `Strict` mode and falling
  back to `right.Query()` if the parent primary key is unpushable):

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

**`GroupBy`** (on tables and `LiveStream`) keeps a running value per total and group, and a multiset for `Min`/`Max`, so a change
costs the groups it touches. It remembers the version of each row it counted, because an equality check upstream may hold
versions back. A batch emits at most one change per group: none if the item is equal, a remove once the group is empty.
It reads the table through `Query()`, which leases all rows of an on-demand table.

### 7.4 Client indexes (`LiveIndex` & `ILiveIndexer`)

`LiveIndex<TRow, TValue>` declares an equality index on one value of a row, like TanStack DB's `createIndex`. Declare
it once and query with `Where(index.Is(value))` on a table, with a fixed value or an `IObservable<TValue>` /
`ReactiveVar<T>`:

```csharp
static readonly LiveIndex<Todo, Guid> ByProject = LiveIndex.By((Todo t) => t.ProjectId);

todos.Where(ByProject.Is(projectId));   // LiveIndexQuery<Todo, Guid>: Where, OrderBy, Take, Skip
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
- **Work per change.** Every engine applies a change to the rows it holds (`QueryResult`): a query re-evaluates all its
  rows only when its own parameters change. An index that doesn't fit a query costs that query nothing.
- **Lifetime.** Each table builds an index the first time a query on it uses the index, shares it between all such
  queries, and drops it when the last one unsubscribes. Identity is the `LiveIndex` instance, so share one (a
  `static readonly` field) rather than creating one per query.
- **What it indexes.** The table's effective rows (§6): visible rows with this scope's optimistic changes, so the
  index lives per scope like the table's own rows.
- **Failures stay with their query.** The shared groups never stop for one row or one query. A row whose value is null
  joins no group (no lookup matches it, a null lookup value included: that matches nothing, and a reactive lookup
  stays subscribed for its next value). An index over a non-nullable value type also takes a nullable lookup value,
  `index.Is(TValue?)`, through one cached index over `TValue?`. A selector that throws for a row puts it in no group and fails the queries on
  that index with the exception, as a throwing `Where` predicate fails its query; the table's own `Error` is not set,
  and new queries work again once the row changes or leaves. A query whose subscriber throws ends alone.
- **Expression vs. delegate indexes, `.AddIndex(...)` pluggable `ILiveIndexer<TValue>` routing, and `.OnDemand()` pushdown.** `LiveIndex.By(Expression<Func<TRow, TValue>>)` inspects the member expression so it groups in-memory rows in O(1) across hundreds of concurrent per-key queries **and** pushes down `column = value` `LiveSubset` leases (with stale-while-revalidate on reactive lookup streams) on `.OnDemand()` and Phase-1 `.Progressive()` tables. Registering indexes on `LiveTableBuilder<TRow, TKey>` via `.AddIndex(row => row.Property)`, `.AddIndex(liveIndex)`, or `.AddIndex(row => row.Property, indexer)` automatically routes static and reactive `table.Where(...)` expressions, `OrderBy` / `OrderByDescending` + `Take` / `Skip` windows, and `table.Query(LiveSubset / IObservable<LiveSubset>)` ASTs through lazy, reference-counted per-table index hosts on `Eager` and synced `.Progressive()` tables (`Where` `== null` / `IS NULL` reads a dedicated null bucket, while explicit `index.Is(null)` continues matching nothing). Built-in strategies on `LiveIndexer` lean directly on .NET BCL collections and comparers: `Hash` (`==`, `IS NULL`, multi-value `IN`, custom `IEqualityComparer<T>`), `Ordered` (BCL `SortedSet` `GetViewBetween` / `Reverse` over distinct-value tie buckets for `<`, `<=`, `>`, `>=`, intervals with `O(log N + Δ)` boundary-delta panning, `==`, `!= null`, `IN`, and watermarked Top-K `OrderBy` + `Take`/`Skip`), `Elements` (inverted multi-value collection membership `row.Tags.Contains(x)`), `Prefix` (`SortedSet` + `StringComparer` range slices for `StartsWith` / `Equals`), and `Trigram` (inverted 3-gram `Dictionary<string, HashSet<TKey>>.GetAlternateLookup<ReadOnlySpan<char>>()` candidate intersection for `Contains` / `StartsWith` / `EndsWith` >= 3 chars). Consumers may also supply custom single-threaded stores via `ILiveEqualityIndexer<TValue>`, `ILiveRangeIndexer<TValue>`, `ILiveMultiValueIndexer<TCollection, TElement>`, and `ILiveTextIndexer` (with `IsCandidateOnly` triggering automatic C# predicate verification). Multiple distinct indexers may coexist on one property, selected by a deterministic cost priority (`ExactPoint` > `ExactMultiPoint` > `ExactRangeOrPrefix` > `Candidate`, preferring already-built hosts on ties). The delegate constructor `new LiveIndex<TRow, TValue>(Func<TRow, TValue>)` supports arbitrary computed C# keys on `Eager` / `.Progressive()` tables and throws `InvalidOperationException` on `.OnDemand()` tables so missing pushdown fails fast rather than returning zero rows.

## 8. Blazor (`LiveSet.Blazor`)

### 8.1 Queries and hooks

Queries can be created in lifecycle methods and kept in fields (the style the guide leads with), or called while
rendering, hook style: a binding lasts until the component is disposed or its `input` changes, whether or not later
renders repeat the call.

`LiveComponentBase : ComponentBase, IDisposable` provides hooks keyed by call site (`[CallerFilePath]` +
`[CallerLineNumber]`, plus the expression passed, with an added `key` for loops), carried over from `ElectricComponentBase`. Components
that cannot inherit use `LiveBinder`, a disposable helper constructed with the component's `InvokeAsync` and
`StateHasChanged`.

```csharp
LiveQuery<TRow> LiveQuery<TRow, TKey>(ILiveTable<TRow, TKey> table,
                                      IComparer<TRow>? order = null, int? limit = null);
LiveQuery<TView> LiveQuery<TInput, TView, TKey>(TInput input, Func<TInput, LiveStream<TView, TKey>> query,
                                                IComparer<TView>? order = null, int? limit = null);
LiveQuery<TView> LiveQuery<TInput, TView, TKey>(TInput input, Func<TInput, IObservable<IChangeSet<TView, TKey>>> pipeline,
                                                IComparer<TView>? order = null);
LiveQuery<TView> LiveQuery<TInput, TView, TKey>(TInput input, Func<TInput, IObservable<IChangeSet<TView, TKey>>> pipeline,
                                                IReadOnlyList<ILiveStatus> waitFor,
                                                IComparer<TView>? order = null);
LiveRow<TRow> LiveRow<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey rowKey);
ReactiveVar<T> ReactiveVar<T>(T value, IEqualityComparer<T>? comparer = null);
LiveValue<T> LiveValue<TInput, T>(TInput input, Func<TInput, IObservable<T>> value, T initial);
void TrackMutation(LiveTransaction transaction, Action<Exception>? onError = null);
void ObserveStatus(params ReadOnlySpan<ILiveStatus> tables);
```

- The query/pipeline factory runs once per call site; it is rebuilt only when `input` (or `limit`, or the watched
  `table` / `rowKey`) is no longer equal (`Equals`) to the previous one. A `ReactiveVar<T>` in the input stays the same
  object, so the running query follows it instead.
- **Query input analyzer.** `LiveSet.Blazor` ships a bundled Roslyn analyzer (`QueryInputAnalyzer` in
  `analyzers/dotnet/cs`), which also covers `.razor` markup. A method can't require a `static` lambda, so
  `LIVESET001` (error) does: the compiler then proves that everything the factory uses is in `input` (a static method is
  fine, and a delegate from a variable is left alone). `LIVESET003` (error) refuses an input that is the component
  itself or another query's result, which stay the same object when they change. `LIVESET004` (warning) reports an
  `order` or `comparer`, read only when the query is built, that uses a value outside `input`.
- **Ignored transactions analyzer (`LIVESET002`, info).** Reports a mutation call whose `LiveTransaction` is dropped as a
  statement; a discard (`_ =`) is silent. In `async` code the compiler reports the same (CS4014), so the analyzer doesn't.
  A `TryDelete` whose `out` transaction is never read is reported everywhere; `out _` is silent.
- **Ignored transaction ids analyzer (`LIVESET005`, warning).** Reports a `persist` that returns or awaits a
  transaction id (a `ulong`, or a result with a `ulong` `TxId` or `TransactionId`) without waiting for it, in a method whose
  callback can span tables (`Execute`, `BeginDraft`, `Commit`, `AddAction`, paced mutations). `Batch` and the `On...` handlers
  wait for an id they return, so there it reports one that is dropped, as in `async _ => { await SaveAsync(); }`. A callback that calls
  `WaitForTxAsync`, or passes its context to another method, counts as waiting unless it drops an id outright. An overload per method would also catch `persist: null` and callbacks that only throw.
- `LiveQuery<TView>` is an `IReadOnlyList<TView>` of its current rows and exposes the same rows as `Items` (a new instance
  whenever they change), `int Count`, `bool IsLoading` and `Exception? Error`. When
  `limit` is set, `Items` slices the top `limit` ordered items and suppresses renders for edits outside that window.
- Every query overload takes an optional `IEqualityComparer<TView>? comparer` for the post-projection `DistinctRecords`
  (§7.1). Projections usually produce a view type the table's row comparer doesn't cover, so the comparer is per query;
  the table's comparer still governs the table itself (`Connect()`, resets, the handoff).
- Loading is tracked automatically on the `ILiveTable` and `LiveStream` overloads (via `LiveStream.Sources`) and
  explicitly on the raw `IChangeSet` `waitFor` overload (on the raw `IChangeSet` overload without `waitFor`, `IsLoading`
  is `false`). On `OnDemand` and Phase-1 `Progressive` tables, each `LiveTableQuery` supplies its own per-query
  `ILiveStatus` in `Sources`, so `IsLoading` stays `true` on initial mount until *that query's* subset snapshot has landed
  (even if another subset on the same table already loaded), and stays `false` during stale-while-revalidate reactive
  parameter changes. When `order` is omitted on `LiveQuery`, it automatically inherits `LiveStream.Order` from fluent
  `OrderBy` / `ThenBy` clauses.
- `LiveRow` binds a single key via `Watch(key)` and exposes `Value`, `HasValue`, `IsLoading` and `Error`.
- **Failures are logged** under the category `LiveSet`, from the thread pool and never under the scope's gate: a rolled
  back transaction, a table or on-demand query that can't load, the first failed refresh of an outage, a filter fragment
  the source can't run (once per fragment), a signed-in user ignored because `AddBlazor()` is missing, and an
  unexpected exception that interrupts a change (an error). Deliberate
  rollbacks (a discarded draft, a context switch, a requested cancellation) are `Debug`.
- `TrackMutation` waits for a `LiveTransaction` without `async void`, surfacing the latest fault in
  `MutationError` (cleared by the next `TrackMutation` or `ClearMutationError()`, not by another change that saves).
- `LiveValue` gates with `EqualityComparer<T>.Default`; it binds DynamicData aggregates (`Count()`, `TrueForAll`)
  and status streams.
- `ObserveStatus` re-renders on `IsSynced`, `Error` and `PendingCount` changes of the given tables, including an empty
  table becoming synced.

### 8.2 Threading and rendering

- **One thread per scope.** A scope's tables share one serial gate, so a scope runs one thing at a time and its tables
  need no locks of their own or ordering between them. The scope's own calls wait for the gate and re-enter it freely:
  lookups, mutations, subscriptions, and also handler completions and identity changes, which arrive on background
  threads. Only a source's sync batches never wait. A batch (possibly delivered to many scopes, as Electric's shared
  streams are) runs at once if the gate is free, and otherwise queues; it then runs in arrival order when the holder
  leaves its outermost section, or on a thread-pool turn. A circuit busy with its own work therefore never holds up a
  shared source's delivery to other circuits. Entering the gate first runs whatever was posted before, so posted work
  is never overtaken. Work a section defers (timers) runs after that section, never inside it and never on a source's
  thread. The gate is the first lock taken: a table subscribes to its caches inside it, so a callback that reads
  another table (a `Transform` calling `TryGet`) re-enters the gate instead of deadlocking with a delivery. A table's
  status arrives in order with its rows, so it is never synced before the rows that made it synced.
  Switching a table's source (identity change, first subscriber, release) runs inside the gate (`ILiveSourceFactory.Create`
  is non-blocking and starts any I/O asynchronously when `Batches` is subscribed), so creating the new source, subscribing
  to any synchronously replayed initial batch, and publishing the single row diff happen atomically in one section. A
  switch triggered from a source's delivery is deferred off the source's stack, and a detached source's disposal runs
  after the gate section exits. Each switch takes a generation: a create overtaken re-entrantly by a newer switch is
  disposed after leaving the gate instead of installed.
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
- **Teardown.** Component disposal disposes every subscription synchronously, so a table no longer observed releases its
  source at once and the source's idle eviction can start (§4.1).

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
  differ (the user changed in between), the source syncs from scratch and its first reset replaces the seed as a diff
  (no flash).
- On Blazor Server seeding is optional: the circuit's table resubscribes to the shape prerendering already loaded into
  the server's `IElectricClient` cache, with no new request.
- **Trimming/AOT.** Prerender seeding (`LiveSeedState.Persist`, `LiveComponentBase.PrerenderSeed`) is trim- and
  AOT-safe (`IsAotCompatible` / `IsTrimmable`, with no `[RequiresUnreferencedCode]` or `[RequiresDynamicCode]`). Seeds
  are serialized through the app's `JsonTypeInfo<TRow>`; only the outer `string` crosses `PersistentComponentState`
  (falling back to its byte accessors when reflection-based `System.Text.Json` or dynamic code is disabled).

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
  table applies it as a diff. O(N) work happens only there;
- maps `IsUpToDate` to `IsSynced` and the shape's error to `OnError`.

### 9.2 Fence

`ITxFence<ulong>` delegates to `shape.WaitForTxAsync(txid, ct)` with the timeout applied. The fence-ordering rule in
§5 holds because the shape notifies observers before it resolves txid waits, and waiter continuations run
asynchronously. The connector must therefore deliver each batch synchronously inside `OnNext`, with no
`ObserveOn`, scheduler or queue in between (the table posts it to its gate there); a test pins this down (§12.5).

Txid waits must also resolve from snapshot visibility, not only from change messages: snapshot rows carry no txids, so
a write committed before a shape's snapshot (cold shape, 409 rotation, re-created shape) would otherwise time out and
report a false failure. Requires the `ElectricSql` change in §9.5.

Limitation (documented): a txid resolves only if the write touched a row in the shape. Writes that move a row out of
the shape's `where`, or touch only other tables, never resolve and roll back on timeout; handlers for such writes
should not await the fence.

### 9.3 Shapes and visibility

Each table is registered with one of the `.Electric(...)` overloads; the same registration runs on both hosts.

```csharp
.Electric("projects", where: "archived = false")                           // short for a ShapeDefinition used once
.Electric(ShapeDefinition<Project> shape)                                  // fixed: same shape in every scope
.Electric(Func<LiveContext, ShapeDefinition<Todo>> shapeFactory)            // request-dependent
```

- **Blazor Server.** The trusted server evaluates `shapeFactory(context)` from the circuit's context stream (§4.4) and
  creates the matching source, which observes the shape through the singleton `IElectricClient`. Electric applies the
  `where`. The client holds a shape's rows while some table subscribes; each circuit's table holds its own copy.
- **WebAssembly.** The tab evaluates the same factory and syncs through the app's auth proxy, which must enforce (or
  overwrite) the same restriction server-side; the browser is not trusted. Including the user's parameters in the
  shape keeps the client-side cache key distinct per identity, so a user switch never reuses the previous user's
  cached shape. The `ElectricSql.AspNetCore` proxy's factory sees only the request's `ClaimsPrincipal`, so a shape that
  reads a `WithContext` value (a workspace, a tenant) is not yet a WASM shape through that proxy: the browser's
  `where` / params would not match the proxy's, which `Reject` mode answers with a 403 and which breaks prerender
  resume. Keep such shapes on Blazor Server, or put the value in the user's claims.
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
  trusted. `RequestValue` factories compare by reference, so per-scope factories also defeat the client's shape cache; the
  registration API does not accept them. Source keys omit credential values (`secret`, `api_secret`, `token`,
  `access_token`, `api_key`, `password`), whether they arrive in `Params` or the URL query string; other query values
  appear only as a truncated SHA-256. Two shapes that differ only by a credential therefore look like one source (no
  switch, and a seed is reused). Put identity in `where` / `whereParams`. A proxy that shows each user a different slice
  by a per-user token would give those users one source key, so a prerender seed or a token refresh could carry one
  user's rows to another. The prerender seed embeds the key, so a raw secret in it would also land in WebAssembly HTML.

### 9.4 Registration

```csharp
builder.Services.AddLiveSet()
    .AddTable<Project, Guid>(project => project.Id, t => t
        .Electric("projects"))                // fixed shape
    .AddTable<Todo, Guid>(todo => todo.Id, t => t
        .Electric(context => ShapeDefinition.ForTable(
            "todos", where: "owner_id = $1", whereParams: [context.User.GetUserId().ToString()], AppJson.Default.Todo))
        .OnUpdate(async ctx =>
        {
            var result = await api.SetDone(ctx.Key, ctx.Row.Done);                         // persist the intent
            await ctx.WaitForTxAsync(result.TxId);
        }));
```

`.VisibleWhen((context, row) => …)` adds the defence-in-depth filter (§4.3) to any of them.

Each registration adds a scoped `ILiveTable<TRow, TKey>` (§4.2). Background code reads `IElectricClient` or opens a
scope. An app can group tables in a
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

Not needed: an eviction signal. A table disposes its source as soon as it is no longer in use. The client keeps the
`Shape` (with its rows) cached for its idle window, so reconnecting rebuilds from the shape's current rows without a
network fetch.

### 9.5.1 Query-driven Electric subsets (`.OnDemand()` and `.Progressive()`)

- **`.OnDemand()`** opens one shared `LogMode.ChangesOnly` `ShapeStream` per shape (`ElectricSubsetCoordinator`),
  translates each `LiveSubset` into parameterized SQL (`SubsetExpression`, `SubsetOrderBy`, `Limit`, `Offset`, using
  `PgArray.Literal` for `= ANY($n)` and 3-valued null-safe `!=`), collapses identical subset requests across queries and
  scopes into a single `ShapeStream.RequestSnapshotAsync` call, merges `Replica.Default` partial live updates into
  retained rows, re-executes active subsets automatically on 409 `must-refetch` rotations, and preserves synchronous
  `ITxFence<ulong>` ordering. The stream starts at the log's end (`offset=now`), since rows come from snapshots taken
  after it is live. An update to a row a subset doesn't hold reloads that subset only if it changed a column the subset
  filters or sorts by. A change the stream drops because a snapshot already has it still resolves its txid, once no
  snapshot is in flight; a txid that hasn't arrived after a second is also looked up in the log's history.
- **`.Progressive()`** serves fast initial query subsets through the `ChangesOnly` coordinator while syncing the full
  `LogMode.Full` shape in the background via `ElectricLiveSync`, detaching the `ChangesOnly` coordinator permanently once
  the full shape catches up.
### 9.6 Local sources (`LiveSet`, `LiveSet.BrowserStorage`)

TanStack DB's `localOnlyCollectionOptions` and `localStorageCollectionOptions` are connectors like any other; so are
LiveSet's.

- **`.Local(initialData)`** (core): a scoped source over rows held in memory. It sets the table's insert, upsert, update and
  delete handlers (setting your own is an error, in any order: saved rows would be lost), which apply the change to the local rows and publish it as the synced batch, so the overlay hands off
  with no fence. An update applies its own `change` to the stored row (not `Modified`, which folds in other pending
  updates that may still roll back). The rows belong to the scope: a table releasing its source never ends them, only the
  scope's end does. An insert of an existing key or an update of a missing key fails the transaction; deleting a missing
  key succeeds, and an upsert replaces the row or adds it, whichever it is when its turn to write comes. A write costs O(changed rows): changes are staged over the committed rows (no copy) and committed after
  the handler's save, in TanStack DB's order (save first, then the synced write). Once attached, a local table stays
  attached for the rest of its scope even when nothing observes it, so a write to an unobserved table doesn't reload
  every row.
- **`.Local(initialData).Public()`** (core): one such source for the DI container instead of one per scope, so every scope of
  a server shares its rows: circuits, and also requests, such as the one that prerenders a page. A row written in a
  short-lived scope stays after it. Writes from all scopes run one at a time, each against the committed row, and a scope's end
  doesn't end the source or take back a change to one table that waits for its turn (one over several tables is dropped
  whole). A transaction over several local tables locks their sources in an order that belongs to the
  sources, so two scopes can't wait for each other. Nothing is shared between processes, and a store can't be combined
  with it.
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
  `MaximumReceiveMessageSize`. Each save rewrites the key, but changes only the mutation's rows: the others are copied
  as stored text. For `localStorage`, other tabs' writes arrive through the `storage` event: the key is read again and
  the difference applied as synced rows. A save never relies on having heard them: in the page, under a Web Lock the
  origin's tabs share, it is written only if the key still holds what this tab last exchanged with it. Otherwise the
  save gets the current text, applies the mutation to that and tries again, then has the table read the other tab's
  rows. So tabs lose no rows by saving at once or by missing an event; for the same row the later save wins. A
  notification that can't reach .NET (a circuit reconnecting) is retried until it does, as "anything may have changed".
- **`.IndexedDB(database, typeInfo)`** (`LiveSet.BrowserStorage`, TanStack DB's `indexedDBCollectionOptions`): one
  IndexedDB database per table, one record per row (the row's JSON text, keyed by the row key's name). It implements
  `IIncrementalLocalStore`, so each mutation writes only its rows, in one IndexedDB transaction, and an aborted write is
  undone the same way. A write cancelled before its transaction starts leaves the database as it was (nothing is
  undone); one already started is waited for, then undone. A store call that throws wrote nothing. A write deletes only records of rows this tab holds, so a record it couldn't read, or another
  tab's row it hasn't applied yet, is never removed by it. After a write it posts the changed names on a
  `BroadcastChannel` (a failed post is logged, and doesn't fail the write that already landed); other tabs read only those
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

### 9.7 Pull connector (`LiveSet.Fetch`)

`.Fetch(fetch, configure)` pulls the whole table from an async delegate. Each pull is a reset; the table diffs it.
Handlers refetch after they return unless `RefreshAfterMutations` is `false`, so the optimistic
row is dropped only once the pulled rows are applied. `RefreshAsync` waits on a `LiveRefresh`, which any
connector supports by implementing `ITxFence<LiveRefresh>`:
the pull that satisfies it starts after the token, and an in-flight pull does not. A failure before the first snapshot
ends the source (`Error`). After that, `KeepStaleOnPollError` (the default) keeps the rows and the loop, and still
fails whoever is awaiting that pull. A prerender seed is shown immediately and revalidated (`RevalidateSeed`). Scopes
in the same partition share one pull (`LiveSourceSharing.ByKey<TRow, TKey>()`). The partition is
`LiveContext.PartitionKey`, which always starts with `user:`: `user:anonymous` when no identity is authenticated, or
`user:` followed by every authenticated identity in `User.Identities` order (unauthenticated identities are skipped)
joined by `+`, where each authenticated identity contributes `{authType}:{claimIssuer}:{iss}:{tid}:{id|name}:{who}`
(`AuthenticationType`, the id claim's non-default issuer or empty for `name`, `iss`, `tid` else
`http://schemas.microsoft.com/identity/claims/tenantid`, and `id` from `NameIdentifier` else `sub`, or `name` when
neither id claim is present), followed by every context entry sorted by key with `StringComparer.Ordinal` as
`|{name}={value}` (`string` as-is, `bool` as `true`/`false`, other `IFormattable` formatted with
`CultureInfo.InvariantCulture`). Every identity field, context key name, and context value text is escaped with
`Uri.EscapeDataString` while `+`, `:`, `|` and `=` remain outside escaping so segments cannot collide (and the same
identities in a different order produce distinct keys). If any authenticated identity lacks both id and name, or any
context value has no stable text form, `PartitionKey` is `null` and the scope fails closed into its own private pull.
`.Public()` is one pull for everyone. The pull's services
come from a scope it owns, so it outlives the circuit that started it; the delegate gets a `FetchRequest` carrying the
partition's `LiveContext` and makes the request as that user (a public pull gets an anonymous one). Each poll carries
the context a table most recently accepted into the partition (`ILiveSourceFactory.OnAccepted`; a context a newer one
overtook never counts), so a token refresh or role change in any of its scopes (which keeps the key, and so the pull)
reaches the next poll. A prerender seed only hydrates the table it was handed to: the shared pull publishes only rows it
fetched, so a seed (which the browser supplies) never reaches another scope. If the pull's first fetch fails, a table
holding its own seed keeps it (with `KeepStaleOnPollError`), and only the tables with nothing get the error; the pull
keeps running. Each table still keeps its own rows. The key is `table.SourceKey`. Local and IndexedDB are not shared.
In `.OnDemand()` and `.Progressive()` modes, `FetchRequest.Subset` carries the normalized `LiveSubset` (`null` for full
pulls); identical `(PartitionKey, LiveSubset)` pulls are reference-counted and shared across scopes, polled on
`PollInterval` only while active, and refreshed together on `RefreshAsync`.
When an API or GraphQL mutation returns the authoritative row(s) directly (or when applying a push event or single-node
fetch), `WriteUpsert`, `WriteDelete` and `WriteBatch` (`ILiveWriteBatch<in TRow, in TKey>`, mirroring TanStack DB's
`writeUpsert` / `writeDelete` / `writeBatch`) on `MutationContext`, `BatchMutationContext`, `LiveTransactionContext`,
`LivePacedContext` and
`ILiveTable` apply an incremental `SyncBatch(IsReset: false)` to the partition's shared `.Fetch` store (and active subset
caches in `.OnDemand()` / `.Progressive()`), retiring the transaction's optimistic overlay in the same `LiveScope` turn
and automatically skipping the post-handler pull even when `RefreshAfterMutations` is left at its default
`true` (so zero extra `GET` round-trips run). The `WriteBatch` staging callback runs synchronously outside internal locks.
Each written key is stamped with
`LiveRefresh.NextStart()` so in-flight pulls started before the write (`pullStart < writeSeq`, including an in-flight
initial pull) never clobber newer direct writes, while pulls started after the write supersede and prune the per-key
stamp. Because direct writes update the partition's shared snapshot, on `.Public()` tables they update the process-wide
public snapshot and must only be fed authoritative server responses.

These methods live in the core package. A connector takes part by implementing the internal
`ILiveWriteTarget<TRow, TKey>` on its fence; any other source gets an error that says what to use instead.
`.Public()` and `RefreshAsync` are shared the same way.

### 9.8 Supabase connector (`LiveSet.Supabase`)

`.Supabase(table, rowInfo, configure)` reads and writes through PostgREST and hears about changes through Realtime's
`postgres_changes`. Unlike Electric, the two share no position: a Realtime event carries a commit timestamp but no
transaction id or LSN, a PostgREST response carries neither, and Realtime doesn't guarantee delivery.

**Order.** Rows are therefore only ever taken from PostgREST, and an event is a notice that a row changed. A response
shows a row at some moment between sending the request and receiving the answer. Each held row keeps that interval, on
one process-wide counter:

- A response replaces the held row if it was sent after the held one had been answered, and is ignored if it was
  answered before the held one was sent.
- If the two overlap, equal rows confirm each other. Different rows can't be ordered, so the held one stays and the
  key is read again.
- An event equal to the held row confirms it as of its arrival. Any other event makes the connector read the key again,
  and only a read sent after the event arrived settles it. So a late event never puts an older row back, and the echo
  of an own write costs nothing.

Reads by key are batched (up to 100 keys) with one request under way at a time.

**No gap.** Nothing is read until the server confirms the subscription with its `system` message, which comes after the
join reply. The server repeats that message whenever it subscribed anew, and each one means that changes may have been
missed, so everything is read again. The same goes for a reconnect, a rejoin, a delete without a key, and changed token
claims. If Realtime isn't confirmed within `RealtimeGracePeriod` (10 s), the rows are read anyway, and again once it is.
Rows stay visible throughout.

**Subsets.** A filtered subscription would report neither a row that leaves the filter nor any delete properly, so each
table has one unfiltered subscription. Its events are matched against the active subsets in memory. A row that enters is
read, a row that leaves or is deleted goes, and a limited subset is read again when one of its rows, or a row that would
belong to it, changes. A subset with an offset is read again on every event. The translator widens what it can't express
exactly, and then the page is cut in memory from all matches.

**Pages.** Whole tables and unlimited subsets are paged by key (`key > last`), not by offset, so concurrent inserts and
deletes shift nothing. A short page isn't the end, because a project may cap responses below `PageSize`. The count that
PostgREST returns with the page, or an empty page, is.

**Handoff.** Writes ask for `return=representation`. The returned row enters the synced rows through
`ExecuteDirectSourceWrite`, the mechanism behind Fetch's direct writes, so the optimistic row is retired in the same
turn. If the response can't be ordered against what is held, the optimistic row waits for the read that settles it. If
that read fails, the accepted row is kept and read again later. Reads of a key wait while a write to it is under way.

**Users.** Every scope has its own session, socket and rows. The JWT's `iss`, `sub` and `role` decide whether a new token
is the same user. If not, the rows are dropped at once, requests under way are ignored, waiting writes fail with
`LiveContextChangedException`, and the socket is replaced. `.Public()` tables are read with the API key only and shared
through `LiveSourceSharing.ByKey`. Writes to them still use the user's token, so their response isn't shared: the row is
read again with the API key. A row written with `WriteUpsert` in a handler or `persist` callback counts as a response to
a request sent when that callback started, by the user it started for. A row from anywhere else has neither, so its key is
read again.

### 9.9 PostgREST connector (`LiveSet.Postgrest`)

`.Postgrest(table, rowInfo, configure)` is a `.Fetch(...)` table with a delegate that turns `FetchRequest.Subset`
into a PostgREST query, and with default handlers. Polling, `Public()`, seeds and direct writes are Fetch's. Partitions are not: every scope reads with its own token, because a policy can use any claim. A `Public()` table still shares one read, made without a token.

Its internals are what `LiveSet.Supabase` is built on: the filter writer (widens what PostgREST can't express, never
narrows it), the reader (pages by key, and past the server's row cap), the row contract, the write requests and RPC.
Supabase has its own source on top of them instead of Fetch's, because it has to order responses against Realtime events
and keeps each scope's rows apart.

A default handler sends one request with `return=representation` and hands the returned rows to `WriteBatch`. It pulls
the table instead when the rows are shared (`Public()`: the writer may see more than everyone may), when nothing was
returned, and before it reports a failure that may have been saved (a lost answer) or an update that matched no row.

## 10. Non-goals for v1

- Query-driven sync follow-ups: range/pagination delta-window fetching, server-pushed `GROUP BY` / aggregate queries, and custom query rewrite interceptors.
- SQLite WASM local persistence, and pending mutations that survive a reload (a durable outbox).
- Browser visibility pausing in `LiveSet.Blazor` (`LiveSet.ElectricSql`'s `BrowserVisibility` /
  `AddElectricBrowserVisibility()` and `ElectricSql`'s `IRuntimeVisibility` hook pause Electric streams in hidden
  WebAssembly tabs).
- Merging several sources into one table (§4.1).

## 11. `ElectricSql.Blazor` (resolved: removed)

Resolved by removing `ElectricSql.Blazor` and migrating `Landbridge.Dashboard` to `LiveSet` + `LiveSet.Blazor` +
`LiveSet.ElectricSql`:

- **Removed `ElectricSql.Blazor`.** Blazor apps use `LiveSet.Blazor` (`LiveComponentBase`, `LiveBinder`, `LiveQuery`,
  `LiveRow`, `LiveValue`, `ReactiveVar`) with `LiveSet.ElectricSql` directly.
- **`BrowserVisibility` moved to `LiveSet.ElectricSql`.** `AddElectricBrowserVisibility()` registers `BrowserVisibility`
  (`IRuntimeVisibility`) in Blazor WebAssembly so streams pause in background tabs and catch up when shown, while acting
  as a no-op outside the browser where streams are shared across users.
- **`Landbridge.Dashboard` migrated.** The dashboard registers its nine Electric shapes as scoped `ILiveTable`s with
  `LiveIndex` lookups for session detail views and Postgres `txid`-fenced optimistic mutations on operator actions.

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
   - `VisibleWhen`: `TryGet`/`Update`/`Delete`/`TryDelete`/`Insert` against an invisible row behave as a missing key and never
     reach a handler.
   - Context: an equal source ref after a token refresh changes nothing; a different ref switches sources as one diff
     with no empty intermediate state and fails pending transactions with `LiveContextChangedException`. A value only
     `VisibleWhen` reads refilters without a new source and does not fail the pending transaction.
   - Sources: two scopes with equal source keys each create their own source over the shared upstream, with
     independent rows and overlays; different keys never observe each other's rows or overlays; disposing a scope
     disposes its sources; a released table creates a fresh source when observed again. A singleton depending on
     `ILiveTable` fails DI scope validation.
   - Reset with unchanged rows (fresh instances) emits no updates; a reset is one diff with no empty intermediate state.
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
   snapshot, and before a 409), one stream shared by tables on equal `ShapeStreamOptions` (a late table gets the cached rows without a request), reconnecting a released table from the cached shape,
   identity isolation (two users, two shapes, neither ever observes the other's rows through `Connect()`, `TryGet`,
   mutations, optimistic or seeded paths), and requests sent with the client's configured HTTP version. One live test
   against the Docker Electric container.
6. **AOT and trimming.** `tests/LiveSet.AotCheck`: a Native AOT publish of a console app exercising all packages
   (including `LiveSet.Blazor` prerender seeding), failing on any IL2xxx/IL3xxx warning; passes and the binary runs. A
   trimmed Blazor WebAssembly publish of `samples/LiveSet.Sample.Client` (which uses `PrerenderSeed`) also completes
   with zero IL2xxx/IL3xxx warnings.
7. **Sample.** Todos + Projects page: a fixed `Projects` shape, a per-user `Todos` shape, `Filter(search)`,
   the §7.3 join, `ConnectWithMetadata()` for pending styling, txid-fenced mutations, running on both hosts.

## 13. Resolved items

- **Name.** `LiveSet`, `LiveSet.Blazor` and `LiveSet.ElectricSql` have no packages on nuget.org (checked 2026-12-05);
  nothing in search uses the name. Reserving the `LiveSet` ID prefix on nuget.org at first publish is recommended.
- **System.Reactive floor.** 7.0.0 (unbundles legacy Windows desktop framework references for clean Native AOT and self-contained builds; compatible with DynamicData 9.5.0's >= 6.1.0 floor).
  Verified on 7.0.0 (§3).
- **Comparers.** Per table for the table (§7.1) and per query for projected views (§8.1).
- **Visibility model (v4).** Source-keyed shapes instead of an in-memory partition router; `VisibleWhen` as the
  fallback; one shape per table per scope. Sharing across scopes is the source's (the Electric client caches one stream
  per shape).
