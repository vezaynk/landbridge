# ElectricSql.AspNetCore: Shape Proxy Specification

Status: implemented v1 (2026-12-05); see §14 for where the code differs from this text. Replaces the hand-written `MapElectricProxy` in `samples/LiveSet.Sample` with a
server-only package. Related: `docs/liveset-spec.md` §8.3 (prerender resume) and §9.3 (browser proxies, credentials).

## 1. Goals and non-goals

The browser must not talk to Electric directly: Electric has no per-user authorization, and its secret must never
reach a browser. Today the sample's proxy has two defects:

- it never sends the Electric secret, so it only works against `ELECTRIC_INSECURE=true`;
- it rebuilds the upstream query by hand (`table`, `where`, `params[n]` only) and drops `columns`, `replica`, custom
  params and the `ColumnMapper` encoding, so it drifts from what `ElectricSql`'s own client sends. Drift changes the
  upstream shape, which breaks prerender resume (the handle from the server-side stream is unknown to the proxy's
  shape) and silently widens or narrows what the browser receives.

**Goals.**

1. An allow-list of server-defined shapes, mapped as one endpoint. The browser picks a shape by name and supplies
   Electric protocol positions (`offset`, `handle`, `live`, ...); it never supplies `where`, `params`, `columns`,
   `replica` or `log`.
2. The upstream query is built by the same code `ShapeStream` uses, so the proxy and the server-side client produce
   byte-identical shape parameters and therefore the same Electric shape and handle.
3. The proxy adds the secret from the server's `ElectricClientOptions`.
4. Correct HTTP behavior: header filtering, private caching with `Vary`, ETag revalidation, streaming of long-poll
   and SSE responses, cancellation on disconnect, sensible error mapping, redacted logging.
5. AOT- and trim-clean; `net10.0`.

**Non-goals.**

- A generic pass-through or a "rewrite the browser's `where`" callback. The allow-list *is* the security feature.
- Deriving the allow-list from LiveSet registrations. The package does not reference LiveSet; the app shares
  definitions (for example `AppTables`) between both registrations itself.
- Authentication. The app's authentication/authorization middleware runs first (`.RequireAuthorization()`).
- Writes. Mutations stay on the app's own API.
- Shared-cache (CDN) serving of authenticated shapes (§7.2).

## 2. Package

| Package | Depends on | Contents |
| --- | --- | --- |
| `ElectricSql.AspNetCore` | `ElectricSql` (exact version), `FrameworkReference Microsoft.AspNetCore.App` | `MapElectricShapes`, `ElectricShapeAllowList`, options, request pipeline |

- `net10.0`, `IsAotCompatible=true`, imports `src/Package.props`. No reflection: the endpoint is a plain
  `RequestDelegate` (no minimal-API parameter binding), error bodies are written with `Utf8JsonWriter`, logging uses
  `[LoggerMessage]`.
- `ElectricSql` stays WebAssembly-compatible and gains no ASP.NET Core reference. It adds
  `<InternalsVisibleTo Include="ElectricSql.AspNetCore" />` and an internal builder (§5). Because the two packages
  share internals, `ElectricSql.AspNetCore` pins `ElectricSql` to the exact same version (`[x.y.z]`); both ship from
  this repo together.

Layout:

```
src/ElectricSql/Internal/ShapeRequestBuilder.cs        (new, shared with ShapeStream)
src/ElectricSql.AspNetCore/
  ElectricSql.AspNetCore.csproj
  ElectricShapeEndpointRouteBuilderExtensions.cs        MapElectricShapes
  ElectricShapeProxyServiceCollectionExtensions.cs      AddElectricShapeProxy
  ElectricShapeAllowList.cs, ElectricShapeOptions.cs, ElectricSubsetPolicy.cs, ElectricShapeProxyOptions.cs
  Internal/ShapeProxyHandler.cs, ProtocolParameters.cs, ResponseHeaders.cs, Log.cs, ProxyTelemetry.cs
tests/ElectricSql.AspNetCore.Tests/
```

## 3. Public API

### 3.1 Mapping

```csharp
namespace ElectricSql.AspNetCore;

public static class ElectricShapeEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps an Electric shape endpoint at <paramref name="pattern"/> that serves only the shapes registered in
    /// <paramref name="configure"/>. Maps GET, and POST when any shape allows POST subset snapshots (§6.3).
    /// Requires <c>AddElectricSql</c> (upstream base URL, secret, named HttpClient).
    /// </summary>
    /// <returns>A convention builder for the endpoint(s): add RequireAuthorization, RequireRateLimiting, RequireCors.</returns>
    /// <exception cref="InvalidOperationException">A name is duplicated or invalid, or a fixed definition is invalid (§3.4).</exception>
    public static IEndpointConventionBuilder MapElectricShapes(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Action<ElectricShapeAllowList> configure);
}

public static class ElectricShapeProxyServiceCollectionExtensions
{
    /// <summary>Configures <see cref="ElectricShapeProxyOptions"/>. Optional: defaults apply without it.</summary>
    public static IServiceCollection AddElectricShapeProxy(this IServiceCollection services, Action<ElectricShapeProxyOptions>? configure = null);
}
```

