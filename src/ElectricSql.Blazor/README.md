# ElectricSql.Blazor

Blazor components and hooks for [ElectricSql](https://www.nuget.org/packages/ElectricSql) shapes. Works across Blazor
Server, WebAssembly, InteractiveAuto, Static SSR, and `[StreamRendering]`. Register the client with
`services.AddElectricSql(o => { o.BaseUri = ...; o.TypeInfoResolver = AppJson.Default; })`.

## Hooks: `ElectricComponentBase`

The counterpart of `useShape`. Each call site holds one subscription; equal arguments on later renders reuse it, and
everything is released when the component is disposed.

```razor
@inherits ElectricComponentBase

@{
    var runnersById = UseShapeIndex(Shapes.Runners, r => r.Id);
    var sessions = UseShape(Shapes.SessionsFor(RunnerId));
    var openCount = UseShape(Shapes.OpenAttention, s => s.Rows.Count); // re-renders only when Count changes
}

@if (runnersById is not null && sessions is { IsUpToDate: true })
{
    @foreach (var s in sessions.Rows)
    {
        <SessionCard Session="s" Runner="runnersById.GetValueOrDefault(s.RunnerId)" />
    }
}
```

`UseObservable(source, dependencies)` does the same for any `IObservable<T>`, such as a System.Reactive
`CombineLatest` across shapes. Pass `dependencies` when `source` is rebuilt on each render.

Hooks keep their subscription until the component is disposed, even if a later render stops calling them (for example
inside an `@if`). Put conditional or per-row subscriptions in `<ShapeView @key="...">` or a child component so they are
released with it.

## Components, Loading, Errors & `DeferRendering`

- `<ShapeView Shape="..." Context="state">` (or `TRow` + `Options`): renders a shape with optional `Loading`, `Empty`,
  and `ErrorContent` templates, plus `DeferRendering`.
- `<ObservableView Stream="..." Dependencies="..." Context="val">`: renders any `IObservable<T>`.
- `<CascadingShape Shape="..." Name="...">`: provides a `ShapeState<TRow>` to descendants via `[CascadingParameter]`.
- `<ElectricDefaults>`: cascades app-wide or subtree defaults for `Loading`, `ErrorContent`, and `DeferRendering`.

Nothing is hard-coded into your DOM:
- **Loading:** renders `Loading` (or `<ElectricDefaults>`'s `Loading`), or nothing when unset—safe inline inside navbars and badges.
- **Errors:** renders `ErrorContent` (or `<ElectricDefaults>`'s `ErrorContent`), or rethrows to Blazor's standard `<ErrorBoundary>` when unset.
- **`DeferRendering`:** awaits initial sync in `OnParametersSetAsync` (so Static SSR and `@attribute [StreamRendering]` emit synced HTML) and holds the previously rendered content in place while transitioning to new parameters instead of flashing a spinner.

```razor
<ElectricDefaults DeferRendering="true">
    <Loading><MyAppSkeleton /></Loading>
    <ErrorContent Context="ex"><MyErrorAlert Exception="ex" /></ErrorContent>
    <ChildContent>
        @Body
    </ChildContent>
</ElectricDefaults>
```

## Background tabs (WebAssembly)

`builder.Services.AddElectricBrowserVisibility()` pauses streams while the tab is hidden and catches up when it is
shown, like the TypeScript client in browsers. It does nothing in Blazor Server, where streams are shared between users.

## Authorizing Proxy for Blazor WebAssembly

Never ship `ELECTRIC_SECRET` to browsers. Front Electric with an ASP.NET Core Minimal API endpoint that authenticates
the user, pins the table and tenant filter, forwards `ElectricProtocol.QueryParameters`, and streams SSE unbuffered:

```csharp
app.MapMethods("/api/shapes/todos", ["GET", "POST"], async (
    HttpContext ctx,
    IHttpClientFactory httpFactory,
    IConfiguration config,
    CancellationToken ct) =>
{
    var userId = ctx.User.FindFirst("sub")?.Value;
    if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

    var upstream = new UriBuilder(new Uri(new Uri(config["Electric:Url"]!), "v1/shape"));
    var query = new List<string>
    {
        "table=todos",
        "where=" + Uri.EscapeDataString("owner_id = $1"),
        "params%5B1%5D=" + Uri.EscapeDataString(userId),
    };
    if (config["Electric:Secret"] is { Length: > 0 } secret)
        query.Add("secret=" + Uri.EscapeDataString(secret));

    foreach (var name in ElectricProtocol.QueryParameters)
    {
        if (ctx.Request.Query.TryGetValue(name, out var val))
            query.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(val.ToString()));
    }
    upstream.Query = string.Join('&', query);

    using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), upstream.Uri);
    if (HttpMethods.IsPost(ctx.Request.Method))
    {
        req.Content = new StreamContent(ctx.Request.Body);
        if (ctx.Request.ContentType is { } contentType)
            req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
    }
    if (ctx.Request.Headers.Accept.Count > 0)
        req.Headers.TryAddWithoutValidation("Accept", ctx.Request.Headers.Accept.ToArray());

    var http = httpFactory.CreateClient("ElectricProxy"); // configure with Timeout = InfiniteTimeSpan
    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

    ctx.Response.StatusCode = (int)resp.StatusCode;
    foreach (var header in resp.Headers.Concat(resp.Content.Headers))
    {
        if (header.Key.StartsWith("electric-", StringComparison.OrdinalIgnoreCase) ||
            header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
            header.Key.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Headers[header.Key] = header.Value.ToArray();
        }
    }

    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
    if (resp.StatusCode != System.Net.HttpStatusCode.NoContent)
        await resp.Content.CopyToAsync(ctx.Response.Body, ct);

    return Results.Empty;
});
```
