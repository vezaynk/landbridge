# Blazor + LiveSet • TodoMVC

[TodoMVC](https://todomvc.com) ([app spec](https://github.com/tastejs/todomvc/blob/master/app-spec.md)) written with
Blazor WebAssembly and LiveSet. Everything runs in the browser: there is no server state, API, database or storage.

## Run

```sh
dotnet run --project samples/LiveSet.TodoMvc
```

Then open http://localhost:5190.

## How it works

The point of the sample is local reactivity, the same thing TanStack DB's local collections show:

| TanStack DB | Here |
| --- | --- |
| `createCollection(localOnlyCollectionOptions({ getKey }))` | `AddTable<Todo, Guid>(todo => todo.Id, t => t.Local())` (`Program.cs`) |
| `useLiveQuery(q => q.from(...).where(...))` | `UseLiveQuery(() => Todos.Connect().Filter(_filter, ...))` in `TodoApp` |
| `collection.insert / update / delete` | `Todos.Insert / Update / Delete`, optimistic, rolled back if the save fails |

- **Table.** One local, in-memory LiveSet table. Todos survive navigating between `/`, `/active` and `/completed`, and
  are gone on reload. This departs from the spec's persistence rule on purpose: the sample shows local reactivity with
  nothing else in the way. To persist, swap `.Local()` for `LiveSet.BrowserStorage`'s
  `.LocalStorage("todos-liveset", typeInfo)` (keeps todos across reloads and tabs) or `.SessionStorage(...)` (per tab).
- **Queries** (`Components/Pages/TodoApp.razor`): all todos, for the counter, toggle-all and footer; and the routed view,
  filtered on the model with a `ReactiveVar<TodoFilter>` that the route sets. Changing the filter or any todo
  re-renders only what changed.
- **Components.** `TodoItem` handles editing: double-click to edit, save on Enter or blur, Escape to discard, and an
  empty title deletes the todo. `TodoFooter` has the counter, the filters and Clear completed.
- **Routing.** Blazor's router, as the spec asks when a framework has one, with `/`, `/active` and `/completed`.
  `NavLink` toggles the `selected` class. The filter is in the URL.
- **Hosting.** Standalone WebAssembly; `dotnet run` serves it with the WebAssembly dev server, which falls back to
  `index.html` for the routes. Blazor Server and Auto modes aren't covered yet.
- **Tabs.** Each tab has its own todos.
- **Styles.** `todomvc-common/base.css` and `todomvc-app-css/index.css` are copied unchanged from the npm packages
  (versions 1.0.5 and 2.4.3) into `wwwroot/css`, with their licenses. There is no npm in this .NET sample, so they are
  vendored instead of installed. `todomvc-common/base.js` (the "learn" sidebar) is not used.
