# LiveSet.ElectricSql

ElectricSQL connector for [LiveSet](https://github.com/vezaynk/landbridge/blob/master/src/LiveSet/README.md) ([User Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md) · [Spec §9](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-spec.md)).

```csharp
builder.Services.AddElectricSql(/* ... */);
builder.Services.AddElectricBrowserVisibility(); // pauses streams in hidden WebAssembly tabs (no-op on Server)
builder.Services.AddLiveSet()
    .AddTable<Project, Guid>(p => p.Id, t => t
        .Electric("projects"))                                                                // fixed, shared
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Electric(context => ShapeDefinition.ForTable(
            "todos", "owner_id = $1", [context.User.FindFirstValue("sub")!], AppJson.Default.Todo)) // per context
        .OnUpdate(async ctx =>
        {
            var result = await api.SetDone(ctx.Key, ctx.Row.Done);                        // persist the intent
            await ctx.WaitForTxAsync(result.TxId);                                             // ulong txid
        }));
```

- A handler can also return the txid, as a `ulong` or `ulong?`, and LiveSet waits for it:
  `.OnUpdate(ctx => api.SetDoneAsync(ctx.Key, ctx.Row.Done))`. Any other result is ignored (an `int` or `long` may be a row
  count), so call `WaitForTxAsync` if your API returns the txid as one.
- The row's JSON contract comes from the client's `TypeInfoResolver` unless the shape has its own.
- Each distinct shape is one cached stream on the singleton `IElectricClient`. Source keys contain
  the shape's table, `where`, parameters, columns and other options, never header values. Put the user's identity in
  `where`/params. Each scope's table holds its own rows and subscribes to that stream.
- Request-dependent shapes reject dynamic `RequestValue`s.
- The fence (`ITxFence<ulong>`) resolves from change txids and from snapshot visibility. It only resolves for writes that
  touch a row in the shape.
- For `Upsert`, have your API run `INSERT ... ON CONFLICT ... DO UPDATE` and wait for its txid in `OnUpsert`. After a
  `DO NOTHING` that changed no row there is nothing to stream, so the wait times out.
- `AddElectricBrowserVisibility()` registers `BrowserVisibility` (`IRuntimeVisibility`) in Blazor WebAssembly so streams
  pause while the tab is hidden and catch up when shown; it is a no-op outside the browser where streams are shared across users.
- **Query-driven sync (`.OnDemand()` and `.Progressive()`):** `.OnDemand()` opens a shared `LogMode.ChangesOnly` stream
  per shape and pushes `table.Where(...)` / `.OrderBy(...)` / `.Take(...)` / `.Skip(...)` down as parameterized SQL
  via `ShapeStream.RequestSnapshotAsync`, collapsing identical subsets across scopes, merging `Replica.Default` partial
  updates, and reloading active subsets on 409 rotations. `.Progressive()` serves fast initial query subsets over
  `ChangesOnly` while syncing the full `LogMode.Full` shape in the background.
- **Bounded subset requests:** a query with no server-side limit (a `Where` without `Take`, a `Skip` without `Take`, a
  client-only `Filter`, a join's foreign-key batch) or with a limit above `ElectricClientOptions.SubsetPageSize`
  (default 1,000) is fetched in pages of that size. Each page continues after the last row of the previous one, in the
  query's order with the key as tie-breaker (or by key alone when the query isn't sliced), so the ASP.NET Core shape
  proxy, which requires a limit of at most its `MaxLimit` (1,000 by default), accepts every request. Keep the page size
  at or below the proxy's `MaxLimit`; set it to `null` to send each subset as one unbounded request. Behind the proxy,
  register an on-demand or progressive table's shape with a subset policy, using the same definition as the client:
  `shapes.Add(todos, o => o.Subsets = new())`. That also allows the `changes_only` log these tables stream. To allow
  only that log, and not a full download of the shape, add `todos` with `Log = LogMode.ChangesOnly` instead (on-demand
  tables only).