Usage (the sample, §12):

```csharp
app.MapElectricShapes("/electric/v1/shape", shapes => shapes
        .Add(AppTables.Projects)                                           // fixed: name "projects"
        .Add("todos", user => AppTables.TodosFor(AppTables.UserId(user)))) // per user
   .RequireAuthorization();
```

### 3.2 Allow-list

```csharp
/// <summary>The shapes an endpoint serves. Requests are matched to an entry by definition, or by name in the path (§3.4).</summary>
public sealed class ElectricShapeAllowList
{
    /// <summary>Adds a fixed shape, named after <c>shape.Options.Table</c>. Validated now.</summary>
    public ElectricShapeAllowList Add<TRow>(ShapeDefinition<TRow> shape, Action<ElectricShapeOptions>? configure = null);

    /// <summary>Adds a fixed shape under an explicit <paramref name="name"/>. Validated now.</summary>
    public ElectricShapeAllowList Add<TRow>(string name, ShapeDefinition<TRow> shape, Action<ElectricShapeOptions>? configure = null);

    /// <summary>
    /// Adds a per-user shape on <paramref name="table"/>, named after it. <paramref name="factory"/> receives
    /// <c>HttpContext.User</c> on every request for that table; build the same definition
    /// as LiveSet's <c>.Electric(context => ...)</c> does from <c>context.User</c>. Throw
    /// <see cref="UnauthorizedAccessException"/> to deny the user (403). Validated per request; a definition for
    /// another table is a 500.
    /// </summary>
    public ElectricShapeAllowList Add<TRow>(string table, Func<ClaimsPrincipal, ShapeDefinition<TRow>> factory, Action<ElectricShapeOptions>? configure = null);

    /// <summary>Adds a per-user shape on <paramref name="table"/> under an explicit <paramref name="name"/>.</summary>
    public ElectricShapeAllowList Add<TRow>(string name, string table, Func<ClaimsPrincipal, ShapeDefinition<TRow>> factory, Action<ElectricShapeOptions>? configure = null);

    /// <summary>
    /// Adds a per-request shape on <paramref name="table"/>, named after it, whose definition needs I/O (team
    /// membership from a database, for example). Must produce the same definition the browser's registration
    /// produces for the same user (§3.5).
    /// </summary>
    public ElectricShapeAllowList Add<TRow>(string table, Func<HttpContext, CancellationToken, ValueTask<ShapeDefinition<TRow>>> factory, Action<ElectricShapeOptions>? configure = null);

    /// <summary>Adds a per-request shape on <paramref name="table"/> under an explicit <paramref name="name"/>.</summary>
    public ElectricShapeAllowList Add<TRow>(string name, string table, Func<HttpContext, CancellationToken, ValueTask<ShapeDefinition<TRow>>> factory, Action<ElectricShapeOptions>? configure = null);
}

/// <summary>Per-shape settings.</summary>
public sealed class ElectricShapeOptions
{
    /// <summary>Subset snapshot parameters the browser may send. <see langword="null"/> (default) rejects them (§6.3).</summary>
    public ElectricSubsetPolicy? Subsets { get; set; }
}

/// <summary>Limits on browser-supplied subset snapshot parameters (§6.3).</summary>
public sealed record ElectricSubsetPolicy
{
    public int MaxLimit { get; init; } = 1_000;            // subset__limit is required and must be 1..MaxLimit
    public int MaxOffset { get; init; } = 100_000;
    public bool AllowWhere { get; init; } = true;           // subset__where, subset__where_expr, subset__params
    public bool AllowOrderBy { get; init; } = true;         // subset__order_by, subset__order_by_expr
    public int MaxExpressionLength { get; init; } = 4_096;  // per parameter, and the POST body size
    public bool AllowPost { get; init; } = true;            // SubsetMethod.Post
}
```

`TRow` is only there so call sites can pass the `ShapeDefinition<TRow>` values that LiveSet uses; the proxy uses
`.Options` and never touches rows. A per-user factory takes a `ClaimsPrincipal` here and a `LiveContext` in LiveSet, so
share the method that builds the definition (§3.5), not the delegate.

### 3.3 Proxy options

