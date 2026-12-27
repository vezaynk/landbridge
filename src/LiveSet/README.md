# LiveSet

Reactive, query-driven client tables for .NET and Blazor in the spirit of [TanStack DB](https://tanstack.com/db), built on [`DynamicData`](https://github.com/reactivemarbles/DynamicData) and `System.Reactive`.

- **Normalized live tables** kept in sync by pluggable connectors (ElectricSQL shapes, Supabase, PostgREST, HTTP pull/poll, `localStorage`/`IndexedDB`, or in-memory local state).
- **Incremental relational queries** — `Where`, `Filter`, `OrderBy`/`Take`/`Skip`, `GroupBy` with `Count`/`Sum`/`Average`/`Min`/`Max`, `LeftJoin`/`LeftJoinOptional`/`InnerJoin` (with automatic batched foreign-key `IN (...)` pushdown on `.OnDemand()` / `.Progressive()` parent tables), and $O(1)$ `LiveIndex` / `.AddIndex(...)` lookups that recompute only on affected rows.
- **Query-driven sync** — `Eager` (default), `.OnDemand()` (pushes predicates/sorts/slices and join foreign-key batches to the source and evicts unused rows), and `.Progressive()` (fast initial subset paint while full sync completes in the background).
- **Optimistic transactions with exact rollback** — single-row mutations, multi-row batches, cross-table transactions, manual multi-step draft transactions (`BeginDraft`), reusable domain actions, and debounced/throttled/queued paced mutations with zero-flicker fence handoff.
- **Trimming & Native AOT clean** (`net10.0`, `IsAotCompatible=true`, source-generated `System.Text.Json`).

📖 **[Full User & Connector Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md)** · **[Architecture Specification](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-spec.md)** · **[TodoMVC Sample](https://github.com/vezaynk/landbridge/tree/master/samples/LiveSet.TodoMvc)**

---

## Packages

| Package | Role |
|---|---|
| **`LiveSet`** | Core tables, incremental queries & joins, `LiveSubset` AST, `LiveIndex`, `ReactiveVar<T>`, optimistic transactions, paced mutations, and `.Local()` tables. |
| **`LiveSet.Blazor`** | `LiveComponentBase`, `LiveBinder`, `LiveQuery` / `LiveRow` / `LiveValue` / `ReactiveVar` / `PacedMutations` hooks, an analyzer that checks query inputs, auth identity, and AOT prerender seeding. |
| **`LiveSet.ElectricSql`** | [ElectricSQL](https://electric-sql.com) shape connector (`.Electric(...)`), Postgres `txid` read-your-writes fence (`ITxFence<ulong>`), SQL subset pushdown, and WASM tab-visibility pausing. |
| **`LiveSet.Fetch`** | Pull/polling connector (`.Fetch(...)`) with per-user/tenant partition sharing, post-mutation revalidation, and zero-flicker direct writes (`WriteUpsert` / `WriteDelete` / `WriteBatch`). |
| **`LiveSet.Postgrest`** | [PostgREST](https://postgrest.org) connector (`.Postgrest(...)`): a `.Fetch(...)` table whose filters, order and pages run on the server, and that saves without handlers. |
| **`LiveSet.Supabase`** | [Supabase](https://supabase.com) connector (`.Supabase(...)`): PostgREST snapshots and writes, Realtime changes, query subset pushdown, and row level security per user. |
| **`LiveSet.BrowserStorage`** | Local tables persisted in browser `localStorage`, `sessionStorage`, or `IndexedDB` with automatic cross-tab sync. |
| **`ElectricSql`** | Standalone AOT-clean .NET client for ElectricSQL v1 HTTP Shapes (`/v1/shape` + `live_sse`). |
| **`ElectricSql.AspNetCore`** | ASP.NET Core authorizing shape proxy (`MapElectricShapes`) so browsers never hold the Electric secret. |

```bash
dotnet add package LiveSet
dotnet add package LiveSet.Blazor        # optional: Blazor hooks + analyzer
dotnet add package LiveSet.ElectricSql   # or LiveSet.Supabase / LiveSet.Postgrest / LiveSet.Fetch / LiveSet.BrowserStorage
```

---

## Quick Start

### 1. Define immutable row records and register tables

Rows are immutable records compared by value. Register `LiveSet` and attach a connector and optional persistence handlers to each table:

```csharp
using LiveSet;
using LiveSet.Blazor;
using LiveSet.Fetch;

public sealed record Project(Guid Id, string Name);
public sealed record Todo(Guid Id, Guid? ProjectId, Guid OwnerId, string Title, bool Done, DateTimeOffset CreatedAt);

builder.Services.AddCascadingAuthenticationState(); // or any AuthenticationStateProvider
builder.Services.AddLiveSet()
    .AddBlazor() // reads AuthenticationStateProvider for ILiveUser + registers LiveSeedState
    .AddTable<Project, Guid>(p => p.Id, table => table
        .Fetch((req, ct) => req.Services.GetRequiredService<ApiClient>().GetProjectsAsync(ct)))
    .AddTable<Todo, Guid>(t => t.Id, table => table
        .Fetch(
            (req, ct) => req.Services.GetRequiredService<ApiClient>().GetTodosAsync(ct),
            o => o.PollInterval = TimeSpan.FromSeconds(30))
        .OnInsert(async ctx =>
        {
            var saved = await ctx.Services.GetRequiredService<ApiClient>()
                .CreateTodoAsync(ctx.Row, ctx.CancellationToken);
            ctx.WriteUpsert(saved); // direct synced handoff without re-pulling the table
        })
        .OnUpdate(async ctx =>
        {
            var saved = await ctx.Services.GetRequiredService<ApiClient>()
                .SetTodoDoneAsync(ctx.Key, ctx.Row.Done, ctx.CancellationToken); // what changed, not the whole row
            ctx.WriteUpsert(saved);
        })
        .OnDelete(async ctx =>
        {
            await ctx.Services.GetRequiredService<ApiClient>()
                .DeleteTodoAsync(ctx.Key, ctx.CancellationToken);
            ctx.WriteDelete(ctx.Key);
        }))
    // Local UI state works with the exact same query & transaction APIs:
    .AddTable<DraftFilter, string>(d => d.Id, table => table.Local())
    // Shared by every user of this server, in memory (anyone can change it):
    .AddTable<Presence, Guid>(p => p.UserId, table => table.Local().Public());
```

With **ElectricSQL** (`LiveSet.ElectricSql`), register `AddElectricSql(...)` and configure `.Electric(...)`; persistence handlers send mutations to your API and await the Postgres `txid` on the shape stream so the optimistic overlay retires on the exact frame the replicated row lands:

```csharp
builder.Services.AddElectricSql(o => o.BaseUri = new Uri("https://app.example.com/electric"));
builder.Services.AddLiveSet()
    .AddBlazor()
    .AddTable<Todo, Guid>(t => t.Id, table => table
        .Electric(ctx => ShapeDefinition.ForTable(
            "todos",
            where: "owner_id = $1",
            whereParams: [ctx.User.FindFirst("sub")!.Value],
            typeInfo: AppJson.Default.Todo))
        .OnUpdate(async ctx =>
        {
            var result = await ctx.Services.GetRequiredService<ApiClient>()
                .SetTodoDoneAsync(ctx.Key, ctx.Row.Done, ctx.CancellationToken);
            await ctx.WaitForTxAsync(result.TxId); // pg_current_xact_id(), as long or ulong
        }));
```

### 2. Query and mutate in Blazor (`LiveSet.Blazor`)

Components re-render **only** when a query's final projected output (or observed status) changes, and every subscription is released synchronously on disposal:

```razor
@inherits LiveComponentBase
@inject ILiveTable<Todo, Guid> Todos
@inject ILiveTable<Project, Guid> Projects

<input @bind="_search" @bind:event="oninput" placeholder="Search…" />

@if (todos.Error is { } error)
{
    <p>Couldn't load: @error.Message</p>
}
else if (todos.IsLoading)
{
    <p>Loading…</p>
}
else
{
    @foreach (var item in todos)
    {
        <div>
            <input type="checkbox"
                   checked="@item.Todo.Done"
                   @onchange="() => Toggle(item.Todo.Id)" />
            <span>@item.Todo.Title</span>
            @if (item.ProjectName is not null)
            {
                <small>(@item.ProjectName)</small>
            }
        </div>
    }
}

@code {
    private string _search = "";

    private LiveQuery<(Todo Todo, string? ProjectName)> todos => RenderQuery();

    private LiveQuery<(Todo Todo, string? ProjectName)> RenderQuery()
    {
        var search = ReactiveVar(_search);
        return LiveQuery(
            (Todos, Projects, search),
            static x => x.Todos
                .Where(t => t.Title.Contains(x.search.Value, StringComparison.OrdinalIgnoreCase))
                .LeftJoin(x.Projects, t => t.ProjectId, (t, p) => (Todo: t, ProjectName: p?.Name)),
            order: LiveOrder.ByDescending(((Todo Todo, string? ProjectName) x) => x.Todo.CreatedAt));
    }

    private void Toggle(Guid id) =>
        TrackMutation(Todos.Update(id, t => t with { Done = !t.Done }));
}
```

### 3. Query outside Blazor (services, view-models, console/desktop)

Every `ILiveTable<TRow, TKey>` and `LiveStream<T, TKey>` is a standard `IObservable<IChangeSet<T, TKey>>`:

```csharp
using var search = new ReactiveVar<string>("");

using var subscription = todos
    .Where(t => !t.Done && t.Title.Contains(search.Value, StringComparison.OrdinalIgnoreCase))
    .OrderBy(t => t.CreatedAt)
    .Take(25)
    .Subscribe(changeSet =>
    {
        // Incremental DynamicData adds, updates, moves, and removes
    });

// Load the rows once, for example in an endpoint or a job:
IReadOnlyList<Todo> open = await todos.Where(t => !t.Done).OrderBy(t => t.Title).ToListAsync(cancellationToken);

// Point reads & single-key streams:
if (todos.TryGet(todoId, out var current)) { /* ... */ }
if (todos.TryDelete(todoId, out var tx)) { await tx; } // Delete throws if the row is gone
IReadOnlyList<Todo> allVisible = todos.Snapshot();
IObservable<Optional<Todo>> watched = todos.Watch(todoId);
```

---

## Querying, Joins & Indexes

### `Where` vs `Filter` vs `Query(LiveSubset)`

| Operator | Input | Pushdown & Evaluation |
|---|---|---|
| `table.Where(expr)` | `Expression<Func<TRow, bool>>` or `IObservable<Expression<Func<TRow, bool>>?>` | Translates supported comparisons, string ops, `Contains`/`IN`, `&&`/`\|\|`/`!`, and null checks into a normalized `LiveSubset` for `.OnDemand()` / `.Progressive()` sources (with stale-while-revalidate when reactive expressions change), and **always** evaluates the full C# predicate in memory. |
| `table.Filter(fn)` | `Func<TRow, bool>` (+ up to 3 `IObservable<T>` parameters) | Runs arbitrary C# strictly in memory without changing the pushed-down subset cache key (withholds server `Take`/`Skip` so client filtering happens before Top-N). |
| `table.Query(subset)` | `LiveSubset` or `IObservable<LiveSubset>` | Drives filtering, ordering, and pagination directly from runtime ASTs (data grids, filter builders, SDUI), supporting `.DynamicColumns(...)` for dictionary-backed rows. |

### Relational joins

`LeftJoin`, `LeftJoinOptional` (supporting both class and value-type parent rows via `Optional<TRight>`), and `InnerJoin` maintain reverse foreign-key lookup maps incrementally in $O(1)$ per parent or child delta and merge tracked loading/error sources automatically. When joining against an `.OnDemand()` or Phase-1 `.Progressive()` parent table, LiveSet automatically batches the active distinct non-null foreign keys into a sorted `LiveWhereNode.In(pkColumn, keys)` subset lease (with stale-while-revalidate retention across reactive pagination so surviving parent rows never flicker):

```csharp
var enriched = todos
    .Where(t => !t.Done)
    .LeftJoin(projects, t => t.ProjectId, (todo, project) => new TodoView(todo, project?.Name))
    .InnerJoin(users, v => v.Todo.OwnerId, (view, owner) => view with { OwnerName = owner.DisplayName });
```

### Client indexes (`.AddIndex(...)`, `LiveIndexer` & `LiveIndex`)

Register client-side indexes directly on a table with `.AddIndex(...)` so standard `Where` predicates, `OrderBy` + `Take`/`Skip` Top-K slices, reactive `ReactiveVar<T>` parameters, and `Query(LiveSubset)` ASTs automatically route through lazy, reference-counted in-memory indexes on `Eager` and synced `.Progressive()` tables without changing query call sites:

```csharp
builder.Services.AddLiveSet()
    .AddTable<Todo, Guid>(t => t.Id, table => table
        .Fetch(...)
        .AddIndex(t => t.ProjectId)                                                // O(1) hash (==, is null, multi-item IN)
        .AddIndex(t => t.OwnerEmail, LiveIndexer.Hash(StringComparer.OrdinalIgnoreCase))
        .AddIndex(t => t.CreatedAt, LiveIndexer.Ordered)                           // SortedSet (<, <=, >, >=, intervals, OrderBy + Take)
        .AddIndex(t => t.Tags, LiveIndexer.Elements<string>())                     // Inverted multi-value (t.Tags.Contains(tag))
        .AddIndex(t => t.Title, LiveIndexer.Prefix)                                // SortedSet prefix slice (StartsWith / Equals)
        .AddIndex(t => t.Title, LiveIndexer.Trigram));                             // Span-probed 3-gram index (Contains >= 3 chars)

// Automatically routes through the optimal registered index (and runs Top-K directly off Ordered cursors):
LiveTableQuery<Todo, Guid> recent = todos
    .Where(t => t.CreatedAt >= since.Value && !t.Done)
    .OrderByDescending(t => t.CreatedAt)
    .Take(25);
```

Consumers can also plug in custom single-threaded data structures (with zero Rx, locking, or AST parsing) by implementing `ILiveEqualityIndexer<TValue>`, `ILiveRangeIndexer<TValue>`, `ILiveMultiValueIndexer<TCollection, TElement>`, or `ILiveTextIndexer` (setting `IsCandidateOnly => true` for candidate/approximate stores so LiveSet verifies the exact C# predicate over returned keys).

You can still declare a standalone `LiveIndex<TRow, TValue>` with `LiveIndex.By(...)` (or `new LiveIndex<TRow, TValue>(Func<TRow, TValue>)` for computed C# keys on `Eager` / `.Progressive()` tables) and query it explicitly via `todos.Where(TodosByProject.Is(selectedProjectId))`.

### Runtime expression streams, filter ASTs & dynamic columns

When filter structure is composed dynamically at runtime rather than via a single static lambda, LiveSet supports both reactive `System.Linq.Expressions` trees and untyped `LiveSubset` ASTs:

```csharp
// 1. Reactive LINQ expression trees (e.g., optional filter chips or Expression.AndAlso builders; null matches all rows):
using var activePredicate = new ReactiveVar<Expression<Func<Todo, bool>>?>(t => !t.Done);
LiveTableQuery<Todo, Guid> filteredTodos = todos.Where(activePredicate);

// 2. Untyped LiveSubset ASTs + dictionary-backed dynamic columns (data grids, JSON filter descriptors, SDUI):
builder.Services.AddLiveSet()
    .AddTable<DynamicRecord, Guid>(r => r.Id, t => t
        .Fetch(...)
        .DynamicColumns(r => r.Fields)
        .OnDemand(o => o.TrustSourceOrdering = true));

var subset = new LiveSubset(
    where: LiveWhereNode.And(
        LiveWhereNode.Compare("status", LiveComparisonOperator.Equal, "open"),
        LiveWhereNode.Compare("priority", LiveComparisonOperator.GreaterThanOrEqual, 2)),
    orderBy: [new LiveOrderClause("created_at", LiveSortDirection.Descending)],
    limit: 50,
    offset: 0);

LiveTableQuery<DynamicRecord, Guid> stream = records.Query(subset);
```

---

## Sync Modes

Configure sync behavior per table on `LiveTableBuilder<TRow, TKey>`:

- **Eager (default):** Syncs the full source/shape upfront and runs all queries purely in memory.
- **`.OnDemand(options => ...)`:** Starts empty, requests only the `LiveSubset` slices required by currently mounted queries (collapsing identical subsets across scopes), switches reactive parameters with stale-while-revalidate continuity, and evicts unreferenced rows when queries dispose.
- **`.Progressive(options => ...)`:** Fetches active query subsets immediately for fast first paint while syncing the full source in the background, then transitions seamlessly to in-memory eager evaluation.

Use `.JsonContract(AppJson.Default.Todo)` (or `.PrerenderSeed(...)`) and `.Column(t => t.CreatedAt, "created_at")` to map C# properties to connector column names without reflection.

---

## Optimistic Mutations, Transactions & Pacing

Every mutation applies optimistically right away and rolls back cleanly if persistence throws, a fence times out, or the user's context switches mid-flight.

> **Pure update lambdas:** Pass pure, deterministic transforms to `Update(key, row => row with { ... })`. Until the save finishes, the fields your update changed keep the values it gave them, and every other field shows what the server sends. LiveSet runs the lambda again only if an earlier change it was made on fails to save.

### Single-table batches & cross-table transactions

```csharp
// Atomic single-table batch (uses OnBatch or an inline persist callback):
todos.Batch(batch =>
{
    batch.Update(id1, t => t with { Done = true });
    batch.Delete(id2);
});

// Atomic cross-table transaction via ILiveTransactions:
transactions.Execute(
    mutate: tx =>
    {
        tx.Insert(projects, newProject);
        tx.Insert(todos, starterTodo);
    },
    persist: async ctx =>
    {
        var resp = await api.CreateProjectWithStarterTodoAsync(newProject, starterTodo, ctx.CancellationToken);
        ctx.WriteUpsert(projects, resp.Project);
        ctx.WriteUpsert(todos, resp.Todo);
    });
```

### Manual draft transactions (`BeginDraft`)

For multi-step wizards, modal editors, and complex forms where optimistic edits should appear immediately across live queries and joins without persisting until the user clicks **Save**, open a `LiveDraftTransaction` with `transactions.BeginDraft(...)`:

```csharp
using var draft = transactions.BeginDraft(async ctx =>
{
    var resp = await api.SaveWizardAsync(
        ctx.MutationsFor(projects),
        ctx.MutationsFor(todos),
        ctx.CancellationToken);
    ctx.WriteUpsert(projects, resp.Project);
    ctx.WriteBatch(todos, b => b.UpsertRange(resp.Todos));
});

// Stage as many optimistic steps as needed while remaining in LiveTransactionState.Pending:
draft.Mutate(tx => tx.Insert(projects, draftProject));
draft.Mutate(tx => tx.Insert(todos, draftStarterTodo));

// Persist all staged steps atomically (or call draft.Rollback(); disposing while Pending also auto-rolls back):
await draft.CommitAsync();
```

### Reusable domain actions (`LiveAction<TInput>`)

Register domain commands in DI with `.AddAction<TInput>(mutate, persist)` and inject `LiveAction<TInput>` directly into components or services.

### Paced mutations (`Debounce`, `Throttle`, `Queue`)

For high-frequency interactions (sliders, inline text editing, drag-and-drop reordering), `CreatePacedMutations` (or `PacedMutations` in Blazor) applies every optimistic change immediately while coalescing or serializing network persistence:

```csharp
using var rename = transactions.CreatePacedMutations<(Guid Id, string Title)>(
    onMutate: (input, tx) => tx.Update(todos, input.Id, t => t with { Title = input.Title }),
    persist: async ctx =>
    {
        // Debounce merges rapid edits into one persist call:
        var latest = ctx.MutationsFor(todos)[^1];
        var saved = await api.RenameTodoAsync(latest.Key, latest.Row.Title, ctx.CancellationToken);

        // LiveSet.Fetch direct write (or await ctx.RefreshAsync(todos)):
        ctx.WriteUpsert(todos, saved);
        // On LiveSet.ElectricSql (.Electric) tables, await the Postgres txid instead:
        // await ctx.WaitForTxAsync(todos, saved.TxId);
    },
    strategy: LivePacingStrategy.Debounce(TimeSpan.FromMilliseconds(300)));

rename.Mutate((todoId, "Draft 1"));
rename.Mutate((todoId, "Final title")); // optimistic UI updates instantly; one API call fires after 300ms
```

---

## Multi-Tenant Context & Named Tables

- **Reactive context partitioning (`WithContext`):** Combine `ILiveUser` with reactive scope values (workspace, tenant, locale) so tables switch sources automatically and isolate shared `.Fetch(...)` caches by `LiveContext.PartitionKey`:

  ```csharp
  public static readonly LiveContextKey<string> WorkspaceId = new("workspace");

  builder.Services.AddLiveSet()
      .WithContext(WorkspaceId, sp => sp.GetRequiredService<WorkspaceState>().CurrentWorkspaceId)
      .AddTable<Todo, Guid>(t => t.Id, t => t.Fetch((req, ct) =>
      {
          var ws = req.Context.Get(WorkspaceId)!;
          return api.GetWorkspaceTodosAsync(ws, ct);
      }));
  ```

- **Named (keyed) tables:** Register multiple tables sharing the same `(TRow, TKey)` row contract and inject them via `[FromKeyedServices("archived")] ILiveTable<Todo, Guid>`:

  ```csharp
  builder.Services.AddLiveSet()
      .AddTable<Todo, Guid>("active", t => t.Id, t => t.Fetch(...))
      .AddTable<Todo, Guid>("archived", t => t.Id, t => t.Fetch(...));
  ```

---

## Testing

Use `LiveSet.Testing.InMemoryLiveSource<TRow, TKey>` to script server sync batches, resets, subset loads, txid fences, and errors deterministically in unit tests without network or timers, or configure `.Local(initialRows)` for self-contained component tests. See the [Testing section of the LiveSet Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md#9-testing-liveset-applications) for complete recipes.
