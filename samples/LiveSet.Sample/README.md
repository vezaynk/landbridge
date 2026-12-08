# LiveSet sample: Todos + Projects

A Blazor Web App (interactive Server and WebAssembly) on LiveSet, LiveSet.Blazor and LiveSet.ElectricSql
(`docs/liveset-spec.md` §12.7).

- `projects`: one fixed shape shared by every user (`AppTables.Projects`). It is `.Shared()`, so on Blazor Server every
  circuit reads one pooled copy of the rows.
- `todos`: a per-user shape, `owner_id = $1` with the signed-in user (`AppTables.TodosFor`). It keeps the default: each
  circuit holds its own rows (the Electric client still shares one stream per shape).
- `TodoBoard.razor` (in `LiveSet.Sample.Client/Shared`, used by both pages): search through `ReactiveVar` + `Filter`,
  the many-to-one join todo → project name (`RightJoinMany` + `TransformMany`, spec §7.3), `ConnectWithMetadata()` for
  pending styling, sorted by done, then creation time.
- Mutations are optimistic and txid-fenced: the table's handlers persist the intent (`SetDone(id, done)`, add, delete)
  through `ITodoApi`, which returns `pg_current_xact_id()`, then `await ctx.WaitForTxAsync(txid)`. WebAssembly calls the
  minimal API (`/api/todos`); Blazor Server calls the same store directly.
- Identity: a fake cookie sign-in (`/account/signin/alice`, `/account/signin/bob`); WebAssembly gets the principal
  through `AddAuthenticationStateSerialization` / `AddAuthenticationStateDeserialization`.
- The browser never talks to Electric, which runs with a secret only the server knows. `/electric/v1/shape` is
  `MapElectricShapes` from ElectricSql.AspNetCore: only `todos` and `projects` are reachable, each built on the server
  from the same definitions the tables use (`todos` always gets the signed-in user's `owner_id`), and only Electric
  protocol parameters pass through. A request whose definition differs from the server's (another user's id, a
  different `where`) gets 403.
- WebAssembly starts from the prerendered rows and resumes the shapes from the prerender's handle and offset (§8.3).
- `/todos/auto` uses `InteractiveAuto`: the first visit runs on a Server circuit (sharing the server's pooled
  `projects` collection) while the WebAssembly bundle downloads; later visits run in the browser, resuming from the prerender.
  The board shows which renderer is active.

## Run

Postgres 16 (logical replication) and Electric are resources in `LiveSet.Sample.AppHost`. That AppHost is separate
from `src/Landbridge.AppHost`. `schema.sql` is applied once, when the `liveset-sample-pgdata` volume is created.

```sh
cd samples/LiveSet.Sample
aspire run
```

Run it from this folder: its `aspire.config.json` selects the sample's AppHost. Starting it from the repository root
with `--apphost` makes the Aspire CLI rewrite the root `aspire.config.json`, which belongs to the Landbridge AppHost.

If the Landbridge AppHost is already running, add `--isolated` so the two do not share one resource-service port.

Open <http://localhost:5180>, sign in as `alice` or `bob`, then compare `/todos/server`, `/todos/wasm` and `/todos/auto`. Use a
second browser (or a private window) for the other user, or a second tab to watch changes arrive.

The AppHost injects `ConnectionStrings__Postgres`, `Electric__Url` and `Electric__Secret` (generated once and kept in the AppHost's user secrets). Reset the data by removing the
`liveset-sample-pgdata` volume, then start again.
