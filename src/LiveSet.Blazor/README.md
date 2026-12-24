# LiveSet.Blazor

Blazor integration for [LiveSet](https://github.com/vezaynk/landbridge/blob/master/src/LiveSet/README.md) ([User Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md#6-blazor-integration-livesetblazor) · [Spec §8](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-spec.md)). Blazor Server, WebAssembly and Auto; `net10.0`.

## Registration

```csharp
builder.Services.AddCascadingAuthenticationState();        // or any AuthenticationStateProvider
builder.Services.AddLiveSet()
    .AddBlazor()                                           // auth-backed ILiveUser + LiveSeedState (scoped)
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Electric(...)                                        // a connector's source
        .PrerenderSeed());                                 // optional: prerender seeding
```

`AddBlazor()` replaces the core's anonymous user with `AuthenticationStateLiveUser`, which exposes
`IObservable<ClaimsPrincipal> User` from `AuthenticationStateProvider` and never blocks DI resolution. It is not
`ILiveContext`; the core composes that user with any `WithContext` values.

## Queries in components

Keep each query in a field and create it in `OnInitialized`, or in `OnParametersSet` if it depends on a parameter:

```razor
@inherits LiveComponentBase
@inject ILiveTable<Todo, Guid> Todos

<input @bind="_search.Value" @bind:event="oninput" />
@if (_todos?.Error is { } error) { <p>Couldn't load: @error.Message</p> }
else if (_todos is null or { IsLoading: true }) { <p>Loading…</p> }
else { @foreach (var todo in _todos) { <TodoRow Todo="todo" /> } }

@code {
    [Parameter] public Guid ProjectId { get; set; }

    private readonly ReactiveVar<string> _search = new("");
    private LiveQuery<Todo>? _todos;

    protected override void OnParametersSet()
    {
        var projectId = ProjectId;
        _todos = LiveQuery(
            () => Todos.Where(t => t.ProjectId == projectId && t.Title.Contains(_search.Value)),
            dependencies: projectId);
    }
}
```

The query is rebuilt only when `dependencies` changes, and ends with the component. For a query that depends on another
query's rows (the answers of the selected scan), use a child component that takes the value as a parameter: new rows
render the parent but don't run its `OnParametersSet`.

The same methods can be called in the markup, hook style, where every render's call returns the same query:

```razor
@inherits LiveComponentBase
@inject ILiveTable<Todo, Guid> Todos
@inject ILiveTable<Project, Guid> Projects
@{
    var search = ReactiveVar(_search);
    var todos = LiveQuery(
        () => Todos
            .Where(search, (t, s) => t.Title.Contains(s, StringComparison.OrdinalIgnoreCase))
            .LeftJoin(Projects, t => t.ProjectId, (t, p) => (Todo: t, ProjectName: p?.Name)),
        order: LiveOrder.By(((Todo Todo, string? ProjectName) v) => v.Todo.Title));
}
@if (todos.Error is { } error) { <p>Couldn't load: @error.Message</p> }
else if (todos.IsLoading) { <p>Loading…</p> }
else { @foreach (var row in todos) { <TodoRow Todo="row.Todo" ProjectName="row.ProjectName" /> } }
@code { private string _search = ""; }
```

(Earlier versions had these methods with a `Use` prefix, such as `UseLiveQuery` and `UseReactiveVar`, and called
`PrerenderSeed` `UsePersistedTable`; those names still work.)

- `LiveQuery(table, order?, limit?)` and `LiveQuery(() => LiveStream, order?, limit?)` discover every table (or
  per-query subset load on `.OnDemand()` / `.Progressive()` tables) the query touches (`Where`, `Filter`, `Select`,
  `LeftJoin`, `InnerJoin`, `Query()`, `QueryWithMetadata()`) automatically for `IsLoading`, `Error`, and fluent `OrderBy`
  comparers; raw `IObservable<IChangeSet<TView, TKey>>` overloads remain available.
- `LiveRow(table, key)` watches a single row by key (`findOne`), rebinding cleanly when `key` changes.
- `ReactiveVar(value)` turns component parameters or state into a call-site-scoped `ReactiveVar<T>` with no
  `OnParametersSet` or `Dispose` boilerplate.
- `PacedMutations(transactions, onMutate, persist, strategy)` creates a component-lifetime `LivePacedMutations<TInput>` (`Debounce`, `Throttle`, `Queue`) that updates callbacks across renders and flushes pending edits on unmount.
- **Ignored transactions (`LIVESET002`, a suggestion).** Points out a mutation whose `LiveTransaction` is dropped: if saving
  fails, the change disappears without the user seeing why. Use `TrackMutation(...)`, `await`, or `_ =` if that is intended. In `async` code the
  compiler warns itself (CS4014).
- **Exhaustive dependencies analyzer (`LIVESET001`).** `LiveSet.Blazor` bundles a Roslyn analyzer that inspects
  `LiveQuery` (`query`/`pipeline`, `waitFor`, `order`, `comparer`), `LiveRow` (`comparer`) and `LiveValue`
  (`value`, `initial`) and warns
  when an argument captures an untracked parameter, mutable field/property or local without wrapping it in
  `ReactiveVar(...)` at the render site or listing it in `dependencies` (with prefix matching such as `Filter` for
  `Filter.CategoryId`, stopping at stable reactive/table instances so `dependencies: search` does not silence
  `search.Value`). `[Inject]` services, `readonly`/`const`/`static` members, comparers, callbacks, and reactive streams
  (`ILiveTable`, `LiveStream`, `LiveIndex`, `LiveIndexMatch`, `ILiveContext`, `ILiveUser`, `ReactiveVar<T>`, `IObservable<T>` including `IsSyncedChanged` /
  `PendingCountChanged` / `ErrorChanged` / `PendingKeys` / `Changes`, and `ReactiveVar<T>.Value` inside expression-backed
  table `Where(...)` predicates) are exempt when subscribed reactively, while synchronous snapshot reads (`Value` in
  `Filter` or stream delegates, `IsSynced`, `PendingCount`, `Error`) still warn.
  Scope: the analyzer traces single-assigned locals initialized at declaration, non-overridable computed property
  getters, private stream fields/auto-properties initialized only once (`OnInitialized`/`OnInitializedAsync`,
  constructors, field/property initializers), and direct calls or same-instance method groups to non-overridable/static
  helpers in source; it stays silent on multi-assigned or reassigned streams, virtual/interface calls, and arbitrary
  delegates to avoid false positives (details in the `ExhaustiveDependenciesAnalyzer` doc comment).
- `TrackMutation(transaction)` waits for `transaction` without `async void` and surfaces rollback errors in
  `MutationError`.
- `LiveQuery.Items` is an immutable snapshot swapped on the dispatcher; `IsLoading` clears once every table (or
  on-demand subset) the query reads has loaded, and stays cleared until `dependencies` changes. To show a loading state
  when switching records on an on-demand table, pass the id as `dependencies`: a `ReactiveVar` keeps the old rows instead; `WaitForLoadAsync()` awaits it (useful while prerendering).
- Components that can't inherit use `LiveBinder` (`new LiveBinder(InvokeAsync, StateHasChanged)`, disposed with the
  component).

