# Blazor + LiveSet • TodoMVC

[TodoMVC](https://todomvc.com) ([app spec](https://github.com/tastejs/todomvc/blob/master/app-spec.md)) written with
Blazor (Auto render mode) and LiveSet. There is no API, database or storage: the todos live in one local LiveSet table.

## Run

```sh
dotnet run --project samples/LiveSet.TodoMvc
```

Then open http://localhost:5190.

## How it works

The point of the sample is local reactivity, the same thing TanStack DB's local collections show:

| TanStack DB | Here |
| --- | --- |
| `createCollection(localOnlyCollectionOptions({ getKey }))` | `AddTable<Todo, Guid>(todo => todo.Id, t => t.Local())` (`LiveSet.TodoMvc.Client/TodoMvcServices.cs`) |
| `useLiveQuery(q => q.from(...).where(...).orderBy(...))` | `UseReactiveVar(...)` + `UseLiveQuery(() => Todos.Where(filter, ...), order: Todo.Order)` in `TodoApp` |
| `collection.insert / update / delete` | `Todos.Insert / Update / Delete`, optimistic |
| `createTransaction` / multi-row optimistic batch | `Todos.Batch(b => ...)` for `ToggleAll` and `ClearCompleted` |

- **Projects.** `LiveSet.TodoMvc` is the host: `App.razor`, the static TodoMVC CSS, and the server render modes.
  `LiveSet.TodoMvc.Client` holds the components and the LiveSet registration (`AddTodoMvc()`), which both projects
  call.
- **Auto mode.** A first visit runs on Server while the WebAssembly runtime downloads; later visits run in WebAssembly.
  The table is local and in-memory, with a scoped source: one set of todos per Server circuit or per WebAssembly app,
  so one per tab either way. Todos survive navigating between `/`, `/active` and `/completed`, and are gone on
  reload. Since nothing persists, nothing has to be handed over between modes, and the prerendered page (empty, `inert`
  until interactive) matches the interactive one.
- **Persistence.** The spec asks for persistence; the sample leaves it out on purpose to show local reactivity with
  nothing else in the way. `LiveSet.BrowserStorage`'s `.LocalStorage("todos-liveset", typeInfo)` (across reloads and
  tabs) or `.SessionStorage(...)` (per tab) swaps it in, but browser storage can't be read while prerendering, so it
  also needs prerendering off for this page.
- **Queries & batching** (`Pages/TodoApp.razor`): `UseLiveQuery(Todos, order: Todo.Order)` for the counter, toggle-all
  and footer; and `UseLiveQuery(() => Todos.Where(filter, ...), order: Todo.Order)` for the routed view, driven inline
  by `UseReactiveVar(TodoFilterExtensions.FromRoute(Filter))`. Bulk operations (`ToggleAll`, `ClearCompleted`) run in a
  single atomic `Todos.Batch(...)` transaction, and mutations are observed with `TrackMutation(...)`. Changing the
  filter or any todo re-renders only what changed.
- **Components.** `TodoItem` handles editing: double-click to edit, save on Enter or blur, Escape to discard, and an
  empty title deletes the todo. `TodoFooter` has the counter, the filters and Clear completed.
- **Routing.** Blazor's router, as the spec asks when a framework has one, with `/`, `/active` and `/completed`.
  `NavLink` toggles the `selected` class. The filter is in the URL.
- **Styles.** `todomvc-common/base.css` and `todomvc-app-css/index.css` are copied unchanged from the npm packages
  (versions 1.0.5 and 2.4.3) into `wwwroot/css`, with their licenses. There is no npm in this .NET sample, so they are
  vendored instead of installed. `todomvc-common/base.js` (the "learn" sidebar) is not used.
