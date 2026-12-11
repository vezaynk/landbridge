# LiveSet.Blazor

Blazor integration for LiveSet (spec: `docs/liveset-spec.md` §8). Blazor Server, WebAssembly and Auto; `net8.0` and `net10.0`.

## Registration

```csharp
builder.Services.AddCascadingAuthenticationState();        // or any AuthenticationStateProvider
builder.Services.AddLiveSet()
    .AddBlazor()                                           // auth-backed ILiveIdentity + LiveSeedState (scoped)
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Shape(...)                                        // a connector's source
        .Persist(AppJson.Default.Todo));                   // optional: prerender seeding
```

`AddBlazor()` replaces the core's anonymous identity with `AuthenticationStateLiveIdentity`, which consumes
`AuthenticationStateProvider` as a stream and never blocks DI resolution.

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

- `UseLiveQuery(table, order?, limit?)` and `UseLiveQuery(() => LiveStream, order?, limit?)` discover every table the
  query touches (`Where`, `Select`, `LeftJoin`, `InnerJoin`, `Query()`, `QueryWithMetadata()`) automatically for
  `IsLoading` and `Error`; raw `IObservable<IChangeSet<TView, TKey>>` overloads remain available.
- `UseLiveRow(table, key)` watches a single row by key (`findOne`), rebinding cleanly when `key` changes.
- `UseReactiveVar(value)` turns component parameters or state into a call-site-scoped `ReactiveVar<T>` with no
  `OnParametersSet` or `Dispose` boilerplate.
- **Exhaustive dependencies analyzer (`LIVESET001`).** `LiveSet.Blazor` bundles a Roslyn analyzer that inspects
  `UseLiveQuery` (`query`/`pipeline`, `waitFor`, `order`, `comparer`), `UseLiveRow` (`comparer`) and `UseLiveValue`
  (`value`, `initial`) and warns
  when an argument captures an untracked parameter, mutable field/property or local without wrapping it in
  `UseReactiveVar(...)` at the render site or listing it in `dependencies` (with prefix matching such as `Filter` for
  `Filter.CategoryId`, stopping at stable reactive/table instances so `dependencies: search` does not silence
  `search.Value`). `[Inject]` services, `readonly`/`const`/`static` members, comparers, callbacks, and reactive streams
  (`ILiveTable`, `ILiveCollection`, `LiveStream`, `ReactiveVar<T>`, `IObservable<T>` including `IsSyncedChanged` /
  `PendingCountChanged` / `ErrorChanged` / `PendingKeys` / `Changes`) are exempt when subscribed directly, while
  synchronous snapshot reads on them (`Value`, `IsSynced`, `PendingCount`, `Error`) still warn.
  Scope: a stream built before `SetParametersAsync` applies the parameters is reported only when nothing may have
  replaced it before the read. The analyzer does not track values, loop iteration counts or `goto`, and treats
  indexers, method results and computed properties as unknown, so it stays silent there rather than guess (details in
  the `ExhaustiveDependenciesAnalyzer` doc comment).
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
reflection over app types); hosts that disable reflection-based `System.Text.Json` entirely
(`JsonSerializerIsReflectionEnabledByDefault=false`) can't persist component state of any kind on .NET 8/10.