```csharp
public sealed class ElectricShapeProxyOptions
{
    /// <summary>Named HttpClient for upstream calls. Default: ElectricServiceCollectionExtensions.HttpClientName,
    /// so the proxy shares the server client's handler (HTTP/2, timeouts).</summary>
    public string HttpClientName { get; set; } = ElectricServiceCollectionExtensions.HttpClientName;

    /// <summary>Upstream base URL, shape path, secret, client-level Params/Headers. Default (null): the app's
    /// IOptions&lt;ElectricClientOptions&gt;, i.e. exactly what the server-side IElectricClient uses.</summary>
    public ElectricClientOptions? Upstream { get; set; }

    /// <summary>What to do when the browser's own shape parameters differ from the server's (§6.2). Default Reject.</summary>
    public ShapeDefinitionMismatch DefinitionMismatch { get; set; } = ShapeDefinitionMismatch.Reject;

    /// <summary>Request headers the response varies by. Default Cookie, Authorization.</summary>
    public IList<string> Vary { get; } = ["Cookie", "Authorization"];

    /// <summary>Time to receive upstream response headers. Must exceed Electric's long-poll (~20 s). Default 60 s.</summary>
    public TimeSpan UpstreamResponseTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Longest gap between upstream body reads before the request is aborted. Default 90 s.</summary>
    public TimeSpan UpstreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Maximum length of a forwarded protocol parameter value. Default 512.</summary>
    public int MaxProtocolValueLength { get; set; } = 512;
}

public enum ShapeDefinitionMismatch
{
    /// <summary>403: the browser's definition parameters must equal the server's (safe default; detects identity drift).</summary>
    Reject,

    /// <summary>Drop the browser's definition parameters and use the server's (Electric's own proxy pattern; for non-.NET clients).</summary>
    Ignore,
}
```

### 3.4 Names and addressing

- A name is 1–128 characters of `[A-Za-z0-9_.-]`, unique (ordinal) per endpoint. `Add(ShapeDefinition)` uses
  `Options.Table`, and `Add(table, factory)` the declared table (schema-qualified tables like `app.todos` are valid
  names).
- **Declared tables.** Every entry has its table up front: a fixed definition's `Table`, or the table a factory is
  added with. Selection only considers entries on the requested table, so factories for other tables never run. A
  factory result for another table than its declared one is an invalid definition (500).
- **Selection by definition (default, `Reject` mode).** The browser's request already carries its full definition
  (`table`, `where`, `params[n]`, `columns`, `replica`, custom params), because the WASM client builds it from the same
  shared definition. The proxy takes the entries declared on the request's `table`, builds each one's definition for
  the current user (§4 step 2), and serves the one whose definition equals the browser's (the §6.2 comparison). If no
  candidate equalled the request and one failed to build (an exception other than `UnauthorizedAccessException`, or an
  invalid definition), the request is a 500 rather than a 403: the failed entry may be the shape that would have
  matched, so the client retries instead of sticking on a 403. An exact match is still served even when a sibling on
  the table failed. Otherwise no match → 403 (`shape-definition-mismatch` if one was built but differed, `shape-denied` if one
  denied the user). Two entries on one table are told apart by their `where`/params, with nothing added to the
  definition and nothing extra sent to Electric:

  ```csharp
  app.MapElectricShapes("/electric/v1/shape", shapes => shapes
      .Add("todos", user => AppTables.TodosFor(UserId(user)))                           // owner_id = $1
      .Add("todos-archived", "todos", user => AppTables.ArchivedFor(UserId(user))));    // owner_id = $1 AND archived
  ```

  Two entries that build identical definitions for a user are the same Electric shape; the first one added wins, and
  `MapElectricShapes` rejects duplicate fixed definitions at startup. Cost: one factory call per entry on that table
  (usually one or two).
- **Selection by path (`Ignore` mode).** Clients that don't send definition parameters (non-.NET clients following
  Electric's own proxy pattern) address an entry by name in the path: `{pattern}/{name}` (for example
  `/electric/v1/shape/todos-archived`). `MapElectricShapes` maps both routes; a request to `{pattern}` with only
  `table` selects the single entry declared on that table and is a 403 (`ambiguous-shape`) if there are several,
  without running any factory.
- **Why not a name parameter or a per-shape URL.** A name in the definition's `Params` would reach Electric from the
  server-side client unstripped. A per-shape `ShapeStreamOptions.Url` on the browser only would change LiveSet's source
  key (it includes the URL), so the browser's key would no longer match the prerender's and resume (liveset-spec §8.3)
  would fall back to a resync.
- The WASM client addresses the endpoint through `ElectricClientOptions.BaseUri`/`ShapePath` (the sample sets
  `ShapePath = "electric/v1/shape"`). Definitions must not set `ShapeStreamOptions.Url`: a fixed definition with
  `Url` fails at `MapElectricShapes`, a factory result with `Url` is a 500 (§8). The upstream URL always comes from
  `Upstream`.
