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
@{
    var todos = UseLiveQuery(() => Todos.Connect().Filter(search, (t, s) => t.Title.Contains(s)),
                             waitFor: [Todos], order: TodoOrder.ByTitle);
}
@if (todos.IsLoading) { <p>Loading…</p> }
else { @foreach (var todo in todos.Items) { <TodoRow Todo="todo" /> } }
@code { private readonly ReactiveVar<string> search = new(""); }
```

- `UseLiveQuery(pipeline, order?, dependencies?, comparer?)` and the `waitFor` overload; `UseLiveValue(value, initial)`;
  `ObserveStatus(tables)`. Hooks are keyed by call site (or `key:`); the pipeline is rebuilt only when `dependencies`
  changes. `order`, `comparer` and `waitFor` are captured when the pipeline is built.
- `LiveQuery.Items` is an immutable snapshot swapped on the dispatcher; `IsLoading` (waitFor only) clears once every
  listed table has been synced, and stays cleared; `WaitForLoadAsync()` awaits it (useful while prerendering).
- Components that can't inherit use `LiveBinder` (`new LiveBinder(InvokeAsync, StateHasChanged)`, disposed with the
  component).

## Prerender seeding

Call `UsePersistedTable(table)` in `OnInitialized` of an interactive component (one with an `@rendermode`, not a static
shell when `@rendermode` sits on a child) before any query over the table. That registers the persisting callback on the
component so Blazor infers its render mode and each callback writes only the tables that component opted into.
`LiveSeedState.Persist` only arms the table; a closure cannot be associated with a render mode, so a Blazor Web App
rejects it. While prerendering, the table's seed is persisted with `PersistentComponentState`; on the interactive side
it is offered to the table (`TrySeed`) before the table connects. Rows are serialized through the table's
`Persist(JsonTypeInfo)` contract. `PersistentComponentState`'s public API is JSON-only, so the seed travels as a JSON
string (a built-in converter, no reflection over app types); hosts that disable reflection-based `System.Text.Json`
entirely (`JsonSerializerIsReflectionEnabledByDefault=false`) can't persist component state of any kind on .NET 8/10.