## Prerender seeding

Call `PrerenderSeed(table)` (or `LiveSeedState.Persist(this, table)` from components that don't inherit
`LiveComponentBase`) in `OnInitialized` of an interactive component (one with an `@rendermode`, not a static shell when
`@rendermode` sits on a child) before any query over the table. Each registration is bound to that component and its
render mode, so each persisting callback writes only the tables that component opted into. While prerendering, the
table's seed is persisted with `PersistentComponentState`; on the interactive side it is offered to the table
(`TrySeed`) before the table connects. Rows are serialized through the table's JSON contract, or the one passed to `PrerenderSeed(typeInfo)`.
`PersistentComponentState`'s public API is JSON-only, so the seed travels as a JSON string (a built-in converter, no
reflection over app types), making `PrerenderSeed` and `LiveSeedState.Persist` trim- and AOT-safe with no
`[RequiresUnreferencedCode]` / `[RequiresDynamicCode]` warnings. When a client disables reflection-based
`System.Text.Json` (`JsonSerializerIsReflectionEnabledByDefault=false`), `LiveSeedState` reads and writes the same
JSON-string envelope through `PersistentComponentState`'s byte store directly (note that ASP.NET Core's server-side
`PrerenderComponentApplicationStore` still requires reflection-enabled `System.Text.Json` to emit the outer HTML comment
on .NET 10, whereas Blazor WebAssembly restores it via a source-generated context).
