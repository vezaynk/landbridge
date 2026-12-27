# LiveSet User & Connector Guide

LiveSet is an AOT-compatible, reactive relational client state layer for .NET 10 and Blazor, modeled on [TanStack DB](https://tanstack.com/db) and built on [`DynamicData`](https://github.com/reactivemarbles/DynamicData) and `System.Reactive`.

This guide walks through LiveSet from first principles to advanced multi-table transactions, query-driven subset pushdown, Blazor prerender seeding, and custom connector authoring. For low-level design invariants, see the [Architecture Specification](liveset-spec.md).

---

## Contents

1. [Mental Model](#1-mental-model)
2. [Choosing a Connector & Sync Mode](#2-choosing-a-connector--sync-mode)
3. [Registering & Configuring Tables](#3-registering--configuring-tables)
4. [Querying, Joins, Indexes & Runtime ASTs](#4-querying-joins-indexes--runtime-asts)
5. [Optimistic Mutations, Transactions & Pacing](#5-optimistic-mutations-transactions--pacing)
6. [Blazor Integration (`LiveSet.Blazor`)](#6-blazor-integration-livesetblazor)
7. [Authentication, Multi-Tenancy & Context Partitioning](#7-authentication-multi-tenancy--context-partitioning)
8. [Writing a Custom Connector](#8-writing-a-custom-connector)
9. [Testing LiveSet Applications](#9-testing-liveset-applications)

---

## 1. Mental Model

```mermaid
flowchart LR
    subgraph Shared["Shared Upstream (per Partition / Shape)"]
        Conn["Connector (ElectricSql / Fetch / Custom)"]
    end

    subgraph Scope["DI Scope (Blazor Circuit / WASM App / Test)"]
        Synced["Synced Rows"]
        Overlay["Optimistic Overlay (Pending Transactions)"]
        Effective["Effective Rows (DistinctRecords)"]
        Query["Incremental Query / Join / LiveIndex"]
        UI["LiveComponentBase / Subscriber"]

        Synced --> Effective
        Overlay --> Effective
        Effective --> Query --> UI
    end

    Conn -->|"SyncBatch (Upserts, Deletes, IsReset)"| Synced
    Overlay -.->|"Persist + WaitForTxAsync / WriteUpsert"| Conn
```

LiveSet separates **how rows arrive** from **how your application queries and mutates them**:

1. **Tables belong to a DI scope; connectors decide what to share.**
   - In Blazor WebAssembly, the browser tab has one DI scope.
   - In Blazor Server, each interactive SignalR circuit has its own DI scope (and therefore its own optimistic overlay and component subscriptions), while connectors like `LiveSet.ElectricSql` and `LiveSet.Fetch` automatically deduplicate network streams and HTTP pulls across circuits that share the same shape or user/tenant partition.
2. **Rows are immutable records.**
   - Define row DTOs as `sealed record` types with value equality (or supply `.Comparer(...)` when rows contain arrays/collections).
   - LiveSet suppresses no-op updates (`DistinctRecords`) at the table boundary and at the view boundary, preventing phantom component re-renders.
3. **Zero-flicker optimistic handoff.**
   - When you call `table.Insert`, `table.Update`, `table.Delete`, `table.Upsert`, `table.Batch`, or `ILiveTransactions.Execute`, the optimistic change appears synchronously in every query over that table.
   - Your persistence handler writes to your backend and awaits read-your-writes confirmation (`ctx.WaitForTxAsync(txid)` on ElectricSQL, or `ctx.WriteUpsert(savedRow)` / automatic refetch on `LiveSet.Fetch`). The optimistic overlay retires in the exact same turn that the synced row lands — no intermediate revert or flash.
   - If persistence throws or a fence times out, LiveSet rolls back *only* that transaction and keeps any still-pending ones on top of the current synced state. If the user's identity or context switches to a different `LiveSourceRef.Key`, LiveSet aborts *all* pending transactions on that table with `LiveContextChangedException` before attaching the new source.

---

## 2. Choosing a Connector & Sync Mode

### Connectors

| Connector | Package | Best For | Read-Your-Writes Mechanism |
|---|---|---|---|
| **`.Electric(...)`** | `LiveSet.ElectricSql` | Real-time Postgres logical-replication shapes via [ElectricSQL](https://electric-sql.com) (pair with `ElectricSql.AspNetCore` for browser auth). | Return the write's `pg_current_xact_id()` from the handler as a `ulong`, or call `await ctx.WaitForTxAsync(txid)`. |
| **`.Fetch(...)`** | `LiveSet.Fetch` | Existing REST, RPC, or GraphQL endpoints with optional polling or SignalR/SSE invalidation. | Direct `ctx.WriteUpsert(row)` / `ctx.WriteDelete(key)` / `ctx.WriteBatch(...)`, or automatic post-mutation `RefreshAsync()`. |
| **`.Postgrest(...)`** | `LiveSet.Postgrest` | A [PostgREST](https://postgrest.org) API, with optional polling. | Built in: the row PostgREST returns replaces the optimistic one. |
| **`.Supabase(...)`** | `LiveSet.Supabase` | A [Supabase](https://supabase.com) project, used directly from Blazor WebAssembly or Server with row level security. | Built in: the row PostgREST returns replaces the optimistic one. |
| **`.LocalStorage(...)` / `.SessionStorage(...)` / `.IndexedDB(...)`** | `LiveSet.BrowserStorage` | Client-persisted preferences, offline drafts, or local-first browser data with automatic cross-tab sync. | Built-in local persistence (rolls back automatically on quota/storage failure). |
| **`.Local(...)`** | `LiveSet` | Ephemeral per-scope UI state (selection, open drawers, wizard state) or custom `ILocalStore<TRow>` persistence. | Built-in synchronous/store persistence. |
| **`.Local(...).Public()`** | `LiveSet` | Rows that all users of a Blazor Server app share without a database: who is online, a shared board, a demo. | Built in: everyone sees a change at once. |

### Sync Modes

| Mode | Configuration | Behavior | When to Use |
|---|---|---|---|
| **`Eager`** | *(default)* | Syncs the entire shape/endpoint on first subscription and evaluates all queries in memory. | Bounded working sets (< 5,000 rows), reference tables, dashboards where instant local filtering/joins matter most. |
| **`OnDemand`** | `.OnDemand(o => ...)` | Starts empty; translates active `Where` / `OrderBy` / `Take` / `Skip` queries (or `Query(LiveSubset)`) into pushed-down `LiveSubset` requests, collapses identical queries across scopes, keeps previous rows visible during reactive parameter changes, and evicts unreferenced rows when queries dispose. | Large tables, paginated data grids, search views, and memory-sensitive multi-circuit Blazor Server hosts. |
| **`Progressive`** | `.Progressive(o => ...)` | Requests active query subsets immediately for fast first paint while syncing the full source in the background, then transitions to in-memory `Eager` mode once caught up. | Medium tables (thousands of rows) where you want sub-50ms initial render *and* zero-latency local filtering afterwards. |

> **Note:** `.Local()` and `LiveSet.BrowserStorage` tables hold their rows in scope and always use `Eager` mode.

### Rows shared by everyone, without a database

A `.Local()` table belongs to one user's circuit or tab. Add `.Public()`, and the whole server has one set of rows, prerendered pages included:

```csharp
services.AddLiveSet()
    .AddTable<Presence, Guid>(p => p.UserId, t => t.Local().Public());
```

Components use it like any other table, and a change by one user appears for all others at once. Changes are applied one at a time to the current row, so when two users do `Update(id, c => c with { Count = c.Count + 1 })` together, both count.

- **Anyone can change everything.** There is no handler on a server that could refuse a change, so check permissions in your own code before you make it. `VisibleWhen` can hide rows from a user, but doesn't protect them.
- **Rows stay when the component or the user is gone.** Remove what belongs to one visit yourself, for example a presence row in the component's `Dispose(bool disposing)`: `Presence.TryDelete(id, out _);`. And don't add a row in `OnInitialized` of a prerendered page: Blazor runs that once for the first HTML and again in the circuit, and the first row would stay (or make the second insert fail). Add it in `OnAfterRender(firstRender: true)`, which runs only in the circuit.
- **The rows are in this process's memory.** A restart loses them, and with several servers each has its own. For anything that should last, use a database behind one of the other connectors.
- **In WebAssembly it changes nothing,** because every tab is an app of its own.
- A table with a store (`.Local(services => store)`, `.LocalStorage(...)`, `.IndexedDB(...)`) can't be `.Public()`.

---

## 3. Registering & Configuring Tables

Call `services.AddLiveSet()` in `Program.cs` and chain `.AddTable<TRow, TKey>(keySelector, configure)`:

```csharp
using System.Text.Json.Serialization;
using LiveSet;
using LiveSet.Blazor;
using LiveSet.ElectricSql;

[JsonSerializable(typeof(Issue))]
internal partial class AppJson : JsonSerializerContext;

public sealed record Issue(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("project_id")] Guid ProjectId,
    [property: JsonPropertyName("assignee_id")] Guid? AssigneeId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

builder.Services.AddCascadingAuthenticationState(); // or any AuthenticationStateProvider
builder.Services.AddElectricSql(o => o.BaseUri = new Uri("https://app.example.com/electric"));
builder.Services.AddLiveSet()
    .AddBlazor()
    .AddTable<Issue, Guid>(i => i.Id, table => table
        .Electric("issues", typeInfo: AppJson.Default.Issue)
        .PrerenderSeed()                           // enables prerender seeding
        .FenceTimeout(TimeSpan.FromSeconds(15))    // default 15s for WaitForTxAsync
        .Progressive(o =>
        {
            o.TrustSourceOrdering = true;          // push string/enum ORDER BY down to Postgres
        })
        .OnInsert(async ctx => { /* ... */ })
        .OnUpdate(async ctx => { /* ... */ })
        .OnDelete(async ctx => { /* ... */ })
        .OnBatch(async ctx => { /* ... */ }));
```

### `LiveTableBuilder<TRow, TKey>` Reference

- **Named (Keyed) Tables:** Register multiple tables that share the same `(TRow, TKey)` type by passing a service key:
  ```csharp
  builder.Services.AddLiveSet()
      .AddTable<Issue, Guid>("inbox", i => i.Id, t => t.Fetch(...))
      .AddTable<Issue, Guid>("archive", i => i.Id, t => t.Fetch(...));
  ```
  Inject with `[FromKeyedServices("inbox")] ILiveTable<Issue, Guid>` (or `tx.Table<Issue, Guid>("inbox")` inside transactions). `table.Name` exposes the registered name.
- **Column Name Resolution (`.JsonContract`, `.PrerenderSeed`, `.Column`, `.KeyColumn`):**
  - When pushing `LiveSubset` queries to a backend, LiveSet resolves C# properties to wire/database column names in this order:
    1. Explicit `.Column(x => x.UpdatedAt, "updated_at")` mapping.
    2. `[JsonPropertyName]` metadata from `.JsonContract(AppJson.Default.Issue)` or `.PrerenderSeed(AppJson.Default.Issue)` (or the connector's own `JsonTypeInfo<TRow>`, such as `ShapeDefinition.TypeInfo`).
    3. Exact C# property name.
  - The key's column comes from `AddTable`'s key when you write it as `x => x.Id`. For any other form (a method, a `Func` variable), name it with `.KeyColumn(x => x.Id)` or `.KeyColumn("id")`. A key of several columns has to be written there, as `x => (x.TodoId, x.TagId)`. Without the columns, `Watch(key)`, `<LiveRow>` and joins to the table load the whole table, and a `Take` loads every matching row. Each is logged as a warning. A join to a table whose key is several columns always loads that table.
- **Dynamic Dictionary Columns (`.DynamicColumns`):**
  - For extensible or schema-driven entities carrying runtime fields in a dictionary, register `.DynamicColumns(row => row.Attributes)` (or `.DynamicColumns((row, col) => (found, value))`). Both server subset pushdown and LiveSet's in-memory 3-valued SQL `LiveSubset` evaluator will resolve unknown column names through your accessor.
- **Custom Row Equality (`.Comparer`):**
  - C# `record` equality compares arrays and `IReadOnlyList<T>` properties by reference. If a row contains collection properties, provide a value-comparing `IEqualityComparer<TRow>` via `.Comparer(...)` so identical refetches do not trigger updates.
- **Client Defence-in-Depth (`.VisibleWhen`):**
  - `.VisibleWhen((context, row) => ...)` filters synced *and* optimistic rows in memory. Always enforce real access control in your backend / shape definition; use `VisibleWhen` only as client-side defence in depth.

---

## 4. Querying, Joins, Indexes & Runtime ASTs

### Expression-Backed `Where` (Pushdown + In-Memory Guarantee)

Calling `table.Where(...)` directly on an `ILiveTable<TRow, TKey>` returns a `LiveTableQuery<TRow, TKey>` (a subclass of `LiveStream<TRow, TKey>`):

```csharp
var minPriority = new ReactiveVar<int>(2);
var statusFilter = new ReactiveVar<string>("open");

var urgentOpenIssues = issues
    .Where(i => i.Status == statusFilter.Value && i.Priority >= minPriority.Value)
    .OrderByDescending(i => i.Priority)
    .ThenByDescending(i => i.UpdatedAt)
    .Take(50)
    .Skip(0);
```

What happens under the hood:
1. **Reactive parameter capture:** Any `ReactiveVar<T>.Value` read inside the expression tree is detected automatically by walking the expression tree. Updating `statusFilter.Value = "closed"` re-evaluates the predicate and, on `.OnDemand()` / `.Progressive()` tables, requests the new subset while keeping previous rows visible until the new snapshot arrives. You can also pass explicit `IObservable<T>` parameters:
   ```csharp
   issues.Where(statusStream, (i, status) => i.Status == status)
   ```
2. **Subset translation:** Supported fragments (`==`, `!=`, relational `<`, `<=`, `>`, `>=` on numeric, temporal, `bool`, and `Guid` types, `null` checks, `&&`, `||`, `!`, `bool` members, `string.StartsWith`/`Contains`/`EndsWith`/`Equals`, and `collection.Contains(i.Col)`) normalize into a structural `LiveSubset` value record. Relational `<`, `<=`, `>`, `>=` comparisons on `string`, `char`, `enum`, `float`, and `double` broaden conservatively and evaluate in memory so database collation, enum representation, or IEEE 754 `NaN` differences never drop matching rows (equality `==`/`!=` still pushes down).
3. **Conservative broadening vs. Strict mode:** If part of a `Where` expression calls a custom C# helper method that cannot be pushed down, LiveSet safely broadens the pushed-down `LiveSubset` (for example, dropping the untranslatable `AND` conjunct from the server request) and enforces the full C# predicate in memory.
   - Each such fragment is logged once as a warning (category `LiveSet`). Set `o.OnUntranslated = frag => ...` in `.OnDemand(o => ...)` to handle it yourself instead, or use `Filter(...)` if filtering in memory is intended.
   - Set `o.Strict = true` to throw `LiveSubsetTranslationException` whenever a `Where` or `OrderBy` fragment cannot be pushed down, or a `Take`, `Watch` or join needs a key the source can't use.
   - String and `enum` `OrderBy` clauses default to client-side sorting because database collations can differ from .NET ordinal/culture sorting; set `o.TrustSourceOrdering = true` to push string/enum `ORDER BY` and `LIMIT`/`OFFSET` slices to your source.

### What Runs on the Server, and What in Memory

This matters on `.OnDemand()` tables, and on `.Progressive()` ones until they are synced. The result is the same either way. What changes is how many rows are loaded.

| Part of the query | On the server | In memory |
|---|---|---|
| `==`, `!=`, `null` checks, `list.Contains(i.Col)` | Mapped columns against a value | `NaN` and infinity |
| `<`, `<=`, `>`, `>=` | Numbers, dates and times, `Guid`, `bool` | `string`, `char`, `enum`, `float`, `double` |
| `StartsWith`, `EndsWith`, `Contains`, `Equals` on text | With a `StringComparison` that is fixed in the code | With one that varies at run time |
| Column compared with column, your own methods, computed values | | Always |
| `OrderBy` / `ThenBy` a column | Numbers, dates and times, `Guid`, `bool`. `string` and `enum` with `TrustSourceOrdering` | `string` and `enum` otherwise. `float`, `double`, `char`, computed values and custom comparers always |
| `Filter(...)` | | Always |
| `Take` / `Skip` | If all of the query's `Where` and `OrderBy` run there, there is no `Filter(...)`, and the key column is known and can be ordered | Otherwise |

What this means for the rows that are loaded:

- **`Where(a && b)`** with only `a` translatable loads the rows that match `a`.
- **`Where(a || b)`** with only `a` translatable loads the whole table: `b` might match any row.
- **A `Take` that stays in memory** loads every row that matches the `Where`. This is the expensive one: a page of 20 can load the table.

A connector may widen a condition further when its server compares differently. To see what a query asks for, call `query.TranslateCurrentSubset()`. To be told about parts that stay in memory, use the warnings, `OnUntranslated` or `Strict` described above.

### Client-Only `Filter`

Use `table.Filter(...)` when you intentionally want an arbitrary C# delegate evaluated strictly in memory without altering the server `LiveSubset` cache key:

```csharp
Guid currentProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
string searchText = "auth";

var fuzzyMatches = issues
    .Where(i => i.ProjectId == currentProjectId)              // pushed down to server
    .Filter(i => FuzzyMatcher.Matches(i.Title, searchText));  // evaluated strictly in memory
```

Both take reactive values, anywhere in the query: `.Where(search, (i, s) => i.Title == s)` is sent to the server and asked for again when `search` changes, and `.Filter(search, (i, s) => ...)` runs in memory.

When `.Filter(...)` is attached to a `LiveTableQuery`, LiveSet automatically withholds `Take`/`Skip` from the server subset request so client filtering runs *before* Top-N slicing.

### Runtime Expression Streams & Filter ASTs

When filter *structure* varies dynamically at runtime (optional filter chips, composable `Expression.AndAlso` / PredicateBuilder trees, data grids, or server-driven UIs), LiveSet supports both reactive `System.Linq.Expressions` trees and untyped `LiveSubset` ASTs:

1. **Reactive LINQ expression streams (`Where(IObservable<Expression<Func<TRow, bool>>?>)`):**
   Keep compile-time type safety while swapping entire `Expression<Func<TRow, bool>>?` trees reactively (emitting `null` matches all rows; any `ReactiveVar<T>.Value` accessed inside an emitted tree is also tracked automatically):

   ```csharp
   using var dynamicPredicate = new ReactiveVar<Expression<Func<Issue, bool>>?>(i => i.Status == "open");

   LiveTableQuery<Issue, Guid> filtered = issues
       .Where(dynamicPredicate)
       .OrderByDescending(i => i.Priority)
       .Take(50);

   // Later — translates & pushes down the new subset with stale-while-revalidate continuity:
   dynamicPredicate.Value = i => (i.Status == "open" || i.Status == "in_progress") && i.Priority >= 2;
   ```

2. **Untyped filter ASTs (`Query(LiveSubset)` / `Query(IObservable<LiveSubset>)`):**
   When column names are only known as strings at runtime (e.g., JSON filter descriptors or `.DynamicColumns(...)` dictionaries) or when you want to emit `Where`, `OrderBy`, `Limit`, and `Offset` together as one structural record:

   ```csharp
   var subsetStream = filterBarState.Changes.Select(f => new LiveSubset(
       where: LiveWhereNode.And(
           f.Status is not null
               ? LiveWhereNode.Compare("status", LiveComparisonOperator.Equal, f.Status)
               : null,
           f.Priorities is { Count: > 0 }
               ? LiveWhereNode.In("priority", f.Priorities.Cast<object>())
               : null,
           !string.IsNullOrWhiteSpace(f.Search)
               ? LiveWhereNode.StringMatch("title", LiveStringOperator.Contains, f.Search, StringComparison.OrdinalIgnoreCase)
               : null),
       orderBy: [new LiveOrderClause(f.SortColumn, f.Descending ? LiveSortDirection.Descending : LiveSortDirection.Ascending)],
       limit: f.PageSize,
       offset: f.PageIndex * f.PageSize));

   LiveTableQuery<Issue, Guid> gridQuery = issues.Query(subsetStream);
   ```

`LiveSubset` and `LiveWhereNode` implement deep structural equality: if two components build equivalent `LiveSubset` trees (whether via `Where(...)` or `Query(...)`), LiveSet collapses them into a single shared subset request. Column names in `LiveSubset` must match a resolved property on `TRow` or be backed by `.DynamicColumns(...)` (unknown column names broaden conservatively in both positive and negated positions).

### Relational Joins (`LeftJoin`, `LeftJoinOptional` & `InnerJoin`)

Join tables or queries (`issues.LeftJoin(projects.Where(p => p.Active), ...)`) over non-nullable or nullable foreign keys (`LeftJoinOptional` passes `Optional<TRight>` so both reference-type and `struct` parent rows work cleanly):

```csharp
LiveStream<IssueCardView, Guid> cards = issues
    .Where(i => i.Status != "archived")
    .LeftJoin(projects, i => i.ProjectId, (issue, project) => (issue, project))
    .LeftJoin(users, pair => pair.issue.AssigneeId, (pair, assignee) => new IssueCardView(
        pair.issue.Id,
        pair.issue.Title,
        pair.project?.Name ?? "Unassigned Project",
        assignee?.DisplayName));
```

- When a parent `Project` or `User` row changes, LiveSet uses an internal reverse foreign-key index to emit updates *only* for the child `Issue` rows referencing that parent key.
- **Automatic batched `IN (...)` foreign-key pushdown:** When joining against an `.OnDemand()` or Phase-1 `.Progressive()` `ILiveTable<TRight, TRightKey>`, LiveSet collects the distinct non-null foreign keys currently present in the left stream, sorts them deterministically so identical sets across components collapse onto a single shared subset request, and leases `LiveWhereNode.In(pkColumn, keys)` on the parent table — retaining overlapping parent keys via stale-while-revalidate when the left stream paginates or changes filters, and evicting unused parent rows when released.
- `cards.Sources` automatically tracks `[issues, projects, users]` (waiting for both child and parent FK subset loads before clearing `IsLoading`).

### Totals per Group (`GroupBy`)

`GroupBy` shows one item per group, made from totals that follow the rows:

```csharp
var projects = LiveQuery(
    Issues,
    static issues => issues.GroupBy(
        static i => i.ProjectId,
        static g => g.Select(
            g.Count(),
            g.Count(static i => i.Status == "open"),
            g.Max(static i => i.UpdatedAt),
            static (projectId, total, open, lastChange) => new ProjectSummary(projectId, total, open, lastChange))),
    order: LiveOrder.ByDescending((ProjectSummary p) => p.Open));
```

- The totals are `Count`, `Sum`, `Average`, `Min` and `Max`, up to six per item. `Select` gives them to your lambda in the order you list them, after the group's key.
- A change costs work for the rows and groups it touches. Changing one of 40,000 issues doesn't count the others again.
- Unsaved changes count, and stop counting if they are rolled back.
- The result is a query like any other: `Where` keeps some groups, and joins work (`.LeftJoin(projects, p => p.ProjectId, ...)`). Make the item a record, so that a group whose totals stay the same doesn't render again.
- On an `.OnDemand()` table it loads every row that the query before it asks for, since a total of the loaded rows only would be wrong: `issues.Where(i => i.ProjectId == id).GroupBy(...)` loads that project's issues. For totals over a very large table, let the server count.
- For one number over all rows, no group is needed. `Count`, `Sum` and others in DynamicData's `DynamicData.Aggregation` namespace work on any query (`Query()` for the whole table), stay live, and give 0 when nothing matches:

  ```csharp
  using DynamicData.Aggregation;

  var open = LiveValue(Issues, static issues => issues.Where(i => i.Status == "open").Count(), initial: 0);
  var priorities = LiveValue(Issues, static issues => issues.Query().Sum(i => i.Priority), initial: 0);
  ```

  Then `@open.Value` in the markup. If the page shows the rows anyway, their `LiveQuery` already has a `Count`.
- Totals leave out nulls. If a group has nothing else, `Sum` is 0 and the others are null.
- `Min` and `Max` take a comparer. If it treats different values as equal, such as "a" and "A", the total is one that a row has.
- `Sum` and `Average` take whole numbers and `decimal`; convert a `double`, whose rounding errors would add up as rows come and go.

For anything else, DynamicData's operators work too (see the end of this section).

### Client Indexes (`.AddIndex(...)`, `LiveIndexer` & `LiveIndex<TRow, TValue>`)

Register client-side secondary indexes directly on `LiveTableBuilder<TRow, TKey>` with `.AddIndex(...)`. Indexes are **lazy and reference-counted** (built on the first matching subscription and freed when the last subscriber disposes) and accelerate queries automatically on `Eager` and synced `.Progressive()` tables without changing query call sites:

| Indexer | Registration | Auto-Routed Operations & Complexity |
|---|---|---|
| **Hash (default)** | `.AddIndex(i => i.Status)` or `.AddIndex(i => i.Email, LiveIndexer.Hash(StringComparer.OrdinalIgnoreCase))` | `==`, `string.Equals(..., cmp)`, `== null`, and multi-item `ids.Contains(i.Prop)` / `IN` (`O(1 + K)`) |
| **Ordered (`SortedSet`)** | `.AddIndex(i => i.CreatedAt, LiveIndexer.Ordered)` or `LiveIndexer.Ordered(comparer)` | `<`, `<=`, `>`, `>=`, `[min, max)` intervals (`O(log N + K)`, `O(log N + Δ)` on window pan), `==`, `!= null`, `IN`, and watermarked `OrderBy` / `OrderByDescending` + `Take` / `Skip` (`O(log N + Offset + Limit)`) |
| **Elements (GIN-style)** | `.AddIndex(i => i.Tags, LiveIndexer.Elements<string>())` or `LiveIndexer.Elements(comparer)` | `i.Tags.Contains(tag)` across arrays, lists, sets, and `IEnumerable<T>` (`O(1 + K)`) |
| **Prefix (`SortedSet`)** | `.AddIndex(i => i.Title, LiveIndexer.Prefix)` or `LiveIndexer.Prefix(StringComparison.Ordinal)` | `StartsWith` and `Equals` via `StringComparer` range slices (`O(log N + K)`) |
| **Trigram (3-gram)** | `.AddIndex(i => i.Title, LiveIndexer.Trigram)` or `LiveIndexer.Trigram(StringComparison.Ordinal)` | `Contains`, `StartsWith`, `EndsWith`, and `Equals` for patterns of 3+ chars (`ReadOnlySpan<char>` alternate-lookup intersection + exact C# verification) |

Multiple distinct indexers can coexist on the same property (for example `.AddIndex(i => i.Title, LiveIndexer.Prefix).AddIndex(i => i.Title, LiveIndexer.Trigram)`), and LiveSet's cost-based planner automatically picks the highest-selectivity matching index (`ExactPoint` > `ExactMultiPoint` > `ExactRangeOrPrefix` > `Candidate`).

#### Is an index worth it?

Without an index, opening a query or changing its parameter tests every row, and each changed row is tested by every live
query. With one, both cost only the rows that match. A query that no index fits runs as if there were none, so an index
never slows other queries down. It has its own costs, while at least one query uses it:

- One entry in memory per row (see the table for the exceptions).
- One update per changed row, even when no query shows that row.
- The first query that uses it builds it from the whole table, which costs more than one plain scan.

So add one for a value that many live queries look up (one per list row or detail panel), or whose parameter changes
often (tabs, search as you type) on a table of thousands of rows. Skip it for one query with a fixed filter, for a filter
that matches most of the table, and for small tables. On an `.OnDemand()` table an index covers only the
rows that are loaded, so it rarely pays.

| Indexer | Choose it for | Costs to weigh |
|---|---|---|
| **Hash** | Foreign keys, status, any `==` or `IN`. The cheapest one. | No ranges, no order. |
| **Ordered** | Ranges, and the first page of a long sorted list. | Each change costs `O(log N)`. A page far down the list still walks past every row before it. |
| **Elements** | "Has this tag". | One entry per element, so a row with 10 tags has 10. |
| **Prefix** | Autocomplete from the start of a text. | Doesn't find text in the middle. |
| **Trigram** | "Contains" search in short texts such as titles. | By far the largest: up to one entry per character, rewritten when the text changes. No help below 3 characters. Avoid it for long texts in WebAssembly. |

```csharp
builder.Services.AddLiveSet()
    .AddTable<Issue, Guid>(i => i.Id, table => table
        .Fetch(...)
        .Progressive()
        .AddIndex(i => i.Status)
        .AddIndex(i => i.CreatedAt, LiveIndexer.Ordered)
        .AddIndex(i => i.Tags, LiveIndexer.Elements(StringComparer.OrdinalIgnoreCase))
        .AddIndex(i => i.Title, LiveIndexer.Prefix)
        .AddIndex(i => i.Title, LiveIndexer.Trigram));

// Routes through CreatedAt's Ordered reverse cursor, stopping as soon as 20 open issues are collected:
var newestOpen = issues
    .Where(i => !i.IsArchived && i.CreatedAt >= cutoff.Value)
    .OrderByDescending(i => i.CreatedAt)
    .Take(20);
```

#### Bring-Your-Own Index Data Structure (`ILiveIndexer<TValue>`)

To plug in a custom in-memory data structure (such as a specialized trie, bitmap index, or external search structure) without writing any Rx, locking, or AST-parsing code, implement one of the typed capability interfaces — `ILiveEqualityIndexer<TValue>`, `ILiveRangeIndexer<TValue>`, `ILiveMultiValueIndexer<TCollection, TElement>`, or `ILiveTextIndexer` — and pass it to `.AddIndex(selector, myIndexer)`. Set `IsCandidateOnly => true` whenever your store returns a candidate superset so LiveSet runs the exact C# `Where` predicate over matched keys.

#### Explicit `LiveIndex<TRow, TValue>` Lookups

You can also declare and query an equality `LiveIndex` explicitly with `LiveIndex.By(...)`:

```csharp
public static readonly LiveIndex<Issue, string> IssuesByStatus = LiveIndex.By((Issue i) => i.Status);

// Static or reactive explicit lookup (passing IssuesByStatus to .AddIndex(IssuesByStatus) shares the exact same buckets!):
var tabIssues = issues.Where(IssuesByStatus.Is(activeTab));
```

A selection that may be empty needs no cast: with `LiveIndex<Answer, Guid> ByRun` and a `Guid? _runId`, `answers.Where(ByRun.Is(_runId))` matches nothing while `_runId` is `null`.

An index lookup can be filtered further, ordered and cut to a page, all in memory from the rows it matches:

```csharp
var newest = issues.Where(IssuesByStatus.Is(activeTab)).OrderByDescending(i => i.CreatedAt).Take(20);
```

On an `.OnDemand()` table this loads every row with that value. Write the filter as an expression, `issues.Where(i => i.Status == activeTab.Value).OrderByDescending(i => i.CreatedAt).Take(20)`, to let the server cut the page.

> **Expression vs. delegate indexes & `null` semantics:** `LiveIndex.By(Expression<Func<TRow, TValue>>)` works across `Eager`, `.Progressive()`, and `.OnDemand()` tables — sharing one $O(1)$ in-memory hash bucket dictionary per table while also pushing down `column = value` `LiveSubset` leases on `.OnDemand()` / Phase-1 `.Progressive()` tables. Automatic `Where(r => r.AssigneeId == null)` / `LiveWhereNode.IsNull(...)` routing matches `null`-valued rows in $O(1)$, whereas explicit `index.Is(null)` continues to match nothing (spec §7.4). The delegate constructor `new LiveIndex<TRow, TValue>(Func<TRow, TValue>)` supports arbitrary computed C# keys on `Eager` / `.Progressive()` tables and throws `InvalidOperationException` on `.OnDemand()` tables so missing pushdown never silently returns empty results.

### Reading the Rows Once (`ToListAsync`)

Code outside components, such as an endpoint, a background job or a test, often needs the rows once:

```csharp
IReadOnlyList<Issue> open = await issues
    .Where(i => i.Status == "open")
    .OrderBy(i => i.Title)
    .ToListAsync(cancellationToken);
```

It waits until the rows have loaded and returns them in the query's order, with unsaved changes included. If they can't be loaded, it throws the source's error. It works on tables, queries and joins, and on `.OnDemand()` tables it loads only what the query asks for.

A table keeps its rows only while something is subscribed to it, so each call can ask the server again. In a component use `LiveQuery` instead: it stays subscribed, and its `WaitForLoadAsync()` waits for the first load.

### Point Lookups, Single-Row Streams, Optimistic Metadata & DynamicData Escape Hatch

- **Point read:** `if (issues.TryGet(issueId, out var issue)) { ... }` (reads currently materialized effective rows in memory without leasing subsets).
- **In-memory snapshot:** `IReadOnlyList<Issue> all = issues.Snapshot();` (doesn't wait or load anything, unlike `ToListAsync`: returns currently materialized effective rows in memory without leasing `LiveSubset.All`; on `.OnDemand()` tables, subscribe to `issues.Query()` when you want to fetch all rows).
- **Reactive single-row watch:** `IObservable<Optional<Issue>> stream = issues.Watch(issueId);` (on `.OnDemand()` / `.Progressive()` tables, automatically pushes down a `key == issueId` subset query for mapped non-floating-point primary keys, falling back to `LiveSubset.All` for computed or `float`/`double` keys).
- **Optimistic row metadata:** `issues.QueryWithMetadata()` (or `issues.ConnectWithMetadata()` on `Eager` / synced `Progressive` tables; on `.OnDemand()` tables use `QueryWithMetadata()`, which leases `LiveSubset.All`, since raw `ConnectWithMetadata()` observes only in-memory rows) streams `LiveItem<Issue>(Value, IsOptimistic)` so UI rows can render a subtle saving indicator while `IsOptimistic` is `true`.
- **Full DynamicData operators:** Any `LiveStream<T, TKey>` exposes `.Changes` (and implements `IObservable<IChangeSet<T, TKey>>` directly). After applying custom DynamicData operators (`GroupOn`, `TransformMany`, `DistinctValues`, aggregations), wrap back into a source-tracked stream with `.ToLiveStream(issues, projects)` so Blazor's `LiveQuery` continues tracking loading and error states.

---

## 5. Optimistic Mutations, Transactions & Pacing

### Single-Row Mutations & Pure Update Lambdas

```csharp
LiveTransaction tx1 = issues.Insert(newIssue);
LiveTransaction tx2 = issues.Update(issueId, issue => issue with { Priority = issue.Priority + 1 });
LiveTransaction tx3 = issues.Delete(issueId);

await tx2; // optional: await server confirmation + fence handoff
```

`Update` and `Delete` throw `KeyNotFoundException` if there is no such row. When someone else may delete it too, use `TryDelete`, which returns `false` then. Checking with `TryGet` first leaves a moment in which the row can go. `true` means the row showed here: two users who delete it at the same moment can both get `true`.

```csharp
if (issues.TryDelete(issueId, out var tx))
{
    await tx;
}
```

If saving fails, the change is rolled back and `tx.Error` says why. Nothing else tells the user, so use the transaction: `TrackMutation(tx)` in a component shows the failure in `MutationError`, and `await tx` throws it. For a timeout or `Task.WhenAll`, use `tx.AsTask()`. The analyzer suggests this (`LIVESET002`) where a transaction is ignored, and in `async` code the compiler does (CS4014); `_ = issues.Delete(id)` or `issues.TryDelete(id, out _)` says you mean it. For `TryDelete` only the analyzer checks. Failed saves are also logged as warnings (category `LiveSet`), as are tables that can't load.

**Why `Update` takes `Func<TRow, TRow>` instead of a replacement row:**
1. It tells LiveSet which fields you changed. While `tx2` is in flight, `Priority` keeps the value your lambda gave it, and every other field shows the server's: a real-time batch updating `issue.Title` appears at once.
2. Inside your `OnUpdate(ctx => ...)` handler, persist the **intent** (e.g., `PATCH /issues/{id}` with `{ priority: ctx.Row.Priority }`) rather than overwriting every column of the database row with `ctx.Modified`, because `ctx.Modified` reflects all currently pending optimistic mutations on that key.

**What a pending update shows.** The lambda runs once, when you call `Update`. LiveSet remembers the fields it changed and puts those values over each row the server sends until the save finishes, so `Priority + 1` is never counted twice, even if the server's row already contains it. This means:
- If someone else changes the *same* field meanwhile, you see your value until your save finishes, then the server's.
- A field set to the value it already had isn't a change, so it keeps following the server.
- If an earlier pending change on the row fails to save, the updates made after it are made again without it. That is the only time a lambda runs again, so keep it pure: take `DateTime.UtcNow` or `Guid.NewGuid()` outside it.
- To add to a value the server may also be changing, send the increment itself from your handler (`SET votes = votes + 1`) and let the server's row show the total.

This works by setting properties, `init` ones included. For a row type where that can't give the same row (get-only properties, or values kept in private fields), LiveSet runs the lambda again on each new row instead.

### Single-Table Atomic Batches

Apply multiple inserts, updates, and deletes on one table in a single atomic diff and persist them in one call:

```csharp
issues.Batch(
    mutate: batch =>
    {
        foreach (var id in selectedIds)
        {
            batch.Update(id, i => i with { Status = "done" });
        }
    },
    persist: async ctx => // optional if the table configured .OnBatch(...)
    {
        var keys = ctx.Mutations.Select(m => m.Key).ToArray();
        var res = await api.BulkCloseIssuesAsync(keys, ctx.CancellationToken);
        await ctx.WaitForTxAsync(res.TxId);
    });
```

A table's handlers and the `persist` of `Batch` can also return an Electric transaction id (`ulong` or `ulong?`), and LiveSet waits for it:

```csharp
.OnDelete(ctx => api.DeleteIssueAsync(ctx.Key, ctx.CancellationToken)) // Task<ulong>
```

Any other result is ignored, because an `int` or `long` may be a row count (`SaveChangesAsync`). If your API returns the id
as one of those, call `WaitForTxAsync`. On a table that has no transaction ids, such as `Fetch`, returning one fails the change.

Transactions, drafts, actions and paced changes can touch several tables, so an id alone doesn't say where to wait and is
ignored there. Say which table: `await ctx.WaitForTxAsync(issues, txid)`. The analyzer in `LiveSet.Blazor` warns if you don't (`LIVESET005`).
It also warns when a table's handler or `Batch` drops an id instead of returning it, as `async ctx => { await SaveAsync(ctx.Row); }` does.

### Upserts

`table.Upsert(row)` is for when the app can't tell whether the row exists, such as a setting saved for the first time or
an import. The row shows at once, in place of the one with its key if there is one, and `OnUpsert` saves it:

| Table | `Upsert` |
|---|---|
| `.Postgrest(...)`, `.Supabase(...)` | Built in, matched on the table's key. |
| `.Electric(...)`, `.Fetch(...)`, custom sources | Your `OnUpsert` handler. |
| `.Local(...)`, browser storage | Built in. On a `.Public()` table it needs no lock, unlike `TryGet` followed by `Insert` or `Update`. |

A table without an implementation throws `LiveMissingHandlerException` from the call, with nothing applied. It never tries an
insert or an update instead. That goes for `b.Upsert(...)` in a batch, `Execute` or draft too, unless you pass `persist` or the table has your own `OnBatch`.

With Electric, let your API run one statement and return its transaction ID:

```csharp
.OnUpsert(async ctx =>
{
    var result = await api.SaveSettingAsync(ctx.Row, ctx.CancellationToken);
    await ctx.WaitForTxAsync(result.TxId);
})
```

```sql
INSERT INTO settings (id, value) VALUES ($1, $2)
ON CONFLICT (id) DO UPDATE SET value = excluded.value
RETURNING pg_current_xact_id()::text;
```

Don't use `DO NOTHING`: if the row exists, nothing changes, so Electric has nothing to stream and the wait times out.

An upsert saves the whole row and overwrites what others changed in it. To change a row you know exists, use `Update`, which
can save just what changed. `Upsert` is also not `WriteUpsert`, which only shows a row the server already has.

### Cross-Table Atomic Transactions (`ILiveTransactions`)

Inject `ILiveTransactions` to stage changes across multiple tables (including named tables via `tx.Table<TRow, TKey>("name")`) as one atomic unit. If validation or persistence fails, every participating table rolls back together:

```csharp
var tx = transactions.Execute(
    mutate: b =>
    {
        b.Update(issues, issueId, i => i with { Status = "done" });
        b.Insert(auditEntries, new AuditEntry(Guid.NewGuid(), issueId, "Closed issue"));
    },
    persist: async ctx =>
    {
        var result = await api.CloseIssueWithAuditAsync(issueId, ctx.CancellationToken);
        // Wait for ElectricSQL fences on both shapes (or call ctx.WriteUpsert on Fetch, Postgrest and Supabase tables):
        await Task.WhenAll(
            ctx.WaitForTxAsync(issues, result.TxId),
            ctx.WaitForTxAsync(auditEntries, result.TxId));
    });
```

Make every change through the callback's argument (`b.Update(issues, …)`). Calling `issues.Update(…)` directly in the callback would save on its own, outside the transaction, so it throws.

> **Local & BrowserStorage cross-table transactions:** When every table mutated in `transactions.Execute(b => ...)` (or `transactions.BeginDraft()`) uses `.Local()` or `LiveSet.BrowserStorage`, you can omit `persist:` — LiveSet automatically runs a two-phase local commit across all touched tables and rolls all of them back if any store save fails.

### Manual Draft Transactions (`BeginDraft` / `LiveDraftTransaction`)

When building multi-step wizards, modal editors, or interactive previews where several edits should reflect live across every query, index, and join in the current scope **before** anything is sent to the server (mirroring TanStack DB's `createTransaction({ autoCommit: false })`), open a manual draft with `transactions.BeginDraft(persist?)`:

```csharp
using var draft = transactions.BeginDraft(async ctx =>
{
    var result = await api.SaveIssueDraftAsync(
        ctx.MutationsFor(issues),
        ctx.MutationsFor(auditEntries),
        ctx.CancellationToken);
    await Task.WhenAll(
        ctx.WaitForTxAsync(issues, result.TxId),
        ctx.WaitForTxAsync(auditEntries, result.TxId));
});

// Each Mutate call applies optimistically in LiveTransactionState.Pending without persisting:
draft.Mutate(tx => tx.Update(issues, issueId, i => i with { Title = editedTitle }));
draft.Mutate(tx => tx.Insert(auditEntries, new AuditEntry(Guid.NewGuid(), issueId, "Edited title")));

// Inspect staged mutations at any point:
IReadOnlyList<TableMutation<Issue, Guid>> staged = draft.MutationsFor(issues);

// Persist all steps atomically (or call draft.Rollback(); disposing while Pending also auto-rolls back):
await draft.CommitAsync();
```

- If a `draft.Mutate(...)` call throws a synchronous validation error (such as updating a missing key), only that `Mutate` step unwinds — earlier steps remain intact and `draft.State` stays `Pending`.
- If an earlier in-flight transaction on a key touched by the draft fails and rolls back, LiveSet automatically cascades rollback across the entire `Pending` draft (`draft.State == LiveTransactionState.Failed`).
- Calling `draft.Rollback()` (or letting `using var draft` dispose before `Commit`) reverts every staged step immediately and fails `draft.Transaction` with `LiveDraftRolledBackException`.

### Reusable Domain Actions (`LiveAction<TInput>`)

Encapsulate multi-table optimistic commands as injectable services:

```csharp
public sealed record AssignIssueCommand(Guid IssueId, Guid AssigneeId);

builder.Services.AddLiveSet()
    .AddAction<AssignIssueCommand>(
        mutate: (cmd, tx) =>
        {
            var issues = tx.Table<Issue, Guid>();
            tx.Update(issues, cmd.IssueId, i => i with { AssigneeId = cmd.AssigneeId });
        },
        persist: async (cmd, ctx) =>
        {
            var issues = ctx.Services.GetRequiredService<ILiveTable<Issue, Guid>>();
            var api = ctx.Services.GetRequiredService<ApiClient>();
            var saved = await api.AssignIssueAsync(cmd.IssueId, cmd.AssigneeId, ctx.CancellationToken);
            // Await ElectricSQL shape txid fence (on Fetch, Postgrest and Supabase tables, call ctx.WriteUpsert(issues, saved) instead):
            await ctx.WaitForTxAsync(issues, saved.TxId);
        });
```

Components simply inject `LiveAction<AssignIssueCommand>` and call `TrackMutation(AssignIssue.Invoke(cmd))` or `await AssignIssue.ExecuteAsync(cmd)`.

### Paced Mutations (`LivePacedMutations<TInput>`)

High-frequency UI gestures (typing into a live-synced title, dragging a slider, rapid Kanban card nudges) shouldn't fire 30 concurrent HTTP requests. `CreatePacedMutations` (and Blazor's `PacedMutations` hook) applies every optimistic update immediately on `Mutate(input)` while pacing persistence according to one of three strategies:

| Strategy | Factory | Persistence Behavior |
|---|---|---|
| **Debounce** | `LivePacingStrategy.Debounce(wait, leading: false, trailing: true)` | Coalesces a burst of calls into a single merged transaction persisted after `wait` of quiet time. |
| **Throttle** | `LivePacingStrategy.Throttle(wait, leading: true, trailing: true)` | Persists at most once per `wait` window, merging intermediate calls into the trailing persist. |
| **Queue** | `LivePacingStrategy.Queue(wait: null, order: Fifo \| Lifo, maxSize: null)` | Persists each call individually, strictly one after another (never overlapping), optionally dropping overflow calls (`LivePacedCallDroppedException`). |

Disposing a `LivePacedMutations<TInput>` immediately flushes any pending coalesced transaction without waiting out the remaining timer gap.

### Showing what the server returned: `WriteUpsert` and `RefreshAsync`

On `.Fetch(...)`, `.Postgrest(...)` and `.Supabase(...)` tables the methods are the same: `WriteUpsert`, `WriteDelete` and
`WriteBatch` show rows the server returned, and `RefreshAsync` reads the table again. With them you don't need to re-download
an entire collection after a `POST`/`PATCH`/`DELETE` or when an out-of-band SignalR/SSE notification arrives. An Electric
table gets the row by itself, so there you wait for it with `WaitForTxAsync(txid)`, and these methods say so in their error.

- **Inside single-table `OnInsert` / `OnUpsert` / `OnUpdate` / `OnDelete` / `OnBatch` handlers:**
  Call `ctx.WriteUpsert(authoritativeRow)`, `ctx.WriteDelete(key)`, or `ctx.WriteBatch(b => ...)` (or `await ctx.RefreshAsync()`). LiveSet skips the post-handler full-table refetch, retires the optimistic transaction seamlessly in the same turn, and stamps the written key with a monotonic sequence fence so an already-in-flight background poll cannot overwrite your fresher mutation with a stale response.
- **Inside multi-table `ILiveTransactions` (`Execute` / `AddAction`) and `LivePacedMutations` (`CreatePacedMutations` / `PacedMutations`) `persist` callbacks:**
  Pass the target table explicitly — `ctx.WriteUpsert(table, authoritativeRow)`, `ctx.WriteDelete(table, key)`, `ctx.WriteBatch(table, b => ...)`, or `await ctx.RefreshAsync(table)`.
- **Outside handlers (e.g., SignalR/WebSocket push listener):**
  Create a writer when you subscribe to the push channel, `var writer = table.BindWriter();`, and call `writer.WriteUpsert(row)`, `writer.WriteDelete(key)`, or `writer.WriteBatch(b => ...)` for each push. The writer is tied to the source the table reads now: once the user or tenant changes, it writes nothing and returns `false`. (`table.WriteUpsert(row)` writes to whatever source is current when it runs, so a late push could put the previous user's row into the next one's shared rows.) Or call `await table.RefreshAsync(ct)` to trigger a coalesced partition refetch. A Supabase table reads a row written from outside a handler again as its user, because nothing says how old it is or who may see it.

### PostgREST (`LiveSet.Postgrest`)

```csharp
builder.Services.AddLiveSet()
    .AddPostgrest(o =>
    {
        o.Url = new Uri("https://api.example.com/");
        o.AccessToken = (sp, ct) => sp.GetRequiredService<MySession>().GetAccessTokenAsync(ct);   // optional
    })
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Postgrest("todos", AppJson.Default.Todo, o =>
        {
            o.ReadOnlyColumns(x => x.CreatedAt);
            o.PollInterval = TimeSpan.FromSeconds(30);
        })
        .OnDemand());
```

This is a `.Fetch(...)` table with the requests already written: `Where`, `OrderBy`, `Take` and `Skip` become PostgREST
filters, and inserts, updates and deletes work without handlers. The JSON property names are the column names, and the
table needs a primary key, which may be several columns:
`AddTable<TodoTag, (Guid TodoId, Guid TagId)>(t => (t.TodoId, t.TagId), ...)`.

- **Changes by others** appear with the next pull, because PostgREST doesn't report them: set `PollInterval`, or
  `RefreshAsync()` when you hear of a change some other way. For live changes, use Supabase or Electric.
- **`AccessToken`** runs for every request, in the services of the scope that makes it. Unlike other `.Fetch(...)` tables,
  scopes never share their rows, not even for the same user, because a row level security policy can read any claim of the
  token. If those claims change, call `RefreshAsync()`.
- **`.Public()`** shares one read between everyone and makes it without a token. Writes still
  carry the user's token, and the table is then read again instead of showing the row that the write returned.
- **Batches and functions** work as described for Supabase below, with `PostgrestRpc` in place of `SupabaseRpc`.
- **Errors** are `PostgrestException`, with the Postgres or PostgREST error code.
- **A gateway's API key** goes on the HTTP client:
  `services.AddHttpClient(PostgrestLiveSetExtensions.HttpClientName, c => c.DefaultRequestHeaders.Add("apikey", key))`.

### Supabase (`LiveSet.Supabase`)

```csharp
builder.Services.AddLiveSet()
    .AddSupabase(o =>
    {
        o.Url = new Uri("https://<project>.supabase.co");
        o.ApiKey = "sb_publishable_...";   // or the anon key; never a secret key in the browser
        o.AccessToken = (sp, ct) => sp.GetRequiredService<MySession>().GetAccessTokenAsync(ct);
    })
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Supabase("todos", AppJson.Default.Todo, o => o.ReadOnlyColumns(x => x.CreatedAt))
        .OnDemand());

public sealed record Todo(Guid Id, string Title, bool Done, DateTimeOffset CreatedAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Todo))]
internal sealed partial class AppJson : JsonSerializerContext;
```

The JSON property names are the column names. Inserts, updates and deletes work without handlers.

**Set up each table in Supabase:**

```sql
alter publication supabase_realtime add table public.todos;

alter table public.todos enable row level security;
create policy "own todos" on public.todos for all to authenticated
    using (owner_id = (select auth.uid())) with check (owner_id = (select auth.uid()));
```

- The table needs a primary key. If it is several columns, as in a join table, write the key as a tuple of them:
  `AddTable<TodoTag, (Guid TodoId, Guid TagId)>(t => (t.TodoId, t.TagId), ...)`. The default replica identity is enough, so `replica identity full` isn't needed.
- The user needs a `select` policy as well as the write policies, because a write returns the saved row. The API key's
  role needs `select` on `.Public()` tables.
- `AccessToken` is called before every request and on every heartbeat (25 s). Return a cached token and refresh it
  shortly before it expires. A new token of the same user is passed on to Realtime. When the user changes, return the
  new token before you announce the change, for example through `AuthenticationStateProvider`.

**Sign in with Supabase's own client.** The connector doesn't depend on it, but works with the
[`Supabase`](https://www.nuget.org/packages/Supabase) package:

```csharp
builder.Services.AddScoped(_ => new Supabase.Client(url, key));   // scoped: on a server, each user has their own
builder.Services.AddScoped<AuthenticationStateProvider, SupabaseAuthenticationState>();
builder.Services.AddLiveSet()
    .AddBlazor()   // follows the AuthenticationStateProvider
    .AddSupabase(o =>
    {
        o.Url = new Uri(url);
        o.ApiKey = key;
        o.AccessToken = (sp, ct) => ValueTask.FromResult(sp.GetRequiredService<Supabase.Client>().Auth.CurrentSession?.AccessToken);
    });
```

```csharp
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Supabase.Gotrue;
using Supabase.Gotrue.Interfaces;

/// <summary>Tells Blazor, and so LiveSet, who is signed in.</summary>
public sealed class SupabaseAuthenticationState : AuthenticationStateProvider, IDisposable
{
    private readonly Supabase.Client _supabase;
    private string? _userId;

    public SupabaseAuthenticationState(Supabase.Client supabase)
    {
        _supabase = supabase;
        _userId = supabase.Auth.CurrentUser?.Id;
        _supabase.Auth.AddStateChangedListener(OnChanged);
    }

    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        var identity = _supabase.Auth.CurrentUser?.Id is { } id
            ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "Supabase")
            : new ClaimsIdentity();
        return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
    }

    public void Dispose() => _supabase.Auth.RemoveStateChangedListener(OnChanged);

    private void OnChanged(IGotrueClient<User, Session> sender, Constants.AuthState state)
    {
        // Also raised when a token is refreshed, which changes nothing here.
        if (sender.CurrentUser?.Id != _userId)
        {
            _userId = sender.CurrentUser?.Id;
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }
}
```

`await supabase.Auth.SignIn(email, password)` then shows the user's rows, and `SignOut()` removes them. The client refreshes
the token itself. To stay signed in after a reload, set `SupabaseOptions.SessionHandler` to something that stores the session, and call
`await supabase.InitializeAsync()` before the first render: that loads the stored session and refreshes it.

**Row level security needs no counterpart in LiveSet.** Postgres applies the policies to every read, write and live
change, however complex they are, and LiveSet shows what it gets. (The one exception: Realtime tells every subscriber the
key of a deleted row, but nothing else about it.) What to do when a policy depends on more than the row:

- *Access changes without the row changing*, for example when a user joins or leaves a team. Realtime reports nothing for the
  rows this shows or hides, so read them again. If the user can read the table that decides it, follow that table:

  ```csharp
  memberships.Connect().Skip(1).Subscribe(changes => todos.RefreshAsync());
  ```

  Otherwise set `o.PollInterval`. Until the next read, rows the user already has stay on screen.
- *Hide a button the user may not use.* LiveSet doesn't know what a policy allows. It shows the change, and rolls it back
  when the database refuses. To know beforehand, let the database say so: a function called with `SupabaseRpc`, or a column.
- *The rule is easier to write as a function.* Save through it from `OnInsert`, `OnUpsert`, `OnUpdate`, `OnDelete` or `OnBatch` with
  `SupabaseRpc`. A `security definer` function skips the policies and has to check the user itself.
- *Rows come from a view or a function.* Realtime reports only tables. Read a view with `.Postgrest(...)` and `PollInterval`, and
  a function's rows with `.Fetch(...)`.

**What it guarantees:**

- Nothing is lost between the first read and the live changes. After any interruption everything is read again, while
  the rows stay on screen.
- An older row never replaces a newer one, whatever order events and responses arrive in.
- An optimistic row is replaced by the saved row without a gap. A refused write is rolled back and its
  `SupabaseException` carries the Postgres or PostgREST error code.
- A query never misses a row because its filter had no exact PostgREST equivalent, or because the project caps responses.
- Scopes share nothing. When the user changes, the previous user's rows go at once. `.Public()` on the table shares one read and one
  subscription for the whole app, and reads with the API key only.

**What it doesn't:**

- *Conflict checks.* An update sends only the columns the lambda changed, and the last write to
  a column wins.
- *Changes that Realtime doesn't report.* These are a `TRUNCATE`, and a row that a policy hides from the user after a
  change (Realtime stays silent then). They show after the next full read. Set `o.PollInterval`, or call
  `await todos.RefreshAsync()` when you know of one.
- *Upserts under row level security.* `Upsert` needs a policy that allows the insert and one that allows the update. If another user has a row
  with that key, the database refuses. It sends every column, also nulls your JSON contract
  leaves out of an insert, so a database default applies only to `ReadOnlyColumns`. Those keep their value in an existing row, and a table whose key is one of them has no `Upsert`.
- *Mixed batches.* PostgREST can insert many rows, upsert many rows, delete many rows, or make the same change to many rows in one
  request. `Batch` accepts these, all or nothing. Any other batch fails with `NotSupportedException` before anything is
  sent. For those, write a Postgres function and call it from `OnBatch`:

  ```csharp
  t.Supabase("todos", AppJson.Default.Todo).OnBatch(async batch =>
  {
      var saved = await batch.Services.GetRequiredService<SupabaseRpc>().CallAsync(
          "save_todos", MyArguments.From(batch.Mutations), AppJson.Default.MyArguments, AppJson.Default.TodoArray,
          cancellationToken: batch.CancellationToken);
      batch.WriteBatch(b => b.UpsertRange(saved!));
  })
  ```

  An app that replaces `OnInsert`, `OnUpsert`, `OnUpdate` or `OnDelete` also has to set `OnBatch` to save batches of several changes.
- *Few requests on busy tables.* A change by someone else costs a read by key. Changes that arrive during a read share
  the next one. Every subscriber hears about every change its user may see, also in `.OnDemand()` mode, so a very busy
  table is better served by Electric.
- *Keys made by the database.* An optimistic row needs its key right away. Use client-made keys such as `Guid.CreateVersion7()`.
- *Read replicas.* Reads must go to the primary database. A replica that lags behind can show a row as it was before a change.

Your own handlers work as with other connectors. When one returns, the row is read again before the optimistic row goes.
If your API returned the saved row, `ctx.WriteUpsert(row)` saves that read. In multi-table transactions and paced
mutations, end the persist callback with `tx.WriteUpsert(todos, row)`, or with `await tx.RefreshAsync(todos)`.

Without `.OnDemand()` the whole table is loaded. If `ReadOnlyColumns` leaves a column out, its value appears once the
row is saved. Other columns are sent on insert, nulls included, unless the JSON contract ignores them.

---

## 6. Blazor Integration (`LiveSet.Blazor`)

### Live queries in components

Inherit from `LiveComponentBase` (or instantiate `LiveBinder` in components that already have another base class). Keep each query in a field and create it in the lifecycle method that fits: `OnInitialized` for a query that stays the same, `OnParametersSet` for one that depends on a `[Parameter]`.

```razor
@inherits LiveComponentBase
@inject ILiveTable<Answer, Guid> Answers

@if (_answers?.Error is { } error) { <p>Couldn't load: @error.Message</p> }
else if (_answers is null or { IsLoading: true }) { <p>Loading…</p> }
else { @foreach (var answer in _answers) { <AnswerRow Answer="answer" /> } }

@code {
    [Parameter] public Guid RunId { get; set; }

    private LiveQuery<Answer>? _answers;

    protected override void OnParametersSet() =>
        _answers = LiveQuery((Answers, RunId), static x => x.Answers.Where(a => a.RunId == x.RunId));
}
```

A query has two parts: its **input**, which is everything it uses, and a **`static` lambda** that builds the query from that input. One thing can be passed as it is (`LiveQuery(Answers, static answers => answers.Where(a => a.Done))`); several go in a tuple, whose names carry over.

- `OnParametersSet` runs often, but the query only starts over when the input changes. Otherwise the call returns the same query.
- `static` is what makes this safe: the lambda can't use a field or parameter that isn't in the input, so none can be forgotten. The build fails if you leave it out (see *What the build checks* below).
- To sort, use `OrderBy` in the query: `LiveQuery(Answers, static answers => answers.OrderBy(a => a.CreatedAt))`. A join or projection has no `OrderBy`; pass `order: LiveOrder.By((Row r) => r.Title)` there.
- A query is a list of its rows, so `foreach` and LINQ work on it. Pass `query.Items` to a component that compares parameters by reference: it is a new instance whenever the rows change.
- Queries re-render the component when their result changes, and end when the component is disposed.
- Check `Error` before `IsLoading`: a query whose first load fails keeps `IsLoading` set, because it has nothing to show and the source may still recover.
- The `null` check matters if the component also has an `OnInitializedAsync` that awaits something: Blazor then renders once before `OnParametersSet` runs.

**A search box.** A field that the user edits is an input like any other. Build the query again after each edit:

```razor
<input @bind="_search" @bind:event="oninput" @bind:after="Load" />

@code {
    private string _search = "";

    protected override void OnParametersSet() => Load();

    private void Load() => _answers = LiveQuery(
        (Answers, RunId, _search),
        static x => x.Answers.Where(a => a.RunId == x.RunId && a.Text.Contains(x._search)));
}
```

Each key press starts a new query. If the table is loaded already, nobody sees that. On an `.OnDemand()` table the list goes back to *Loading…* until the new rows arrive. To keep the current rows on screen instead, hold the text in a `ReactiveVar`: the running query then follows it, and there is no `Load` to call.

```razor
<input @bind="_search.Value" @bind:event="oninput" />

@code {
    private readonly ReactiveVar<string> _search = new("");

    protected override void OnParametersSet() => _answers = LiveQuery(
        (Answers, RunId, _search),
        static x => x.Answers.Where(a => a.RunId == x.RunId && a.Text.Contains(x._search.Value)));
}
```

| In the input | When it changes on an `.OnDemand()` table | Use it for |
|---|---|---|
| A plain value: `RunId` | A new query: `IsLoading` is `true` at once and the old rows are gone (rows for the new value that are already loaded show immediately) | Switching to another record, where the old rows would be wrong |
| A `ReactiveVar`: `_search` | The same query: the old rows stay until the new ones arrive, and `IsLoading` stays `false` | Search boxes, sorting, filters: no flicker |

The last example uses both: switching runs shows *Loading…*, and typing keeps the current rows.

**A query that depends on another query's rows** (the answers of the selected scan) goes in a child component that takes the value as a parameter. When a query's rows change, Blazor renders the component but does not run its `OnParametersSet`, so a field query made there would keep following the old row. The child's `OnParametersSet` does run, because the render passes it the new value:

```razor
@* ScansPage.razor *@
@{ var scan = _scans?.FirstOrDefault(s => s.Id == _selectedId) ?? _scans?.FirstOrDefault(); }
@if (scan is not null) { <RunAnswers RunId="scan.RunId" /> }

@code {
    private LiveQuery<Scan>? _scans;
    private Guid? _selectedId;

    protected override void OnInitialized() => _scans = LiveQuery(Scans, static scans => scans.OrderByDescending(s => s.CreatedAt));
}
```

`RunAnswers` is the component above. It follows the selection and a new `RunId` on the selected scan, keeps its query while neither changes, and ends it when the scan is deleted.

**Shorthand: query in the markup.** The same methods can be called while rendering. Every render makes the call again, and LiveSet recognises it by its place in the source and returns the same query. `ReactiveVar(_search)` does the same for a plain field or parameter.

```razor
@{
    var search = ReactiveVar(_search);
    var answers = LiveQuery((Answers, search), static x => x.Answers.Where(a => a.Text.Contains(x.search.Value)));
}
```

This also works for a query that depends on another query's rows, with the value in the input. One difference from a child component: a call skipped by an `@if` doesn't end its query. The last one stays subscribed, and an on-demand table keeps its rows synced, until the component is gone or the call runs with a different input.

It is shorter, with rules of its own (see *Call-site identity* below). The two styles can be mixed in one component.

| Method | Purpose |
|---|---|
| `LiveQuery(table, order?, limit?)` | Subscribes to all effective rows of `table` and exposes `Items`, `IsLoading`, `Error`, and `WaitForLoadAsync()`. |
| `LiveQuery(input, static x => query, order?, limit?)` | Subscribes to a `LiveStream` / `LiveTableQuery` (including joins and `Where`), discovering every touched table or active subset automatically. |
| `LiveRow(table, rowKey)` | Subscribes to a single row by key (`LiveRow<TRow>`: `Value`, `HasValue`, `IsLoading`, `Error`), rebinding cleanly when a later call passes another `rowKey` (so call it in `OnParametersSet` if the key is a parameter). |
| `LiveValue(input, static x => observable, initial)` | Subscribes to any `IObservable<T>` scalar stream (counts, aggregations, `PendingCountChanged`, `ILiveContext.Context`) and exposes `Value`, `IsLoading` and `Error`. |
| `ReactiveVar(value)` | Bridges a Blazor `[Parameter]` or component field into a stable `ReactiveVar<T>` updated automatically on each render. |
| `PacedMutations(transactions, onMutate, persist, strategy)` | Creates a component-lifetime `LivePacedMutations<TInput>` that keeps the latest render callbacks and flushes pending edits on unmount. |
| `TrackMutation(transaction, onError?)` | Waits for `transaction` without `async void`, storing any rollback failure on `MutationError` (until the next `TrackMutation` or `ClearMutationError()`; another change that saves doesn't hide it) and triggering `StateHasChanged`. |
| `ObserveStatus(table1, table2)` | Re-renders the component when `IsSynced`, `Error`, or `PendingCount` changes on tables not already observed via `LiveQuery`. |
| `PrerenderSeed(table)` | Persists/restores synced rows across SSR prerendering and interactive startup (`OnInitialized`). |

> **Call-site identity & loops:** Calls are keyed by `[CallerFilePath]` + `[CallerLineNumber]`. The expression you pass counts too, so two different calls may share a line or a `a ? b : c`. Repeats of the *same* call can't be told apart: pass `key: itemId.ToString()` when a call runs inside a `@foreach` loop or in a helper method you call more than once per render. The key adds to the call site, so several calls in one loop body can use the same item key.

### What the build checks

A query is built once and starts over when its input changes, so whatever it uses has to be in the input. `LiveSet.Blazor` comes with a Roslyn analyzer that checks this, in `.razor` files too:

| Rule | What it finds | Fix |
|---|---|---|
| `LIVESET001` (error) | The lambda isn't `static`, so it could use a value LiveSet doesn't watch | Add `static`, and pass the values the message names in the input |
| `LIVESET003` (error) | `this` or another query is in the input. Both are the same object before and after a change | Pass the values the query needs: `RunId`, or `scan.RunId` from the other query's row |
| `LIVESET004` (warning) | `order` or `comparer` uses a value that isn't in the input. They are read only when the query is built, also from a `ReactiveVar` | Add the value to the input: `_descending`, or `_sort.Value` for a `ReactiveVar` |

What it can't see is an object that you change in place. Pass the values you need from it (`Filter.CategoryId`) and not the object (`Filter`), unless it is a record you replace. The opposite happens with a list, an array or a `LiveOrder.By(...)` created on every render: it never equals the previous one, so the query starts over every time. Keep it in a field, or pass the values themselves.

### Trim- & AOT-Safe Prerender Seeding

To eliminate loading flashes when transitioning from Blazor Static SSR prerendering to Interactive Server, WebAssembly, or Auto mode:

1. Configure `.PrerenderSeed()` on the table registration. If neither the connector nor `.JsonContract(...)` gave the table a JSON contract, pass it: `.PrerenderSeed(AppJson.Default.Todo)`.
2. In your **interactive** component (the component bearing `@rendermode`), call `PrerenderSeed(Todos)` in `OnInitialized` *before* evaluating queries, and await `WaitForLoadAsync()` in `OnInitializedAsync`:

```razor
@rendermode InteractiveAuto
@inherits LiveComponentBase
@inject ILiveTable<Todo, Guid> Todos

@code {
    private LiveQuery<Todo>? _todos;

    protected override void OnInitialized()
    {
        PrerenderSeed(Todos);
        _todos = LiveQuery(Todos, static todos => todos.OrderBy(t => t.CreatedAt));
    }

    protected override async Task OnInitializedAsync()
    {
        if (_todos is not null)
        {
            await _todos.WaitForLoadAsync();
        }
    }
}
```

A query created in `OnParametersSet` doesn't exist yet in `OnInitializedAsync`: await its `WaitForLoadAsync()` in `OnParametersSetAsync` instead.

During prerendering, `LiveSeedState` serializes synced rows and the connector's resume token (such as ElectricSQL's `handle` + `offset`) into `PersistentComponentState` using your source-generated `JsonTypeInfo<TRow>`. When the interactive circuit or WASM runtime boots, the table displays the seeded rows immediately while staying `IsSynced = false` until its own live source catches up from the resume token (`LiveSet.Fetch` is the exception: a seeded lease reports `IsSynced = true` immediately while the shared pull revalidates in the background).

> **Sync-mode scope:** `CreateSeed()` captures full-table state, so it returns `null` for `.OnDemand()` tables and for `.Progressive()` tables whose full background sync has not yet completed. Use prerender seeding on `Eager` tables (or `Progressive` tables once eager-synced).

---

## 7. Authentication, Multi-Tenancy & Context Partitioning

Every DI scope has an `ILiveContext` stream combining:
- `ILiveUser` (`ClaimsPrincipal` — anonymous by default; `.AddBlazor()` replaces it with `AuthenticationStateLiveUser`, which reads the app's registered `AuthenticationStateProvider` or emits anonymous if none is registered).
- Zero or more custom reactive context values registered via `.WithContext(key, observableFactory)`.

```csharp
public static class AppContextKeys
{
    public static readonly LiveContextKey<Guid> TenantId = new("tenant");
}

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddElectricSql(o => o.BaseUri = new Uri("https://app.example.com/electric"));
builder.Services.AddLiveSet()
    .AddBlazor()
    .WithContext(AppContextKeys.TenantId, sp => sp.GetRequiredService<TenantSelector>().CurrentTenant)
    .AddTable<Project, Guid>(p => p.Id, table => table
        .Electric(ctx =>
        {
            var tenantId = ctx.Get(AppContextKeys.TenantId);
            return ShapeDefinition.ForTable(
                "projects",
                where: "tenant_id = $1",
                whereParams: [tenantId.ToString()],
                typeInfo: AppJson.Default.Project);
        }));
```

### What happens when context changes (login, logout, tenant switch)

1. `ILiveContext` waits until `ILiveUser` and **every** `WithContext` observable have emitted at least once before emitting the first `LiveContext`.
2. When the user logs out or switches `TenantId`:
   - Each connected table calls its connector's `Resolve(new LiveSourceRequest(context))`.
   - If the returned `LiveSourceRef.Key` is unchanged (e.g., a `.Public()` table or a claims refresh that didn't change the user's ID), **nothing resets or flickers**.
   - If `LiveSourceRef.Key` changed, LiveSet aborts any in-flight optimistic transactions with `LiveContextChangedException`, detaches the old source, clears the old tenant's rows, and attaches the new source.
3. **`LiveContext.PartitionKey` isolation:** Connectors like `LiveSet.Fetch` share upstream polls across scopes with identical `LiveContext.PartitionKey` (which encodes all authenticated identities, auth schemes, issuers, tenant claims, and escaped `WithContext` values — failing closed to a private pull if an authenticated identity has neither `NameIdentifier`/`sub` nor `Name`). Other claims don't count: if your API decides which rows to return by a role, an organization or a second factor, add it with `WithContext`, or two sessions of one user share rows that only one may see. `.Postgrest(...)` and `.Supabase(...)` tables share nothing between scopes. Use `.Public()` on `.Fetch(...)` only for unauthenticated world-readable data.

---

## 8. Writing a Custom Connector

LiveSet's core has zero knowledge of HTTP, WebSockets, or SQL. Any transport (SignalR, gRPC server streaming, SSE, WebSockets, CRDT stores, or SQLite WASM) plugs into `LiveTableBuilder<TRow, TKey>.Source(...)` through three clean contracts.

### Core Contracts

1. **`ILiveSourceFactory<TRow, TKey>`** — resolves a `LiveContext` to a stable `LiveSourceRef(Key, State)` and creates `LiveSource<TRow, TKey>` instances.
   - `Resolve` and `Create` run under the table's synchronous gate: keep them **fast and non-blocking**, starting network or disk I/O only when `ILiveSync<TRow, TKey>.Batches` (or `SubscribeSubset`) is subscribed.
2. **`ILiveSync<TRow, TKey>`** — exposes `IObservable<SyncBatch<TRow, TKey>> Batches` and `DisposeAsync()`.
   - **Invariant:** The first batch emitted to every new subscriber of `Batches` **must** be a reset (`IsReset: true`) carrying the source's current known rows (empty with `IsSynced: false` if initial sync is still loading).
3. **Optional capabilities:**
   - **`LiveSourceSharing.ByKey<TRow, TKey>()`** — wraps any `ILiveSourceFactory<TRow, TKey>` so scopes resolving the same `LiveSourceRef.Key` share one ref-counted upstream `LiveSource` while isolating subscriber exceptions and per-circuit prerender seeds.
   - **`ITxFence<TTxToken>`** (and optional **`ITxFenceDeliveryProbe<TTxToken>`**) — lets persistence handlers `await ctx.WaitForTxAsync(token)` until the batch carrying `token` has been delivered to subscribers.
   - **`ILiveSubsetLoader<TRow, TKey>`** — enables `.OnDemand()` and `.Progressive()` query pushdown by implementing `IDisposable SubscribeSubset(LiveSubset subset, Action<IReadOnlyList<TRow>> onSnapshot, Action<Exception> onError)` (disposing the returned handle releases one reference-counted subset lease; `LiveSource` picks up the loader automatically when `ILiveSync` implements `ILiveSubsetLoader`).

### Minimal Custom Streaming Connector Example

```csharp
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using LiveSet;

public sealed class SseLiveSourceFactory<TRow, TKey>(
    HttpClient http,
    string endpoint,
    Func<Stream, CancellationToken, IAsyncEnumerable<SyncBatch<TRow, TKey>>> reader)
    : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    // Stable fallback key per LiveContext when PartitionKey is null (authenticated principal without id/name),
    // preventing spurious source switches across repeated Resolve calls while still failing closed to a private stream:
    private static readonly ConditionalWeakTable<LiveContext, string> PrivateKeys = new();

    public bool IsRequestDependent => true;

    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        var key = request.Context.PartitionKey is { } partition
            ? $"{endpoint}|{partition}"
            : PrivateKeys.GetValue(request.Context, _ => $"{endpoint}|private:{Guid.NewGuid():N}");
        return new LiveSourceRef(key, request.Context);
    }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        var sync = new SseLiveSync<TRow, TKey>(http, endpoint, reader);
        return new LiveSource<TRow, TKey>(sync);
    }
}

internal sealed class SseLiveSync<TRow, TKey> : ILiveSync<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    public SseLiveSync(
        HttpClient http,
        string endpoint,
        Func<Stream, CancellationToken, IAsyncEnumerable<SyncBatch<TRow, TKey>>> reader)
    {
        Batches = Observable.Create<SyncBatch<TRow, TKey>>(observer =>
        {
            var cts = new CancellationTokenSource();
            // Emit initial empty loading reset immediately:
            observer.OnNext(new SyncBatch<TRow, TKey>([], [], IsReset: true, IsSynced: false));

            _ = Task.Run(async () =>
            {
                try
                {
                    await using var stream = await http.GetStreamAsync(endpoint, cts.Token);
                    await foreach (var batch in reader(stream, cts.Token))
                    {
                        observer.OnNext(batch);
                    }

                    // Spec §5: an unexpected stream close terminates the sync source with OnError so the table
                    // surfaces Error (or build a reconnect loop inside Batches before faulting):
                    if (!cts.IsCancellationRequested)
                    {
                        observer.OnError(new EndOfStreamException($"SSE stream '{endpoint}' closed."));
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    observer.OnError(ex);
                }
            }, cts.Token);

            return Disposable.Create(() =>
            {
                cts.Cancel();
                cts.Dispose();
            });
        });
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches { get; }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
```

To share one SSE connection across all Blazor Server circuits in the same partition, wrap the factory once at registration time:

```csharp
var shared = LiveSourceSharing.ByKey<Issue, Guid>();

builder.Services.AddLiveSet()
    .AddTable<Issue, Guid>(i => i.Id, table => table
        .Source(sp => shared.Share(new SseLiveSourceFactory<Issue, Guid>(
            sp.GetRequiredService<HttpClient>(),
            "/api/issues/stream",
            IssueSseReader.ReadBatchesAsync))));
```

---

## 9. Testing LiveSet Applications

LiveSet ships `InMemoryLiveSource<TRow, TKey>` and `InMemoryLiveSync<TRow, TKey>` in `LiveSet.Testing` so unit and bUnit component tests run synchronously with zero timers, sockets, or flakiness.

### Scripting Sync Batches, Fences & Rollbacks

```csharp
using LiveSet;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

var source = new InMemoryLiveSource<Todo, Guid>(t => t.Id);
long nextServerTx = 0;

var services = new ServiceCollection();
services.AddLiveSet()
    .AddTable<Todo, Guid>(t => t.Id, table => table
        .InMemory(source)
        .OnUpdate(async ctx =>
        {
            // Simulate API returning a server transaction token:
            var token = Interlocked.Increment(ref nextServerTx);
            await ctx.WaitForTxAsync(token);
        }));

await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, Guid>>();

// 1. Seed initial synced rows before or after subscribing:
var id = Guid.NewGuid();
var ownerId = Guid.NewGuid();
source.Default.Reset([new Todo(id, ProjectId: null, ownerId, "Write docs", Done: false, DateTimeOffset.UtcNow)]);

using var sub = todos.Connect().Subscribe();

// 2. Trigger an optimistic update — visible immediately while still Persisting:
var tx = todos.Update(id, t => t with { Done = true });
Assert.True(todos.TryGet(id, out var todo) && todo.Done);
Assert.Equal(1, todos.PendingCount);

// 3. Deliver the replicated server batch carrying token 1 — retires overlay cleanly:
source.Default.Upsert([todo], txTokens: 1);
await tx;
Assert.Equal(0, todos.PendingCount);
```

### Testing `.OnDemand()` Subsets & Paced Mutations Deterministically

- **Deferred subset loads:** Set `source.Default.DeferSubsetLoads = true` to inspect `source.Default.ActiveSubsets` and `SubsetLoadCount`, then complete or fail specific subsets on demand with `source.Default.TryCompleteSubset(subset)`, `CompleteDeferredSubsets()`, or `TryFailSubset(subset, exception)`.
- **Fake clock for paced mutations & fence timeouts:** Register `Microsoft.Extensions.TimeProvider.Testing.FakeTimeProvider` as `TimeProvider` in DI (and pass it to `new InMemoryLiveSource(..., timeProvider: fakeTime)`). Advancing `fakeTime.Advance(TimeSpan.FromMilliseconds(300))` fires `Debounce`, `Throttle`, `Queue`, and `FenceTimeout` timers deterministically.
