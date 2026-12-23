# ElectricSql.AspNetCore

An ASP.NET Core endpoint that lets browsers sync [ElectricSQL](https://electric-sql.com) shapes without talking to
Electric directly. The browser picks one of the shapes you allow; the server builds the shape from its own definition,
adds the Electric secret, and streams Electric's response back with private caching.

```csharp
builder.Services.AddElectricSql(o =>
{
    o.BaseUri = new Uri("http://electric:3000");
    o.Secret = builder.Configuration["Electric:Secret"];
});

app.MapElectricShapes("/electric/v1/shape", shapes => shapes
        .Add(AppTables.Projects)                                            // fixed shape, named "projects"
        .Add("todos", user => AppTables.TodosFor(AppTables.UserId(user))))  // per-user shape
   .RequireAuthorization();
```

- The browser can choose only an allowed shape and Electric protocol positions (`offset`, `handle`, `live`, ...).
  `where`, `params`, `columns`, `replica` and `log` always come from the server's definition. The one exception: on a
  shape that allows subsets, the browser may ask for `log=changes_only` instead of `full`, as on-demand tables do.
- By default the browser's own definition parameters must equal the server's (`ShapeDefinitionMismatch.Reject`), which
  is what the .NET client sends when both sides share the definition. Clients that don't send them use
  `ShapeDefinitionMismatch.Ignore` and address a shape by name: `/electric/v1/shape/{name}`.
- Every shape declares its table: a fixed definition's own, or the first argument of a factory `Add` (named after
  it, or `Add(name, table, factory)` for a second shape on the same table). Only the requested table's factories run;
  if none matched and one of them throws, the request is a 500 so the client retries.
- The upstream query is built by the same code as `ElectricSql`'s `ShapeStream`, so a stream started on the server
  (for example while prerendering) can be resumed by the browser through the proxy.
- Subset snapshots (`subset__*`) are rejected unless a shape opts in with `ElectricSubsetPolicy`.

Specification: [`docs/electricsql-aspnetcore-spec.md`](https://github.com/vezaynk/landbridge/blob/master/docs/electricsql-aspnetcore-spec.md) · [LiveSet User Guide](https://github.com/vezaynk/landbridge/blob/master/docs/liveset-guide.md).
