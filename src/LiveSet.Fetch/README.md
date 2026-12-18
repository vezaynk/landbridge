# LiveSet.Fetch

Pull LiveSet tables from an async delegate, like TanStack DB's `queryCollectionOptions`. HTTP is the caller's
`HttpClient`; the package is not tied to one client.

```csharp
builder.Services.AddLiveSet()
    .AddTable<Todo, Guid>(todo => todo.Id, table => table.Fetch(
        (request, ct) => request.Services.GetRequiredService<HttpClient>().GetFromJsonAsync<Todo[]>("todos", ct)!,
        o => o.PollEvery(TimeSpan.FromSeconds(30))));
```

- **A pull is a reset.** Each call returns the whole table. The table diffs it against its synced rows, so an unchanged
  row does not surface as an update.
- **Refetch after mutations.** Insert, update, delete and batch handlers pull again after they return, unless the table
  is built with `refetchAfterMutations: false`. The optimistic row drops only once that pull is applied.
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
