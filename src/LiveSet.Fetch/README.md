# LiveSet.Fetch

Pull [LiveSet](https://github.com/vezaynk/landbridge/blob/master/src/LiveSet/README.md) tables from an async delegate, like TanStack DB's `queryCollectionOptions`. HTTP is the caller's
`HttpClient`; the package is not tied to one client. See the [LiveSet User Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md).

```csharp
builder.Services.AddLiveSet()
    .AddTable<Todo, Guid>(todo => todo.Id, table => table.Fetch(
        (request, ct) => request.Services.GetRequiredService<HttpClient>().GetFromJsonAsync<Todo[]>("todos", ct)!,
        o => o.PollEvery(TimeSpan.FromSeconds(30))));
```

- **A pull is a reset.** Each call returns the whole table. The table diffs it against its synced rows, so an unchanged
  row does not surface as an update.
- **Refetch after mutations.** Insert, update, delete and batch handlers that do not call `WriteUpsert` / `WriteDelete` /
  `WriteBatch` pull again after they return, unless the table is built with `refetchAfterMutations: false`. The
  optimistic row drops only once that pull is applied. If that automatic pull fails or outlasts the fence timeout, the
  mutation still succeeds, because the server accepted it: what you saved stays until the next pull that works, and
  the error goes to `OnPollError`. A handler that awaits `RefetchAsync` itself still sees the failure.
- **Direct synced writes (`WriteUpsert`, `WriteDelete`, `WriteBatch`).** When an HTTP `POST` / `PATCH` or GraphQL
  mutation already returns the authoritative row(s) (or when fanning out a nested GraphQL payload or a SignalR / SSE
  push event), write directly to the `.Fetch` synced store instead of re-pulling the entire table (calling `ctx.Write*`
  inside a handler automatically skips the post-handler `RefetchAsync()` even with default `refetchAfterMutations: true`):
  - Inside `OnInsert`, `OnUpdate`, `OnDelete` or `OnBatch`: `ctx.WriteUpsert(savedRow)`, `ctx.WriteDelete(ctx.Key)`,
    `ctx.WriteBatch(b => { b.UpsertRange(saved); b.DeleteRange(deletedKeys); })`.
  - Inside `ILiveTransactions.Execute(..., persist: async ctx => ...)` or `CreatePacedMutations(..., persist: async ctx => ...)`:
    `ctx.WriteUpsert(projects, payload.Project)`, `ctx.WriteDelete(todos, deletedId)`, `ctx.WriteBatch(todos, b => ...)`,
    or `await ctx.RefetchAsync(todos)`.
  - Directly on an `ILiveTable<TRow, TKey>`: `table.WriteUpsert(row)`, `table.WriteDelete(key)`, `table.WriteBatch(...)`
    (the `WriteBatch` callback runs synchronously to stage the batch).
  - **Zero-flicker handoff & stale-poll protection.** Handler writes coordinate with the active `LiveTransaction`'s
    delivery probe so the optimistic overlay retires in the same `LiveScope` turn as the incremental `SyncBatch(IsReset:
    false)`. Each written key is sequence-stamped (`FetchRefresh.NextStart()`): an in-flight background poll or subset
    pull that started *before* the direct write never overwrites it with a stale snapshot, while a pull started *after*
    the direct write supersedes and prunes the stamp. Writes arriving while the initial pull is still in flight are
    preserved when the initial snapshot lands.
  - **Shared partitions & `.Public()` security.** Direct writes update the current partition's shared `.Fetch` snapshot
    (propagating immediately to sibling circuits in the same partition and replaying to late joiners). On a `.Public()`
    table, that snapshot is shared across *every* scope in the process — feed `WriteUpsert` / `WriteDelete` / `WriteBatch`
    only authoritative server responses.
- **`RefetchAsync` / `RefreshAsync`.** A fence token, `FetchRefresh.Now`: the pull that satisfies it starts after the
  call, so a pull already in flight (which may have read the pre-write snapshot) does not. `RefreshAsync` on the table
  does the same outside a handler. Several concurrent refreshes share one pull.
- **A dead source.** If the source has ended, the wait attaches a fresh one, once. A second failure fails the wait and
  shows on `Error`.
- **Stale rows.** After the first snapshot, a failed poll keeps the rows and the loop (`KeepStaleOnPollError`, the
  default) and still fails whoever is awaiting that refetch. A failure before the first snapshot ends the source.
- **Seeds.** A prerender seed shows immediately and is revalidated in the background (`RevalidateSeed`).
- **Query-driven subsets (`.OnDemand()` and `.Progressive()`).** When configured with `.OnDemand()` or `.Progressive()`,
  table-head `Where` / `OrderBy` / `Limit` / `Offset` queries populate `request.Subset` (`LiveSubset?`; `null` for full
  pulls). Identical `(PartitionKey, LiveSubset)` pulls collapse across scopes with reference-counted lifetimes, poll on
  `PollInterval` only while active, and refresh together on `RefetchAsync` / `RefreshAsync`.
- **One poll per partition.** Scopes in the same partition share one pull. The partition is
  `LiveContext.PartitionKey`, which always starts with `user:`: `user:anonymous` when no identity is authenticated, or
  `user:` followed by every authenticated identity in `User.Identities` order (unauthenticated ones are skipped), joined
  by `+`, plus every `WithContext` entry sorted by key with `StringComparer.Ordinal` as `|{name}={value}` (`string`
  as-is, `bool` as `true`/`false`, other `IFormattable` values with `CultureInfo.InvariantCulture`), so two circuits of
  one user in one workspace share, and two users (or two tenants, issuers, auth schemes, differently ordered composite
  principals, or workspaces) do not. Each authenticated identity contributes
  `{authType}:{claimIssuer}:{iss}:{tid}:{id|name}:{who}` (`AuthenticationType`, the id claim's non-default issuer or
  empty for `name`, `iss`, `tid` else `http://schemas.microsoft.com/identity/claims/tenantid`, and `id` from
  `NameIdentifier` else OIDC `sub`, or `name` under its own `name` tag so a display name never collides with an id), with
  every identity field, context key name, and context value escaped via `Uri.EscapeDataString` while `+`, `:`, `|` and
  `=` remain outside escaping. If any authenticated identity has neither id nor name (or a context value has no stable
  text form), `PartitionKey` is `null` and the scope fails closed into a private pull. `.Public()` is one pull for every
  scope. `table.SourceKey` is the key. Each table still keeps its own rows.
- **The pull runs as its partition, not as a circuit.** It resolves services from a scope it owns, so it keeps running
  after the circuit that started it disconnects. That scope has none of the circuit's authentication state or cookies,
  so the delegate makes the request as `request.User` (and reads `request.Context` for other context values). Each
  poll's `request.User` is the principal a table most recently accepted into the partition, so a refreshed token or a changed
  role in any of its circuits reaches the next poll. A public
  pull sees an anonymous user. A prerender seed hydrates only its own circuit's table; the shared pull publishes only
  rows it fetched. If its first fetch fails, a seeded table keeps its seed and only the tables with nothing get the error.
