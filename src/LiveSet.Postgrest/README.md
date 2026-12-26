# LiveSet.Postgrest

[PostgREST](https://postgrest.org) connector for [LiveSet](https://www.nuget.org/packages/LiveSet): optimistic tables in Blazor that read and
save through a PostgREST API.

```csharp
builder.Services.AddLiveSet()
    .AddPostgrest(o =>
    {
        o.Url = new Uri("https://api.example.com/");
        o.AccessToken = (sp, ct) => sp.GetRequiredService<MySession>().GetAccessTokenAsync(ct);
    })
    .AddTable<Todo, Guid>(t => t.Id, t => t
        .Postgrest("todos", AppJson.Default.Todo, o => o.PollInterval = TimeSpan.FromSeconds(30))
        .OnDemand());
```

```csharp
todos.Where(t => !t.Done).OrderBy(t => t.CreatedAt).Take(50);   // ?and=(done.eq."false")&order=created_at...&limit=50
todos.Update(id, t => t with { Done = true });                   // PATCH {"done":true}, shown at once
```

Name JSON properties after the columns, for example with `JsonKnownNamingPolicy.SnakeCaseLower`. The table needs a
primary key. For several columns, write the key as a tuple: `t => (t.TodoId, t.TagId)`.

## What to expect

- Filters, order and pages run on the server where PostgREST can express them. Results are complete even if the server
  caps its responses (`db-max-rows`).
- The row that a write returns replaces the optimistic row in the same step. A refused write is rolled back, and its
  `PostgrestException` has the database's error code.
- PostgREST doesn't report changes, so other people's appear with the next poll or `RefreshAsync()`. For live changes, use
  [LiveSet.Supabase](https://www.nuget.org/packages/LiveSet.Supabase), which is built on this package, or
  [LiveSet.ElectricSql](https://www.nuget.org/packages/LiveSet.ElectricSql).
- It is a `LiveSet.Fetch` table: `.Public()`, `RefreshAsync()` and direct writes work on it. Unlike other Fetch tables,
  every scope reads its own rows with its own token, because a policy can read any claim. `.Public()` shares one read.
- `Upsert(row)` saves the whole row whether or not one with its key exists. Row level security has to allow both the
  insert and the update.
- A batch must be all inserts, all upserts, all deletes, or the same change to every row. For anything else, call a Postgres function
  from `OnBatch` with `PostgrestRpc`.

The [LiveSet guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md#postgrest-livesetpostgrest) has the details. The
package is AOT- and trim-safe.
