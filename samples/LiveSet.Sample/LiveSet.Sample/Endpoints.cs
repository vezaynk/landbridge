using System.Security.Claims;
using ElectricSql.AspNetCore;
using LiveSet.Sample.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Npgsql;

namespace LiveSet.Sample;

public static class Endpoints
{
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
    /// The browser's Electric endpoint (spec §9.3), from ElectricSql.AspNetCore. Only these shapes are reachable, built
    /// from the same definitions the tables use: <c>todos</c> always gets <c>owner_id = $1</c> with the signed-in user.
    /// The browser sends only Electric's protocol positions; the server adds the Electric secret.
    /// </summary>
    public static void MapElectricProxy(this WebApplication app) =>
        app.MapElectricShapes("/electric/v1/shape", shapes => shapes
                .Add(AppTables.Projects)
                .Add("todos", user => AppTables.TodosFor(AppTables.UserId(user))))
            .RequireAuthorization();
}
