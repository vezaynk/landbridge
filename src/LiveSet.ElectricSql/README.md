# LiveSet.ElectricSql

ElectricSQL connector for LiveSet. See `docs/liveset-spec.md` §9.

```csharp
builder.Services.AddElectricClient(/* ... */);
builder.Services.AddLiveSet()
    .AddElectricTable<Project, Guid>(p => p.Id, t => t
        .Shape(ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project)))           // fixed, shared
    .AddElectricTable<Todo, Guid>(t => t.Id, t => t
        .Shape(context => ShapeDefinition.ForTable(
            "todos", "owner_id = $1", [context.User.FindFirstValue("sub")!], AppJson.Default.Todo)) // per context
        .OnUpdate(async ctx =>
        {
            var result = await api.SetDone(ctx.Key, ctx.Modified!.Done);                        // persist the intent
            await ctx.WaitForTxAsync(result.TxId);                                             // ulong txid
        }));
```

- Each distinct shape is one cached stream on the singleton `IElectricClient`. Source keys (`ElectricSourceKey`) contain
  the shape's table, `where`, parameters, columns and other options, never header values. Put the user's identity in
  `where`/params. Each scope's table holds its own rows and subscribes to that stream.
- Request-dependent shapes reject dynamic `RequestValue`s.
- The fence (`ITxFence<ulong>`) resolves from change txids and from snapshot visibility. It only resolves for writes that
  touch a row in the shape.
