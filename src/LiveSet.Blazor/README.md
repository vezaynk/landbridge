# LiveSet.Blazor

Blazor integration for LiveSet (spec: `docs/liveset-spec.md` §8). Blazor Server, WebAssembly and Auto; `net10.0`.

## Registration

```csharp
builder.Services.AddCascadingAuthenticationState();        // or any AuthenticationStateProvider
builder.Services.AddLiveSet()
    .AddBlazor()                                           // auth-backed ILiveUser + LiveSeedState (scoped)
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Shape(...)                                        // a connector's source
        .Persist(AppJson.Default.Todo));                   // optional: prerender seeding
```

`AddBlazor()` replaces the core's anonymous user with `AuthenticationStateLiveUser`, which exposes
`IObservable<ClaimsPrincipal> User` from `AuthenticationStateProvider` and never blocks DI resolution. It is not
`ILiveContext`; the core composes that user with any `WithContext` values.

## Hooks

```razor
@inherits LiveComponentBase
@inject ILiveTable<Todo, Guid> Todos
@inject ILiveTable<Project, Guid> Projects
@{
    var search = UseReactiveVar(_search);
    var todos = UseLiveQuery(
        () => Todos
            .Where(search, (t, s) => t.Title.Contains(s, StringComparison.OrdinalIgnoreCase))
            .LeftJoin(Projects, t => t.ProjectId, (t, p) => (Todo: t, ProjectName: p?.Name)),
        order: LiveOrder.By(((Todo Todo, string? ProjectName) v) => v.Todo.Title));
}
@if (todos.IsLoading) { <p>Loading…</p> }
else { @foreach (var row in todos.Items) { <TodoRow Todo="row.Todo" ProjectName="row.ProjectName" /> } }
@code { private string _search = ""; }
```

- `UseLiveQuery(table, order?, limit?)` and `UseLiveQuery(() => LiveStream, order?, limit?)` discover every table (or
  per-query subset load on `.OnDemand()` / `.Progressive()` tables) the query touches (`Where`, `Filter`, `Select`,
  `LeftJoin`, `InnerJoin`, `Query()`, `QueryWithMetadata()`) automatically for `IsLoading`, `Error`, and fluent `OrderBy`
  comparers; raw `IObservable<IChangeSet<TView, TKey>>` overloads remain available.
- `UseLiveRow(table, key)` watches a single row by key (`findOne`), rebinding cleanly when `key` changes.
- `UseReactiveVar(value)` turns component parameters or state into a call-site-scoped `ReactiveVar<T>` with no
  `OnParametersSet` or `Dispose` boilerplate.
- `TrackMutation(transaction)` observes `IsPersisted` without `async void` and surfaces rollback errors in
  `MutationError`.
- `LiveQuery.Items` is an immutable snapshot swapped on the dispatcher; `IsLoading` (waitFor only) clears once every
  listed table has been synced, and stays cleared; `WaitForLoadAsync()` awaits it (useful while prerendering).
- Components that can't inherit use `LiveBinder` (`new LiveBinder(InvokeAsync, StateHasChanged)`, disposed with the
  component).

## Prerender seeding

Call `UsePersistedTable(table)` (or `LiveSeedState.Persist(this, table)` from components that don't inherit
`LiveComponentBase`) in `OnInitialized` of an interactive component (one with an `@rendermode`, not a static shell when
`@rendermode` sits on a child) before any query over the table. Each registration is bound to that component and its
render mode, so each persisting callback writes only the tables that component opted into. While prerendering, the
table's seed is persisted with `PersistentComponentState`; on the interactive side it is offered to the table
(`TrySeed`) before the table connects. Rows are serialized through the table's `Persist(JsonTypeInfo)` contract.
`PersistentComponentState`'s public API is JSON-only, so the seed travels as a JSON string (a built-in converter, no
reflection over app types), making `UsePersistedTable` and `LiveSeedState.Persist` trim- and AOT-safe with no
`[RequiresUnreferencedCode]` / `[RequiresDynamicCode]` warnings. When a client disables reflection-based
`System.Text.Json` (`JsonSerializerIsReflectionEnabledByDefault=false`), `LiveSeedState` reads and writes the same
JSON-string envelope through `PersistentComponentState`'s byte store directly (note that ASP.NET Core's server-side
`PrerenderComponentApplicationStore` still requires reflection-enabled `System.Text.Json` to emit the outer HTML comment
on .NET 10, whereas Blazor WebAssembly restores it via a source-generated context).
