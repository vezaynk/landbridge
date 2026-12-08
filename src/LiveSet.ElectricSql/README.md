# LiveSet.ElectricSql

[ElectricSQL](https://electric-sql.com) connector for `LiveSet` on `.NET 10` — syncs Postgres shapes into in-memory collections (per scope, or pooled process-wide with `.Shared()`) with per-scope optimistic overlays, relational queries, prerender resume, and `txid`-fenced handoff.

## Quickstart

```csharp
using System.Security.Claims;
using ElectricSql;
using LiveSet;
using LiveSet.ElectricSql;

builder.Services.AddElectricSql(o =>
{
    o.BaseUri = new Uri(builder.Configuration["Electric:Url"]!);
    o.Secret = builder.Configuration["Electric:Secret"];
    o.TypeInfoResolver = AppJson.Default;
});

builder.Services.AddScoped<ITodoApi, TodoApi>();

builder.Services.AddLiveSet()
    // Fixed shape, shared: one pooled collection for the whole process
    .AddElectricTable<Project, Guid>(p => p.Id, t => t
        .Shape(ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project))
        .Shared())

    // User-dependent shape, per scope (the default): each circuit holds its own rows
    .AddElectricTable<Todo, Guid>(t => t.Id, t => t
        .Shape(user => ShapeDefinition.ForTable(
            "todos",
            where: "owner_id = $1",
            whereParams: [user.FindFirstValue("sub") ?? ""],
            typeInfo: AppJson.Default.Todo))
        .OnInsert(async ctx =>
        {
            var todo = ctx.Modified!;
            var api = ctx.Services.GetRequiredService<ITodoApi>();
            var txid = await api.CreateAsync(todo.Id, todo.Title, todo.ProjectId, ctx.CancellationToken);
            await ctx.WaitForTxAsync(txid); // ulong Postgres txid
        })
        .OnUpdate(async ctx =>
        {
            // Persist only the intent this mutation changed, not the whole Modified row
            var api = ctx.Services.GetRequiredService<ITodoApi>();
            var txid = await api.SetDoneAsync(ctx.Key, ctx.Modified!.Done, ctx.CancellationToken);
            await ctx.WaitForTxAsync(txid);
        })
        .OnDelete(async ctx =>
        {
            var api = ctx.Services.GetRequiredService<ITodoApi>();
            var txid = await api.DeleteAsync(ctx.Key, ctx.CancellationToken);
            await ctx.WaitForTxAsync(txid);
        }));
```

---

## Service Lifetimes: Singleton vs. Scoped

By default every table is per scope: each Blazor circuit, HTTP request or WebAssembly tab holds its own synced rows. Equal shapes still share one HTTP stream and materialized shape through `IElectricClient`'s cache. A `.Shared()` table (`LiveSet.Sharing`, referenced by this package) separates **shared synced truth** (singleton, pooled across users/circuits that subscribe to the same shape) from **user identity and optimistic intent** (scoped):

```text
Singleton (Process-Wide Pool, .Shared())             Scoped (Per Circuit / Request / Tab)
┌────────────────────┐      ┌──────────────────────┐  ┌──────────────────────────────────────┐
│ IElectricClient    │ ───▶ │ LiveCollectionPool   │ ─▶ ILiveTable<TRow, TKey>               │
│ (cached shapes)    │      │  ILiveCollection     │  │  + ILiveIdentity (ClaimsPrincipal)   │
└────────────────────┘      │  (ref-counted)       │  │  + VisibleWhen filter                │
                            └──────────────────────┘  │  + Optimistic overlay & transactions │
                                                      └──────────────────────────────────────┘
```

| Service | DI Lifetime | When to Inject | Notes |
| --- | --- | --- | --- |
| `ILiveTable<TRow, TKey>` | **Scoped** | Razor components, scoped view-models, minimal API / controller handlers | Includes the current user's shape, `VisibleWhen`, and this scope's optimistic mutations. **Never inject into a singleton** (fails DI scope validation). |
| `ILiveTransactions` / `LiveAction<T>` | **Scoped** | Components & scoped services running multi-row or cross-table optimistic writes | Coordinates atomic rollback across participating scoped tables. |
| `ILiveIdentity` | **Scoped** | Automatic (`AddBlazor()` wires `AuthenticationStateProvider`) | Consumed as a reactive stream; never blocks DI resolution. |
| `ILiveCollection<TRow, TKey>` | **Singleton** | Hosted services, background workers, server-side caches (**fixed** `.Shape(def).Shared()` tables only) | Read-only synced rows (`Connect()`, `Lookup(key)`). No optimistic overlay and **bypasses `VisibleWhen`** — never render a user's UI directly from it. |
| `ILiveCollectionSource<TRow, TKey>` | **Singleton** | Hosted services & background jobs inspecting **user-dependent** `.Shape(user => ...).Shared()` tables | Call `using var lease = source.Acquire(user)` or `source.Acquire(shape)` to borrow a ref-counted `ILiveCollectionLease<TRow, TKey>`. **Always dispose leases**; an undisposed lease pins the shape against idle eviction. |
| `IElectricClient` | **Singleton** | Registered once via `AddElectricSql(...)` | Owns HTTP connections, shape caching, and idle eviction. |

### Resolving Scoped Services in Mutation Handlers

`AddElectricTable(...)` runs once at application startup, so its builder lambdas must **not** capture scoped services from outer variables. Instead, resolve scoped services (`HttpClient`, API clients, `DbContext`, auth tokens) from `ctx.Services`, which is the `IServiceProvider` of the scope that triggered the mutation:

```csharp
.OnUpdate(async ctx =>
{
    var api = ctx.Services.GetRequiredService<ITodoApi>(); // resolved from the mutating circuit/tab scope
    var txid = await api.RenameAsync(ctx.Key, ctx.Modified!.Title, ctx.CancellationToken);
    await ctx.WaitForTxAsync(txid);
})
```

---

## Partitioning & Visibility

### Core Rule: One Table = One Pooled Shape per Scope

Each distinct shape resolved by `.Shape(...)` maps to **one** `LiveCollection` in the pool (the scope's, or the process-wide one for `.Shared()` tables) keyed by `ElectricSourceKey` (table, `where`, `params`, `columns`, `replica`, and `log`). LiveSet deliberately never merges multiple shapes into a single table, because a row moving between two shapes would arrive as an uncoordinated delete on one stream and insert on another.

Choose the shape pattern that matches your data's ownership:

#### 1. Shared Global Table
Every circuit shares a single collection and a single upstream Electric subscription:

```csharp
t.Shape(ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project))
```

#### 2. Per-User or Per-Tenant Table
Scopes whose users map to equal `(where, params)` share one collection; users with no active circuits hold zero rows in memory:

```csharp
t.Shape(user =>
{
    var userId = user.FindFirstValue("sub") ?? "";
    return ShapeDefinition.ForTable("todos", "owner_id = $1", [userId], AppJson.Default.Todo);
})
```

- When `AuthenticationStateProvider` emits a refreshed token with the **same** claims, the resolved `ElectricSourceKey` is unchanged and nothing reconnects.
- When the user signs in, signs out, or switches accounts, `LiveTable` releases the old collection, acquires the new one, transitions rows via `EditDiff` without an empty flash, and aborts in-flight optimistic mutations from the previous identity with `LiveIdentityChangedException`.

#### 3. Multi-Team / Combined Ownership (`= ANY($n)` + `PgArray.Literal`)
When a user can see rows across multiple teams or workspaces in one unified table, express it as **one compound `where` clause** using `= ANY($n)` and `PgArray.Literal(...)`:

```csharp
t.Shape(user =>
{
    var userId = user.FindFirstValue("sub") ?? "";
    var teamIds = user.FindAll("team_id").Select(c => c.Value).OrderBy(id => id, StringComparer.Ordinal);
    return ShapeDefinition.ForTable(
        "todos",
        where: "owner_id = $1 OR team_id = ANY($2)",
        whereParams: [userId, PgArray.Literal(teamIds)],
        typeInfo: AppJson.Default.Todo);
})
```

- Sorting `teamIds` keeps the pool key deterministic regardless of claim order.
- Keeping `where` static (`= ANY($2)`) instead of interpolating `$2, $3, ...` avoids SQL template proliferation, and moving a row from one of the user's teams to another arrives on the single shape stream as one atomic `update`.

### Never Partition by Headers or Credentials

- **Headers and secrets are excluded from `ElectricSourceKey`.** Parameters named `secret`, `api_secret`, `token`, `access_token`, `api_key`, or `password` (and all HTTP headers) are stripped from pool keys so secrets never leak into Blazor prerender seeds and token rotations do not duplicate collections.
- **Consequence:** Never rely on an upstream proxy that serves different row slices for the same `(table, where, params)` based solely on a `Cookie` or `Authorization` header — two users on Blazor Server would compute the same `ElectricSourceKey` and share one pooled collection! Always include the partitioning identity (`owner_id = $1`, `tenant_id = $1`) in `where` / `whereParams`.
- **Dynamic `RequestValue` delegates are rejected** on user-dependent shapes because per-call delegate instances defeat value-based pooling.

### When to Use `VisibleWhen`

Prefer Postgres-side filtering in `.Shape(...)` whenever possible so unauthorized rows never leave Electric. Add `.VisibleWhen((user, row) => ...)` only when:
1. You intentionally share **one** global/tenant shape across many users on Blazor Server (e.g. a small reference table) and filter rows per user in memory, or
2. Visibility depends on fine-grained claim logic that Electric's `where` syntax cannot express.

`VisibleWhen` is enforced across `Connect()`, `Lookup()`, `Insert()`, `Update()`, and `Delete()` (mutations on invisible rows throw `KeyNotFoundException` before any handler runs). When prerender seeding is enabled on a table with `VisibleWhen`, only visible rows are serialized and the Electric `ResumeToken` is omitted so hidden rows can never be inferred from resume offsets.

---

## Blazor Rendering Modes & Architecture

Component code and table registrations (`AddAppTables()`) stay **100% identical** across Blazor Server, WebAssembly, and Auto render modes. Only how `IElectricClient` and `ITodoApi` are wired differs per host:

| Render Mode | Where `LiveTable` Runs | Where `IElectricClient` Connects | Collection Pooling | Prerender Seeding (`Persist` + `UsePersistedTable`) |
| --- | --- | --- | --- | --- |
| **Interactive Server** | Server circuit | Directly to internal Electric (`http://electric:3000` + `Secret`) | Per circuit; `.Shared()` tables are shared across all circuits in the server process | Optional for `.Shared()` tables (prerender and circuit share the in-process pool) |
| **Interactive WebAssembly** | Browser (`wasm`) | Browser → Your ASP.NET Core auth proxy (`MapElectricShapes`) → Electric | Per browser tab | Hydrates initial rows from HTML and resumes from `(handle, offset)` without re-downloading the snapshot |
| **Interactive Auto** | Server on first visit; WASM once cached | Server → Electric directly; Browser → `MapElectricShapes` proxy | As Interactive Server on the server; per-tab in WASM | Seamless handoff for both initial visit and subsequent WASM loads |
| **Static SSR (prerender)** | Server HTTP request | Directly to internal Electric | Reuses the server's singleton `LiveCollectionPool` for `.Shared()` tables | Serializes synced snapshot + resume token into `PersistentComponentState` |

### Complete Isomorphic Setup (`InteractiveAuto` / `InteractiveWebAssembly` + Server)

#### 1. Shared Table Registrations (`MyApp.Client/AppTables.cs`)

```csharp
public static class AppTables
{
    public static ShapeDefinition<Project> Projects { get; } =
        ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project);

    public static ShapeDefinition<Todo> TodosFor(string userId) =>
        ShapeDefinition.ForTable("todos", "owner_id = $1", [userId], AppJson.Default.Todo);

    public static string UserId(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true } ? user.FindFirstValue("sub") ?? "" : "";

    public static LiveSetBuilder AddAppTables(this IServiceCollection services) =>
        services.AddLiveSet()
            .AddBlazor() // wires AuthenticationStateProvider -> ILiveIdentity + LiveSeedState
            .AddElectricTable<Project, Guid>(p => p.Id, t => t
                .Shape(Projects)
                .Persist(AppJson.Default.Project))
            .AddElectricTable<Todo, Guid>(t => t.Id, t => t
                .Shape(user => TodosFor(UserId(user)))
                .Persist(AppJson.Default.Todo)
                .OnUpdate(async ctx =>
                {
                    var api = ctx.Services.GetRequiredService<ITodoApi>();
                    var txid = await api.SetDoneAsync(ctx.Key, ctx.Modified!.Done, ctx.CancellationToken);
                    await ctx.WaitForTxAsync(txid);
                }));
}
```

#### 2. Server Host (`MyApp/Program.cs` — `ElectricSql.AspNetCore`)

The server talks to Electric directly (attaching `Electric:Secret`), serializes authentication state for WASM, and exposes `MapElectricShapes` so browsers can only sync server-approved shapes for their authenticated `ClaimsPrincipal`:

```csharp
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents()
    .AddAuthenticationStateSerialization();

builder.Services.AddCascadingAuthenticationState();

builder.Services.AddElectricSql(o =>
{
    o.BaseUri = new Uri(builder.Configuration["Electric:Url"]!);
    o.Secret = builder.Configuration["Electric:Secret"];
    o.TypeInfoResolver = AppJson.Default;
});

builder.Services.AddScoped<ITodoApi, ServerTodoApi>();
builder.Services.AddAppTables();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

// Browsers never see Electric:Secret and cannot tamper with `where` or `params`:
app.MapElectricShapes("/electric/v1/shape", shapes => shapes
        .Add(AppTables.Projects)
        .Add("todos", user => AppTables.TodosFor(AppTables.UserId(user))))
   .RequireAuthorization();
```

#### 3. WebAssembly Client Host (`MyApp.Client/Program.cs`)

The browser points `AddElectricSql` at the app origin's `/electric/v1/shape` proxy endpoint and deserializes the server's `AuthenticationState`:

```csharp
var builder = WebAssemblyHostBuilder.CreateDefault(args);
var origin = new Uri(builder.HostEnvironment.BaseAddress);

builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthenticationStateDeserialization();

builder.Services.AddElectricSql(o =>
{
    o.BaseUri = origin;
    o.ShapePath = "electric/v1/shape";
    o.TypeInfoResolver = AppJson.Default;
});

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = origin });
builder.Services.AddScoped<ITodoApi, HttpTodoApi>();
builder.Services.AddAppTables();
```

#### 4. Interactive Component (`TodoPage.razor`)

Call `UsePersistedTable` in `OnInitialized` on the component carrying `@rendermode` **before** `UseLiveQuery` subscribes to the table:

```razor
@page "/todos"
@rendermode InteractiveAuto
@inherits LiveComponentBase
@inject ILiveTable<Todo, Guid> Todos

@if (todos.IsLoading)
{
    <p>Loading…</p>
}
else
{
    @foreach (var todo in todos.Items)
    {
        <TodoItem Row="todo" />
    }
}

@code {
    private LiveQuery<Todo> todos = default!;

    protected override void OnInitialized()
    {
        UsePersistedTable(Todos); // seeds WASM from SSR snapshot + resumes Electric offset
    }

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        todos = UseLiveQuery(Todos, order: LiveOrder.By((Todo t) => t.CreatedAt));
        base.BuildRenderTree(builder);
    }
}
```
*(In standard `.razor` files, call `var todos = UseLiveQuery(...)` directly at the top of markup alongside `UsePersistedTable(Todos)` in `OnInitialized()`, and `await todos.WaitForLoadAsync()` in `OnInitializedAsync()` if you want SSR prerendering to wait for the initial snapshot.)*

---

## Transaction Fences & Production Notes

### Returning `txid` from Postgres (`ITxFence<ulong>`)

Return `pg_current_xact_id()::xid8::text` (parsed with `ulong.Parse(..., CultureInfo.InvariantCulture)`) inside the same SQL transaction that performs your `INSERT` / `UPDATE` / `DELETE`:

```sql
UPDATE todos SET done = $2 WHERE id = $1 AND owner_id = $3
RETURNING pg_current_xact_id()::xid8::text;
```

- **Glitch-free handoff:** `await ctx.WaitForTxAsync(txid)` resolves strictly *after* `LiveCollection` has applied the synced batch containing `txid`, so dropping the optimistic transaction never flashes stale state.
- **Cold shapes & 409 rotations:** Fence waits also resolve from Electric `snapshot-end` visibility metadata (`xmin` / `xmax` / `xip_list`), so writes committed before a cold shape connects or across a `409 Must-Refetch` rotation never time out falsely.
- **Server-normalized columns:** `ElectricLiveSync` implements `ITxFenceDeliveryProbe<ulong>`, so if a Postgres trigger or `DEFAULT` normalizes a column (for example stamping `updated_at` or trimming `title`), the optimistic entry retires cleanly as soon as its `txid` batch arrives.
- **Writes that leave the shape:** A fence only resolves when the Postgres transaction modifies a row visible in the shape. If an API call moves a row *out* of the shape's `where` filter (or writes only to another table), **do not** call `ctx.WaitForTxAsync(txid)` — otherwise the handler will wait until `FenceTimeout` (default 15 s) and roll back.

### High-Concurrency HTTP/2 on Blazor Server

On Blazor Server, each active per-user shape maintains a live long-poll (or SSE stream) from your server to Electric (e.g. 1,000 concurrent users × 3 per-user shapes = 3,000 concurrent streams). Configure the Electric `HttpClient` to use HTTP/2 with multiple connections enabled so thousands of shapes multiplex over a handful of TCP sockets:

```csharp
using System.Net;

builder.Services.AddElectricSql(o =>
{
    o.BaseUri = new Uri(builder.Configuration["Electric:Url"]!);
    o.Secret = builder.Configuration["Electric:Secret"];
})
.ConfigureHttpClient(client =>
{
    // Electric supports h2 over TLS or prior-knowledge h2c on internal networks:
    client.DefaultRequestVersion = HttpVersion.Version20;
    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    EnableMultipleHttp2Connections = true,
});
```
