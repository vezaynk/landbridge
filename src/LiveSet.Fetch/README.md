# LiveSet.Fetch

Pull LiveSet tables from an async delegate, like TanStack DB's `queryCollectionOptions`. HTTP is the caller's
`HttpClient`; the package is not tied to one client.

```csharp
builder.Services.AddLiveSet()
    .AddTable<Todo, Guid>(todo => todo.Id, table => table.Fetch(
        (services, ct) => services.GetRequiredService<HttpClient>().GetFromJsonAsync<Todo[]>("todos", ct)!,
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
- **One poll per partition.** Scopes that resolve the same source key share one pull. The key includes the user, so
  two circuits of one user share and two users do not. `.Public()` is the opt-out: one pull for every scope. Each
  table still keeps its own rows. `table.SourceKey` is the key. The pull resolves services from a scope it owns, so
  it keeps running after the circuit that started it disconnects. Local and IndexedDB tables are not shared.
