using System.Security.Claims;
using ElectricSql;
using LiveSet.Sample.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace LiveSet.Sample;

public static class Endpoints
{
    public const string ElectricProxyClient = "electric-proxy";

    private static readonly string[] Users = ["alice", "bob"];

    /// <summary>Fake sign-in: anyone can be alice or bob. Stands in for a real identity provider.</summary>
    public static void MapFakeAccount(this WebApplication app)
    {
        app.MapGet("/account/signin/{user}", async (string user, string? returnUrl, HttpContext http) =>
        {
            if (!Users.Contains(user, StringComparer.Ordinal))
            {
                return Results.BadRequest("Unknown user.");
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], CookieAuthenticationDefaults.AuthenticationScheme);
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.LocalRedirect(returnUrl is { Length: > 0 } && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal) ? returnUrl : "/");
        });

        app.MapGet("/account/signout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("/");
        });
    }

    /// <summary>
    /// The mutation API the WebAssembly side calls. Each endpoint persists one intent for the signed-in user and returns
    /// the write's txid; the user comes from the cookie, never from the request body.
    /// </summary>
    public static void MapTodoApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/todos").RequireAuthorization();

        api.MapPost("/", async (AddTodoRequest request, ClaimsPrincipal user, TodoStore store, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return Results.BadRequest("A title is required.");
            }

            try
            {
                return ToResult(await store.AddAsync(AppTables.UserId(user), request with { Title = request.Title.Trim() }, ct));
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation)
            {
                return Results.Conflict(ex.MessageText);
            }
        });

        api.MapPost("/{id:guid}/done", async (Guid id, SetDoneRequest request, ClaimsPrincipal user, TodoStore store, CancellationToken ct) =>
            ToResult(await store.SetDoneAsync(AppTables.UserId(user), id, request.Done, ct)));

        api.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, TodoStore store, CancellationToken ct) =>
            ToResult(await store.DeleteAsync(AppTables.UserId(user), id, ct)));
    }

    private static IResult ToResult(ulong? txid) =>
        txid is { } value ? Results.Ok(new MutationResult(value)) : Results.NotFound();

    /// <summary>
    /// The browser's Electric endpoint (spec §9.3). The shape is rebuilt here from the same definitions the tables use:
    /// <c>todos</c> always gets <c>owner_id = $1</c> with the signed-in user, whatever the browser sent, and no other
    /// table is reachable. Only Electric's protocol parameters (offset, handle, live, cursor, ...) pass through.
    /// </summary>
    public static void MapElectricProxy(this WebApplication app)
    {
        app.MapGet("/electric/v1/shape", async (HttpContext http, IHttpClientFactory factory) =>
        {
            var userId = AppTables.UserId(http.User);
            ShapeStreamOptions? shape = http.Request.Query["table"].ToString() switch
            {
                "todos" => AppTables.TodosFor(userId).Options,
                "projects" => AppTables.Projects.Options,
                _ => null,
            };
            if (shape is null)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var query = new List<KeyValuePair<string, string?>>();
            foreach (var name in ElectricProtocol.QueryParameters)
            {
                if (http.Request.Query.TryGetValue(name, out var value))
                {
                    query.Add(new(name, value.ToString()));
                }
            }

            query.Add(new("table", shape.Table));
            if (shape.Where is { } where)
            {
                query.Add(new("where", where));
            }

            for (var i = 0; i < (shape.WhereParams?.Count ?? 0); i++)
            {
                query.Add(new($"params[{i + 1}]", shape.WhereParams![i]));
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, QueryHelpers.AddQueryString("v1/shape", query));
            if (http.Request.Headers.IfNoneMatch is { Count: > 0 } etag)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", (IEnumerable<string?>)etag);
            }

            var client = factory.CreateClient(ElectricProxyClient);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted);
            http.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                http.Response.Headers[header.Key] = header.Value.ToArray();
            }

            // The response depends on the cookie: never let a shared cache serve it to someone else.
            if (http.Response.Headers.CacheControl.ToString() is { Length: > 0 } cacheControl)
            {
                http.Response.Headers.CacheControl = cacheControl.Replace("public", "private", StringComparison.OrdinalIgnoreCase);
            }

            http.Response.Headers.Vary = "Cookie";
            await response.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
        }).RequireAuthorization();
    }
}
