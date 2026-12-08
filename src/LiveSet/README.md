# LiveSet

Reactive, normalized client tables for `.NET 10` in the spirit of [TanStack DB](https://tanstack.com/db), built on `DynamicData` and `System.Reactive`.

- **Pluggable sync sources:** ElectricSQL shapes (`LiveSet.ElectricSql`), HTTP/REST pull & polling (`.Fetch`), in-memory/custom stores (`.Local`), and `localStorage`/`sessionStorage` (`LiveSet.BrowserStorage`).
- **Shared truth, scoped intent:** Synced rows live in ref-counted, value-keyed collections; optimistic mutations, `VisibleWhen` rules, and user identity live in scoped `ILiveTable<TRow, TKey>` views.
- **Incremental relational queries:** `Where` (static or bound to `ReactiveVar<T>`), equality indexes (`LiveIndex`), `Select`, O(1) hash-indexed `LeftJoin` / `LeftJoinOptional` / `InnerJoin`, `Watch(key)`, and AOT-safe `LiveOrder`.
- **Exact optimistic replay:** Pending updates store pure `Func<TRow, TRow>` transforms rather than full-row snapshots, so mid-stack rollbacks and concurrent upstream edits to untouched columns resolve accurately.
- **Trimming & Native AOT clean:** Targets `net10.0` with `IsAotCompatible=true` and zero runtime expression compilation.

---

## Connectors & Registration

```csharp
using LiveSet;

builder.Services.AddLiveSet()
    // 1. HTTP / async pull source (per scope by default)
    .AddTable<Project, Guid>(p => p.Id, t => t
        .Fetch(
            async (sp, ct) => await sp.GetRequiredService<IProjectApi>().ListAsync(ct),
            o => o.PollEvery(TimeSpan.FromSeconds(30)))
        .OnUpdate(async ctx =>
        {
            var api = ctx.Services.GetRequiredService<IProjectApi>();
            await api.RenameAsync(ctx.Key, ctx.Modified!.Name, ctx.CancellationToken);
            await ctx.RefetchAsync(); // pulls fresh snapshot before dropping optimistic state
        }))

    // 2. Scoped in-memory or custom ILocalStore<TRow> source
    .AddTable<DraftFilter, string>(d => d.Id, t => t
        .Local([new DraftFilter("default", ShowCompleted: false)]));
```

| Connector | Package | Can be `.Shared()` | Optimistic Handoff |
| --- | --- | --- | --- |
| `.Shape(...)` | `LiveSet.ElectricSql` | Yes | `await ctx.WaitForTxAsync(txid)` (`ulong` Postgres txid) |
| `.Fetch(...)` | `LiveSet` | Yes (then creates a DI scope per fetch) | `await ctx.RefetchAsync()` (or `await table.RefreshAsync()`) |
| `.Local(...)` | `LiveSet` | No | Automatic (commits to memory / `ILocalStore<TRow>`) |
| `.LocalStorage(...)` / `.SessionStorage(...)` / `.IndexedDB(...)` | `LiveSet.BrowserStorage` | No | Automatic (serializes via `JsonTypeInfo<TRow>`) |

Every table is per scope by default: each Blazor Server circuit, WebAssembly app or test scope syncs and holds its own
rows, as each tab does in TanStack DB. `.Shared()` is a performance option for large tables read by many circuits: the
synced rows are pooled process-wide and only pending changes and queries stay per circuit. It lives in the
[`LiveSet.Sharing`](../LiveSet.Sharing/README.md) package.

### Resolving Tables in DI

- **Components & per-request/per-circuit code** inject **`ILiveTable<TRow, TKey>`** (scoped) and **`ILiveTransactions`** (scoped).
- **Trusted singleton/background services** inject **`ILiveCollection<TRow, TKey>`** (fixed sources) or **`ILiveCollectionSource<TRow, TKey>`** (calling `using var lease = source.Acquire(...)` for user-partitioned sources). Both exist only for `.Shared()` tables (`LiveSet.Sharing`). Never inject `ILiveTable` into a singleton.

---

## Incremental Queries

`ILiveTable<TRow, TKey>` and `ILiveCollection<TRow, TKey>` compose directly with LINQ-style `LiveStream<T, TKey>` operators (and expose raw `IObservable<IChangeSet<TRow, TKey>>` via `Connect()` when you want any DynamicData operator, then `.ToLiveStream(table)`):

```csharp
var search = new ReactiveVar<string>("");

LiveStream<TodoRowView, Guid> stream = todos
    .Where(search, (todo, term) => todo.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
    .LeftJoin(projects, todo => todo.ProjectId, (todo, project) => new TodoRowView(todo, project?.Name))
    .Select(view => view with { ProjectName = view.ProjectName ?? "Inbox" });

IComparer<TodoRowView> order = LiveOrder
    .By((TodoRowView v) => v.Todo.Done)
    .ThenByDescending(v => v.Todo.CreatedAt);

// Single-row observation (replays current Optional<TRow> immediately):
IObservable<Optional<Todo>> one = todos.Watch(todoId);
```

### Equality indexes

Many live queries that each pick one value (one project's todos, one thread's messages) are cheaper through an index
than through a predicate: the rows are grouped once and each query reads only its group.

```csharp
static readonly LiveIndex<Todo, Guid> ByProject = new(todo => todo.ProjectId);

LiveStream<Todo, Guid> inProject = todos.Where(ByProject.Is(projectId));   // or a ReactiveVar<Guid>
```

The index is built on first use and dropped when its last query unsubscribes (spec §7.4).

---

## Optimistic Mutations, Batches & Actions

Update lambdas must be **pure** (they replay whenever the key's synced row or pending transaction stack changes), and persistence handlers should write **only the fields mutated by that intent**:

```csharp
// Single-row optimistic mutations (start persisting immediately):
LiveTransaction tx1 = todos.Insert(new Todo(Guid.NewGuid(), "Ship docs", Done: false, ProjectId: null));
LiveTransaction tx2 = todos.Update(id, t => t with { Done = !t.Done });
LiveTransaction tx3 = todos.Delete(id);

// Multi-row atomic batch on one table (uses inline persist callback or the table's .OnBatch(...) handler):
LiveTransaction batchTx = todos.Batch(
    batch =>
    {
        foreach (var doneId in completedIds)
            batch.Delete(doneId);
    },
    persist: async ctx =>
    {
        var api = ctx.Services.GetRequiredService<ITodoApi>();
        var txid = await api.DeleteManyAsync(ctx.Mutations.Select(m => m.Key).ToArray(), ctx.CancellationToken);
        await ctx.WaitForTxAsync(txid);
    });

// Cross-table transaction or reusable domain action (inject ILiveTransactions or register via builder.AddAction<TInput>):
LiveTransaction moveTx = transactions.Execute(
    mutate: tx =>
    {
        tx.Update(todos, todoId, t => t with { ProjectId = targetProjectId });
        tx.Update(projects, targetProjectId, p => p with { OpenCount = p.OpenCount + 1 });
    },
    persist: async ctx =>
    {
        var api = ctx.Services.GetRequiredService<ITodoApi>();
        var txid = await api.MoveTodoAsync(todoId, targetProjectId, ctx.CancellationToken);
        await ctx.WaitForTxAsync(todos, txid);
        await ctx.WaitForTxAsync(projects, txid);
    });
```

---

## Testing

`LiveSet.Testing` ships `InMemoryLiveSync<TRow, TKey>` (`ILiveSync` + `ITxFence<long>`) and `InMemoryLiveSource<TRow, TKey>` (`.InMemory(source)`) for deterministic unit testing of queries, fence ordering, rollbacks, and identity switches without a database or network. For normal in-memory app state, use `.Local(...)`.