- Definition validation (shared with `ShapeStream`'s constructor): `Table` required, no reserved names in `Params`.

### 3.5 Alignment with LiveSet

- **Same shape.** LiveSet's `.Electric(context => TodosFor(UserId(context.User)))` and the proxy's
  `.Add("todos", user => TodosFor(UserId(user)))` build the same definition from the caller's principal. LiveSet reads
  the scope's context; the proxy still reads the HTTP `ClaimsPrincipal`. On Blazor Server the circuit evaluates
  LiveSet's factory and syncs directly; on WASM the tab evaluates it (sending its parameters, which the proxy checks,
  §6.2), and the proxy evaluates its own factory again with the cookie's principal to build the upstream request.
  This holds only for shapes that are a function of the principal. A LiveSet shape that reads a `WithContext` value
  (liveset-spec §4.4: a workspace, a tenant, a locale) has no counterpart here, since the proxy's factory receives only
  the `ClaimsPrincipal`: the browser's `where` / params differ from the proxy's, `Reject` mode answers 403, and the
  prerender handle is not recognized. Such a shape stays on Blazor Server (or carries the value as a claim).
- **Resume across prerender** (liveset-spec §8.3). Prerender syncs through `IElectricClient` with
  `factory(context)`; the seed carries Electric's handle and offset. The WASM stream resumes with that handle through the
  proxy, which builds the upstream query from its `factory(user)` with the shared builder (§5): same `table`, `where`,
  `params`, `columns`, `replica`, `log` and custom params, so Electric recognizes the handle. Only protocol params and
  the secret differ, and neither is part of shape identity. The browser's definition, and so its LiveSet source key, is
  the same as the server's, because nothing about the proxy is encoded in it.
- **Claims.** WASM sees only the claims `AddAuthenticationStateSerialization` serializes (by default name and role).
  A factory reading any other claim produces a different definition on WASM than on the server: `Reject` mode turns
  that into a 403 at the first request instead of a silent resync. Use serialized claims only, or set
  `SerializeAllClaims = true`.

## 4. Request pipeline

For each GET (or allowed POST) request, after the app's auth middleware:

1. **Select.** Resolve the entry by definition or path (§3.4), among the entries declared on the requested table. No
   matching entry → 403.
2. **Define.** Fixed entry: the prevalidated definition. Factory: invoke with `HttpContext.User` (or
   `HttpContext, RequestAborted`); validate the result. `UnauthorizedAccessException` → 403; other exceptions → 500.
3. **Build the server query** with `ShapeRequestBuilder` (§5): base-URL query, definition, client-level `Params`,
   `log`, secret.
4. **Check the browser's definition parameters** (`table`, `where`, `params[*]`, `columns`, `replica`, `log`, and the
   definition's custom `Params` keys) against the server query, in `Reject` mode (§6.2).
5. **Copy protocol parameters** from the request: `offset`, `handle`, `live`, `live_sse`, `experimental_live_sse`,
   `cursor`, `expired_handle`, `cache-buster`. Each value: single occurrence, at most `MaxProtocolValueLength`;
   `offset` must be `-1`, `now` or `<digits>_<digits|inf>` (Electric returns `0_inf` at the end of a snapshot); `live`/`live_sse` must be `true`/`false`. Violation → 400.
   `subset__*` only under the entry's policy (§6.3). Every other parameter (including `secret`) is dropped and logged
   at Debug.
6. **Send upstream.** `GET` (or `POST` with the validated subset body) to `Upstream.ShapeUrl` + query, via the named
   client, `HttpCompletionOption.ResponseHeadersRead`, with `If-None-Match` and `Accept-Encoding` copied from the
   request, client-level `Upstream.Headers`, the secret header when `SecretHeaderName` is set, and
   `Accept: text/event-stream` when `live_sse=true`. The token is `RequestAborted` linked with
   `UpstreamResponseTimeout` (cancelled once headers arrive).
7. **Map the status** (§8), copy filtered headers and rewrite caching headers (§7).
8. **Stream the body** with `UpstreamIdleTimeout` (the existing internal `IdleTimeoutStream`), flushing after every
   read, until upstream ends or `RequestAborted` fires. On abort the upstream response is disposed, which resets the
   HTTP/2 stream (or closes the connection) so Electric drops the live request immediately.

## 5. Upstream query and the shared builder

`ShapeStream.BuildRequestAsync` currently inlines the definition-to-query mapping. It is split, without behavior
change, into an internal static class in `ElectricSql`:

