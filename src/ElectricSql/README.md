# ElectricSql

A .NET client for the [ElectricSQL](https://electric-sql.com) HTTP sync API. It follows
[`@electric-sql/client`](https://electric-sql.com/docs/api/clients/typescript): `ShapeStream` streams a shape's log,
`Shape<TRow>` materializes it into typed rows, and the client caches both like `@electric-sql/react`.

Targets .NET 10. Trimming- and AOT-compatible when rows use source-generated `System.Text.Json` contracts.

## Quick start

```csharp
builder.Services.AddElectricSql(o =>
{
    o.BaseUri = new Uri("http://localhost:3000");
    o.Secret = builder.Configuration["Electric:Secret"]; // sent as ?secret=, which is what Electric reads
    o.TypeInfoResolver = AppJson.Default;                // register once, AOT-clean
});

[JsonSerializable(typeof(Todo))]
partial class AppJson : JsonSerializerContext;

public sealed record Todo(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("done")] bool Done,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);
```

Define shapes once with `ShapeDefinition<TRow>` so `TRow` is inferred everywhere:

```csharp
public static class Shapes
{
    public static ShapeDefinition<Todo> TodosFor(Guid userId) =>
        ShapeDefinition.ForTable<Todo>("todos", where: "owner_id = $1", whereParams: [userId.ToString()]);
}

var todos = electric.GetShape(Shapes.TodosFor(userId));        // or ObserveShape(...) for a long-lived handle

IReadOnlyList<Todo> rows = await todos.GetRowsAsync();         // waits for the first sync
using var sub = todos.Subscribe(state => Render(state.Rows));  // every later change
```

After a write endpoint commits in Postgres and returns `pg_current_xact_id()`, await read-your-writes visibility directly:

```csharp
await todos.WaitForTxIdAsync(txid, ct); // resolves once CurrentRows is at least as recent as that transaction
```

Values are parsed using the shape's schema, so rows deserialize without `AllowReadingFromString` (see below).

## Mapping from the TypeScript client

| `@electric-sql/client` | ElectricSql |
|---|---|
| `new ShapeStream({ url, params: { table, where, params, columns, replica } })` | `new ShapeStream(http, new ShapeStreamOptions { Url, Table, Where, WhereParams, Columns, Replica })` or `client.CreateShapeStream(...)` |
| `headers` / `params` with function values | `Headers` / `Params` of `RequestValue` (`"fixed"` or `RequestValue.From(ct => ...)`) |
| `offset`, `handle` | `Offset`, `Handle` (resume a stream) |
| `subscribe: false` | `Live = false` |
| `liveSse` | `LiveSse` |
| `log: 'changes_only'`, `requestSnapshot`, `fetchSnapshot` | `Log = LogMode.ChangesOnly`, `RequestSnapshotAsync`, `FetchSnapshotAsync` |
| `parser`, `transformer`, `columnMapper` (`snakeCamelMapper()`, `snakeCamelMapper(schema)`) | `Parsers`, `Transformer`, `ColumnMapper` (`ColumnMapper.SnakeCamel`, `ColumnMapper.SnakeCamelFor(columns)`) |
| `whereExpr`, `orderByExpr`, `compileExpression`, `compileOrderBy` | `SubsetParams.WhereExpr`/`OrderByExpr`, `SubsetExpression.ToSql`, `SubsetOrderBy.ToSql` |
| `runtimeVisibility`, wake detection | `RuntimeVisibility` (`AddElectricBrowserVisibility()` in `LiveSet.ElectricSql`); wake detection is automatic outside the browser |
| `isVisibleInSnapshot`, `ELECTRIC_PROTOCOL_QUERY_PARAMS`, `warnOnHttp` | `SnapshotMetadata.IsVisible`, `ElectricProtocol.QueryParameters`, `WarnOnHttp` |
| `backoffOptions`, `liveRequestTimeoutMs`, `signal` | `Backoff`, `LiveRequestTimeout`, `DisposeAsync()` |
| `onError` returning `{ params, headers }` or nothing | `OnError` returning `RetryOptions` or `null` |
| `stream.subscribe(cb, onError)` | `stream.Subscribe(handler, onError)`; also `IObservable<IReadOnlyList<ShapeMessage>>` |
| `isUpToDate`, `lastOffset`, `shapeHandle`, `isConnected`, `isLoading`, `lastSyncedAt`, `forceDisconnectAndRefresh` | same names as properties / `ForceDisconnectAndRefreshAsync` |
| `new Shape(stream)`, `shape.rows`, `shape.currentRows`, `shape.subscribe` | `new Shape<TRow>(stream, typeInfo)`, `GetRowsAsync`, `CurrentRows`, `Subscribe`; also `IObservable<ShapeState<TRow>>` |
| `getShapeStream`, `getShape`, `preloadShape` (React) | `IElectricClient.GetShapeStream`, `GetShape`, `PreloadShapeAsync` (+ `ShapeDefinition<TRow>`) |
| `matchStream` / `txid` handoff | `WaitForTxIdAsync(ulong txid)` on `Shape<TRow>` and `ShapeStream` |
| `FetchError`, `MissingHeadersError`, `ParserNullValueError` | `ElectricFetchException`, `ElectricMissingHeadersException`, `ElectricParseException` |

## Behavior

- **Retries.** Network errors, 5xx and 429 (honoring `Retry-After`) retry with jittered exponential backoff.
  Other errors go to `OnError`; without a handler they stop the stream and reach subscribers (`Shape.Error`,
  `IObserver.OnError`, `ShapeStream.Completion`).
- **Consistency.** A long-poll body is read completely before the offset advances, and SSE messages are applied only
  at `up-to-date` boundaries, so a dropped connection never skips or half-applies changes.
- **Rotation.** On `409`/`must-refetch` the shape transitions back to syncing without flashing an empty intermediate
  state to existing subscribers, refetches with the new handle, and publishes the fresh snapshot with `IsReset = true`
  once caught up.
- **Caching.** `GetShapeStream`/`GetShape` share one stream per equal `ShapeStreamOptions` (a record, compared by
  value). A cached stream lives while something observes it. After 30s with no observers its connection closes
  (rows, offset and handle are kept, and the next observer reconnects with one catch-up request). After 10 min idle,
  or beyond 100 idle streams, it is dropped. Streams that stopped with an error are dropped as soon as they're idle,
  so the next use retries. Tune or disable this with `ElectricClientOptions.Cache` (`null` keeps streams forever,
  like the React hooks, whose cache only lives as long as a browser tab).
- **Ownership.** Shapes from `GetShape` are shared and owned by the client: calling `Dispose()` on one does
  nothing (the cache disposes it on eviction). Streams from `CreateShapeStream` are yours to dispose.
- **Bad rows.** A row that doesn't deserialize into `TRow` (say an `infinity` timestamp in a `DateTimeOffset`) is
  skipped and logged; `ShapeState.Error` is reserved for a stream that stopped.
- **Secrets in diagnostics.** `secret`, `token`, `api_key` and similar query values are redacted from exception
  messages, `ElectricFetchException.Url` and logs.
- **Resilience handlers.** Don't put `AddStandardResilienceHandler()` (10 s attempt timeout) on the Electric client:
  it would abort every long poll. The stream already retries with backoff.
- **Long-lived handles.** Don't keep a `Shape<TRow>` from `GetShape` in a singleton; it can be evicted. Keep
  `client.ObserveShape(shape)` instead, which looks the cached shape up on every subscription.
- **Keyed & projected views.** `shape.IndexBy(r => r.Id)` keeps a dictionary by your own key, updated incrementally;
  `shape.Select(s => s.Rows.Count)` emits only when the projected value changes.
- **SSE.** Opt in with `LiveSse`. If SSE connections keep closing immediately without data (a buffering proxy), the
  stream falls back to long polling. Unlike the TypeScript client, connections that close right after delivering a
  catch-up batch (normal Electric behavior when a request starts behind the log head) don't count toward the fallback.
- **Prefetching.** During the initial sync, up to two chunks are fetched ahead.
- **Sleep and background.** Outside the browser, a clock-drift check reconnects right after the machine wakes. In
  Blazor WebAssembly, `AddElectricBrowserVisibility()` (in `LiveSet.ElectricSql`) pauses streams in hidden tabs and catches up when shown.
- **Secrets.** `ElectricClientOptions.Secret` is sent as the `secret` query parameter. `SecretHeaderName` sends it
  in a header instead for proxies that expect one (not in the browser, where it always uses the query string).
  Do not ship the secret to browsers; front Electric with an authorizing proxy instead.

Values arrive typed by column type: integers, `float`/`numeric` (exact digits, any magnitude), `bool`, `json`/`jsonb`,
`bytea` (hex and escape → Base64, so `byte[]` works), arrays, and `timestamp`/`timestamptz` (parsed by .NET; values it
can't represent, like `infinity` or BC dates, stay strings).

Like the TypeScript `ShapeStream`/`Shape`, move-in/move-out events for subquery shapes are passed through as
`EventMessage`s but not applied to rows.
