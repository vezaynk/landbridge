# LiveSet.Supabase

[Supabase](https://supabase.com) connector for [LiveSet](https://www.nuget.org/packages/LiveSet): live, optimistic tables in Blazor, backed by
your project's REST API (PostgREST) for reads and writes and by Realtime (`postgres_changes`) for live changes.

```csharp
builder.Services.AddLiveSet()
    .AddSupabase(o =>
    {
        o.Url = new Uri("https://<project>.supabase.co");
        o.ApiKey = "sb_publishable_...";
        o.AccessToken = (sp, ct) => sp.GetRequiredService<MySession>().GetAccessTokenAsync(ct);
    })
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Supabase("todos", AppJson.Default.Todo)
        .OnDemand());
```

```csharp
todos.Where(t => !t.Done).OrderBy(t => t.Title).Take(50);   // loads and follows only these rows
todos.Update(id, t => t with { Done = true });               // PATCH {"done":true}, shown at once
```

Name JSON properties after the columns, for example with `JsonKnownNamingPolicy.SnakeCaseLower`.

## Set up a table

```sql
alter publication supabase_realtime add table public.todos;

alter table public.todos enable row level security;
create policy "own todos" on public.todos for all to authenticated
    using (owner_id = (select auth.uid())) with check (owner_id = (select auth.uid()));
```

It needs a primary key. For several columns, write the key as a tuple: `t => (t.TodoId, t.TagId)`. The default replica identity is enough.

## What to expect

- The connector subscribes first and reads then, and reads everything again after any interruption. An older row never
  replaces a newer one.
- The row that a write returns replaces the optimistic row in the same step.
- Every scope reads as its own user. When the user changes, the previous user's rows go at once. `.Public()` shares a
  table that anyone may read, using only the API key.
- Realtime doesn't report a `TRUNCATE`, or a row that a policy hides after a change. Use `RefreshAsync()` or
  `o.PollInterval` where that matters.
- Row level security applies to every read, write and live change. LiveSet doesn't need to know the policies.
- `Upsert(row)` saves the whole row whether or not one with its key exists. Row level security has to allow both the
  insert and the update.
- A batch must be all inserts, all upserts, all deletes, or the same change to every row. For anything else, call a Postgres function
  from `OnBatch` with `SupabaseRpc`.
- Never use a secret or `service_role` key in Blazor WebAssembly.

The [LiveSet guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md#supabase-livesetsupabase) covers guarantees, limits
and custom handlers. The package is AOT- and trim-safe and doesn't depend on the `Supabase` package. To sign in with that,
see the guide's example.