```csharp
namespace ElectricSql.Internal;

internal static class ShapeRequestBuilder
{
    /// Base-URL query, table, where (ColumnMapper-encoded), params[n], columns (mapped and quoted), replica.
    public static void AddDefinition(SortedDictionary<string, string> query, ShapeStreamOptions options);

    /// "log": full | changes_only.
    public static void AddLog(SortedDictionary<string, string> query, ShapeStreamOptions options);

    /// Merges client-level then stream-level Params/Headers (stream wins), resolving RequestValue factories.
    public static ValueTask<(IReadOnlyDictionary<string, string> Params, IReadOnlyDictionary<string, string> Headers)>
        ResolveCustomAsync(ElectricClientOptions? client, ShapeStreamOptions options, CancellationToken ct);

    /// Secret: header when SecretHeaderName is set and canSendHeaders, else the "secret" query parameter.
    public static void AddSecret(SortedDictionary<string, string> query, IDictionary<string, string> headers,
        ElectricClientOptions? client, bool canSendHeaders);

    /// Definition keys compared in §6.2 (everything AddDefinition/AddLog/stream Params wrote).
    public static IReadOnlySet<string> DefinitionKeys(SortedDictionary<string, string> query, ShapeStreamOptions options);

    public static void ValidateDefinition(ShapeStreamOptions options); // the constructor's existing checks
}
```

`ShapeStream` keeps its own `_params`/`_headers` dictionaries (retry overrides from `OnError` mutate them) and calls
`AddDefinition`, `AddLog` and `AddSecret` from `BuildRequestAsync`; `QueryString` (`Parse`, `Build`, `Redact`) is
reused as is. The proxy calls the same methods with `canSendHeaders: true`. The protocol parameter set and the
reserved-name rule move next to the builder so both sides use one list.

`ElectricProtocol.QueryParameters` (public) is unchanged: it stays the TypeScript-compatible list for generic proxies.
Its doc comment points to `MapElectricShapes` and notes that the allow-list proxy sets `log` server-side.

**Compatibility test (required).** For a matrix of definitions (plain table; `where` + `params`; snake-case
`ColumnMapper` with camel-case `where` and `columns`; columns needing quotes (`"Order"`, `a"b`); `Replica.Full`;
`LogMode.ChangesOnly`; custom `Params`; client-level `Params`), run a real `ShapeStream`
twice against `FakeElectric`: once directly (server path, with secret), once from a second client with no secret
through `MapElectricShapes` (WASM path). The recorded upstream query strings must be identical after removing
`cache-buster`, including the `secret`. A second test covers `SecretHeaderName`.

## 6. Security model

### 6.1 What the browser controls

| Browser can | Browser cannot |
| --- | --- |
| Pick an allow-listed name | Reach any other table or shape |
| Send protocol positions (`offset`, `handle`, `cursor`, `live`, `live_sse`, `expired_handle`, `cache-buster`) | Set `where`, `params`, `columns`, `replica`, custom params, or `log` (except `changes_only` on an entry that allows subsets, below) |
| Send subset parameters, only if the entry allows them and within limits | Send or learn the secret; any `secret` it sends is dropped |
| Send `If-None-Match`, `Accept-Encoding` | Send other headers upstream (cookies and `Authorization` never leave the proxy) |

A forged `handle` or `offset` is checked by Electric against the server-built shape: at worst the browser gets a 409
or 400 for its own shape. `log` comes from the definition because it is part of shape identity in Electric, and a
`changes_only` shape is only useful with subsets, which are gated separately. So an entry that allows subsets and is
defined with the full log also serves `log=changes_only` when the browser asks for it (in both mismatch modes): the
same shape without its initial rows, which on-demand and progressive tables stream. An entry defined `changes_only`
never serves the full log, and is preferred when both kinds are registered for the shape.

### 6.2 Definition mismatch

In `Reject` mode the browser's definition parameters must equal the server's exactly (absent equals absent), compared
after encoding, which works because both sides run the same builder over the same shared definition. A mismatch is a
403 with problem type `shape-definition-mismatch`, logged at Warning with the differing keys (not values).

This turns two silent failures into visible errors: identity drift (another tab signed in as someone else, so the
cookie no longer matches the WASM principal: without the check, the tab would show the new user's rows under the old
user's cache key) and client/server definition drift (an unserialized claim, an app version skew). 403 rather than
409, because 409 makes the client refetch in a loop. `Ignore` mode exists for non-.NET clients that don't send
definitions (Electric's own proxy pattern); there the browser's values are dropped silently.

### 6.3 Subset snapshots (`subset__*`)

Off by default: any `subset__*` parameter or a POST on an entry with `Subsets = null` is a 403. Reasons: subset
queries run against Postgres on demand (cost), and `subset__where`/`order_by` can filter on columns outside the
shape's `columns`, leaking them by inference (Electric's answer is server-set `queryable_columns`).

When an entry sets `ElectricSubsetPolicy`:

- `subset__limit` required, integer `1..MaxLimit`; `subset__offset` integer `0..MaxOffset`.
- `subset__where`, `subset__params`, `subset__where_expr` only with `AllowWhere`; `subset__order_by(_expr)` only with
  `AllowOrderBy`. Each value at most `MaxExpressionLength`; `*_expr` and `subset__params` must parse as JSON
  (depth ≤ 32; `subset__params` an object of strings).
- POST (`SubsetMethod.Post`) only with `AllowPost`: `Content-Type: application/json`, body ≤ `MaxExpressionLength`,
  re-serialized with only the known fields (`where`, `params`, `limit`, `offset`, `order_by`, `where_expr`,
  `order_by_expr`) under the same rules.
- Registration fails for an entry that sets both `Subsets` and a `Columns` restriction, until definitions can carry
  `queryable_columns` (§13, Q3). The shape's own `where` still bounds every subset (Electric ANDs them).

### 6.4 Denial of service

- Every live request holds one upstream request. Browsers on HTTP/1.1 cap at 6 connections per origin, so serve the
  app over HTTP/2 (Kestrel's default with TLS); use HTTP/2 to Electric (liveset-spec §9.3, *Transport*).
- `UpstreamResponseTimeout` and `UpstreamIdleTimeout` bound stuck requests; client disconnect cancels upstream.
- Per-user concurrency and request rates are the app's policy: the returned convention builder takes
  `.RequireRateLimiting(...)`. The docs show a per-user concurrency limiter partitioned by user id.
- Parameter length limits (§4 step 5, §6.3) bound what reaches Electric; Kestrel's request limits apply as usual.
- Do not attach ASP.NET Core request timeouts shorter than a long poll to this endpoint; the docs say to use
  `.DisableRequestTimeout()` when a global `RequestTimeouts` policy exists.

## 7. Responses

### 7.1 Headers

Copied from upstream (`response.Headers` and `Content.Headers`) except:

- hop-by-hop: `Connection`, `Keep-Alive`, `Transfer-Encoding`, `TE`, `Trailer`, `Upgrade`, `Proxy-*`, and any header
  named in `Connection`;
- `Content-Length` (the body is streamed; Kestrel chunks or frames it), `Set-Cookie`, `Server`, `Alt-Svc`,
  `Access-Control-*` (Electric's `*` CORS headers must not apply to an authenticated endpoint; the app's CORS
  middleware decides).

`Content-Encoding` passes through as `HttpContent` reports it: raw bytes keep it; if the named client decompresses,
.NET removes it. Electric's `electric-*` headers, `ETag`, `Content-Type` and `Cache-Control` pass through.

### 7.2 Caching

Electric marks responses `public` with long `max-age`/`s-maxage` for its CDN model. Through the proxy every response
depends on the caller's identity (per-user shapes) or at least on their authorization (fixed shapes), so:

- `Cache-Control`: `public` → `private`; `s-maxage` and `stale-while-revalidate`/`stale-if-error` for shared caches
  are removed; `max-age` is kept so the browser's own cache still serves repeated initial chunks. If absent, `private, no-cache`
  is added, except to a 304.
- `Vary`: upstream's value plus `ElectricShapeProxyOptions.Vary` (default `Cookie, Authorization`), as the Electric auth guide
  recommends, so a browser cache never serves one user's response after a sign-out or user switch.
- `If-None-Match` is forwarded and a 304 passes through with rewritten headers. Electric's ETag is derived from the
  shape handle and offsets; per-user shapes have per-user handles, so ETags never collide across users.
- Behind a CDN, run the proxy between the CDN and the user (Electric's guidance); a CDN in front of this endpoint must
  honor `private`. Public caching of fixed shapes is out of scope for v1 (§13, Q4).

### 7.3 Streaming, SSE and HTTP/2

- Long-poll responses are small; initial chunks can be large. Both stream with a flush after every read
  (no buffering in memory).
- With `live_sse=true`, Electric answers `text/event-stream` and keeps it open. The proxy calls
  `IHttpResponseBodyFeature.DisableBuffering()`, sets `X-Accel-Buffering: no` (nginx), and flushes each read so
  events arrive one at a time. `ResponseCompression` doesn't compress `text/event-stream` by default; the docs warn
  not to add it. `UpstreamIdleTimeout` (90 s) exceeds Electric's SSE keep-alive interval.
- The named client's `DefaultRequestVersion`/`VersionPolicy` apply, so the proxy shares the server client's h2c or
  h2 setup with Electric.

## 8. Errors

Error bodies are `application/problem+json` (`type`, `title`, `status`), written without reflection; no exception
text or server definition values are ever included.

| Condition | Status |
| --- | --- |
| Missing or unknown shape name | 403 (the sample's current behavior; doesn't distinguish "absent" from "not allowed") |
| Factory throws `UnauthorizedAccessException` | 403 |
| Definition mismatch (`Reject`) | 403 `shape-definition-mismatch` |
| Subset parameters not allowed / POST not allowed | 403 / 405 |
| Invalid protocol or subset value | 400 |
| Factory throws anything else, or returns an invalid definition (including another table than declared) | 500, logged at Error (when no sibling entry on the table matched) |
| Upstream 2xx, 304, 400, 409, 429, 5xx | Passed through (409 bodies carry `must-refetch`; 429 keeps `Retry-After`) |
| Upstream 401/403 (secret wrong or missing) | 502, logged at Error: the browser's auth is not the problem, and a 401 would look like its session expired |
| Upstream unreachable / `UpstreamResponseTimeout` | 502 / 504 |
| Client disconnect | No response; logged at Debug, not as an error |

Unauthenticated requests never reach the handler when the endpoint has `.RequireAuthorization()`; the app maps them to
401 (the sample's cookie events do this for `/electric`).

## 9. Configuration

```csharp
builder.Services.AddElectricSql(o =>
{
    o.BaseUri = electricUrl;                                // http://electric:3000
    o.Secret = builder.Configuration["Electric:Secret"];    // ELECTRIC_SECRET
    o.TypeInfoResolver = AppJson.Default;
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { EnableMultipleHttp2Connections = true });

builder.Services.AddElectricShapeProxy(o => o.UpstreamIdleTimeout = TimeSpan.FromMinutes(2)); // optional
```

- One source of truth: the proxy reads base URL, shape path, secret, `SecretHeaderName`, client-level `Params` and
  `Headers` from the same `ElectricClientOptions` as the server's `IElectricClient`, which is what makes §3.5 hold.
  `Upstream` overrides it for apps that proxy to a different Electric than they sync from (rare).
- The named client must have `Timeout = InfiniteTimeSpan` (`AddElectricSql` sets it) and no resilience timeouts or
  retries (the browser's stream retries).
- Electric Cloud's `source_id`/`secret` go in `ElectricClientOptions.Params`/`Secret` and are forwarded and redacted
  like the secret.

## 10. Observability

- **Logs** (`[LoggerMessage]`, category `ElectricSql.AspNetCore.ShapeProxy`): request start/end at Debug (shape name,
  live, status, duration), denied requests at Information (name, reason), mismatches at Warning (keys only),
  upstream failures at Error. URLs go through `QueryString.Redact` (`secret`, `api_secret`, `token`, `access_token`,
  `api_key`, `password`); `where` parameter values and user identifiers are never logged above Debug.
- **Traces**: `HttpClient` instrumentation already produces the upstream span; the handler adds an `Activity` from
  `ActivitySource("ElectricSql.AspNetCore")` tagged `electric.shape.name`, `electric.live`, `electric.sse`,
  `electric.handle`.
- **Metrics** (`Meter("ElectricSql.AspNetCore")`): `electric.proxy.requests` (counter; shape, status, live),
  `electric.proxy.active_live_requests` (up/down counter; shape), `electric.proxy.request.duration` (histogram).

## 11. Testing

### 11.1 Unit (`tests/ElectricSql.AspNetCore.Tests`, TestServer + `FakeElectric`)

- Selection: by definition (two entries on one table, each request served by the matching one; no match → 403); by
  path in `Ignore` mode; `table`-only request with several entries → 403; duplicate names, invalid names and duplicate
  fixed definitions fail at mapping.
- Upstream query: definition from server only; secret added (query, and header via `SecretHeaderName`); browser
  `secret`, `where`, unknown params never forwarded; protocol params forwarded verbatim.
- Per-user factory receives the cookie principal; `UnauthorizedAccessException` → 403; other exceptions → 500 with no
  detail in the body; async factory gets `RequestAborted`.
- Mismatch: `Reject` → 403 for tampered `where`, `params[1]`, `columns`, `log`; `Ignore` → server values used.
- Subsets: rejected by default; limits, JSON validation and POST body re-serialization under a policy; registration
  fails for `Subsets` + `Columns`.
- Validation: bad `offset`/`live`, over-long values → 400.
- Headers: hop-by-hop, `Content-Length`, `Set-Cookie`, `Access-Control-*` removed; `electric-*` kept;
  `Cache-Control` rewritten; `Vary` merged; 304 passthrough with `If-None-Match`.
- Status mapping per §8, including upstream 401 → 502, timeouts → 504, 409 body intact.
- Streaming: a fake SSE upstream that writes events with delays; the test client receives each event before the next
  is written. Disconnect cancels the upstream request (FakeElectric observes `RequestAborted`).
- Redaction: captured logs never contain the secret.
- The §5 compatibility matrix, plus a `ShapeStream` regression run to prove the refactor changed nothing.

### 11.2 Sample behavior

A test hosts the sample's `Program` with `WebApplicationFactory` and a FakeElectric upstream, and asserts what the old
`MapElectricProxy` guaranteed: unknown tables → 403; anonymous → 401; `todos` upstream always has
`owner_id = $1` with the signed-in user; `projects` has no filter; `Cache-Control` private and `Vary` includes
`Cookie`; `If-None-Match` revalidates. One intended change: a browser that sends another user's `params[1]` now gets
403 (`Reject`) instead of its own rows; the test asserts that and, under `Ignore`, the old behavior.

### 11.3 Live Docker (extends `ElectricLiveDockerTests`)

Electric with `ELECTRIC_SECRET` set (not insecure): the proxy syncs; a request without the proxy's secret fails; a
server-side `ShapeStream` creates a seed, and a WASM-style stream through the proxy resumes from its handle and offset
without a 409; alice never receives bob's rows; two shapes on one table each sync their own rows; an SSE stream
through the proxy delivers a live insert.

### 11.4 AOT

Add the package to `tests/LiveSet.AotCheck` (or a sibling) and publish with `PublishAot=true`, warnings as errors.

## 12. Sample migration

`Endpoints.MapElectricProxy` (about 60 lines) and the `electric-proxy` named client are deleted. `Program.cs` becomes:

```csharp
builder.Services.AddElectricSql(o =>
{
    o.BaseUri = electricUrl;
    o.Secret = builder.Configuration["Electric:Secret"];
    o.TypeInfoResolver = AppJson.Default;
});
...
app.MapElectricShapes("/electric/v1/shape", shapes => shapes
        .Add(AppTables.Projects)
        .Add("todos", user => AppTables.TodosFor(AppTables.UserId(user))))
   .RequireAuthorization();
```

`AppTables` and the WASM client are unchanged (`ShapePath = "electric/v1/shape"`). The AppHost drops
`ELECTRIC_INSECURE`, generates an `electric-secret` parameter and passes it to Electric (`ELECTRIC_SECRET`) and the
web app (`Electric__Secret`). The sample README's §9.3 paragraph points at the package.

## 13. Open questions

1. **Internal vs public builder.** `InternalsVisibleTo` plus an exact version pin is simple but couples releases and
   leaves YARP or custom proxies without the builder. *Recommendation:* internal for v1; make
   `ShapeRequestBuilder.AddDefinition`/`AddSecret` public (as `ShapeRequest.BuildQuery`) only if a second consumer
   appears.
2. **Mismatch default.** `Reject` breaks clients that don't echo definitions (TypeScript, hand-written fetch).
   *Recommendation:* keep `Reject`; it is the only thing that catches identity drift on WASM. Document `Ignore`.
3. **`queryable_columns`.** Electric's auth guide sets it server-side to restrict subset filters, but it is not in
   `ShapeStreamOptions`, and adding it only on the proxy would change shape identity and break resume.
   *Recommendation:* add `QueryableColumns` to `ShapeStreamOptions` in `ElectricSql` (sent by both paths) once the
   targeted Electric version supports it; then allow `Subsets` with `Columns` when `QueryableColumns` is set.
4. **Public caching for fixed shapes.** Shared shapes like `projects` could be CDN-cached if the endpoint were
   anonymous. *Recommendation:* not in v1; an authenticated endpoint must stay `private`. Revisit with a per-entry
   `CachePolicy.Public` that requires `AllowAnonymous`.
5. **Unknown name: 403 or 404.** *Recommendation:* 403, matching the sample and not distinguishing "absent" from
   "not allowed"; the allow-list is visible in the WASM assembly anyway, so 404 would add nothing but a second code
   for clients to handle.
6. **Built-in per-user concurrency cap.** *Recommendation:* no; document ASP.NET Core rate limiting with a per-user
   concurrency limiter, which composes with the app's other policies.

## 14. Implementation notes (v1)

- **Idle timeout.** The body loop re-arms `CancellationTokenSource.CancelAfter(UpstreamIdleTimeout)` before each read
  instead of wrapping the stream in `IdleTimeoutStream`; same behavior, no timer plumbing.
- **Candidates by table.** Every entry declares its table when added, so candidates are found without running any
  factory; a factory that returns another table is a 500.
- **POST subset bodies** may be up to 4 × `MaxExpressionLength` (a body holds several expressions). A non-JSON
  `Content-Type` is 415 and an oversized body 413.
- **Cache-Control.** Besides `public` → `private`, `private` is added to any upstream `Cache-Control` without
  `no-store`. `Date` is dropped with the other server-owned headers.
- **Version pin.** `ElectricSql.AspNetCore` references `ElectricSql` as a project, so the package depends on
  `ElectricSql >= x.y.z`, not `[x.y.z]`. Both ship together from this repo; an exact pin needs a pack-time nuspec
  override and is still open.
- **Tests.** §11.1 and the §5 compatibility matrix are in `tests/ElectricSql.AspNetCore.Tests` (54 tests, both TFMs),
  and the AOT check publishes and exercises the proxy. The §11.2 `WebApplicationFactory` test and the §11.3 live
  Docker test are not written; instead the sample was run against Electric with `ELECTRIC_SECRET` and checked by
  hand: Electric without the secret is 401, alice's todos sync, another user's `params[1]` or a forged `where` is 403,
  other tables are 403, anonymous is 401, and the WebAssembly page resumes the prerender and syncs live writes.

