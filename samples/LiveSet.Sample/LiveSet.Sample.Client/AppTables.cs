using System.Security.Claims;
using ElectricSql;
using LiveSet.Blazor;
using LiveSet.ElectricSql;
using LiveSet.Sharing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Sample.Client;

/// <summary>
/// The table registrations, shared verbatim by the server (Blazor Server, prerendering) and the WebAssembly client
/// (spec §9.3/§9.4). Only <see cref="IElectricClient"/>'s base URL (Electric vs. the auth proxy) and the
/// <see cref="ITodoApi"/> implementation differ per host.
/// </summary>
public static class AppTables
{
    /// <summary>The per-user shape. The server's proxy enforces the same restriction for browsers (spec §9.3).</summary>
    public static ShapeDefinition<Todo> TodosFor(string userId) =>
        ShapeDefinition.ForTable("todos", "owner_id = $1", [userId], AppJson.Default.Todo);

    /// <summary>The fixed shape shared by everyone.</summary>
    public static ShapeDefinition<Project> Projects { get; } = ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project);

    /// <summary>The user id the sample uses: the fake sign-in puts it in the Name claim.</summary>
    public static string UserId(ClaimsPrincipal user) => user.Identity is { IsAuthenticated: true, Name: { } name } ? name : "";

    public static LiveSetBuilder AddAppTables(this IServiceCollection services) =>
        services.AddLiveSet()
            .AddBlazor()
            .AddElectricTable<Project, Guid>(p => p.Id, t => t
                .Shape(Projects)
                .Shared()
                .Persist(AppJson.Default.Project))
            .AddElectricTable<Todo, Guid>(t => t.Id, t => t
                .Shape(user => TodosFor(UserId(user)))
                .Persist(AppJson.Default.Todo)
                .OnInsert(async ctx =>
                {
                    var todo = ctx.Modified!;
                    var api = ctx.Services.GetRequiredService<ITodoApi>();
                    var txid = await api.AddAsync(ctx.User, new AddTodoRequest(todo.Id, todo.Title, todo.ProjectId), ctx.CancellationToken);
                    await ctx.WaitForTxAsync(txid);
                })
                .OnUpdate(async ctx =>
                {
                    // Persist the intent (the done flag), not the whole row.
                    var api = ctx.Services.GetRequiredService<ITodoApi>();
                    var txid = await api.SetDoneAsync(ctx.User, ctx.Key, ctx.Modified!.Done, ctx.CancellationToken);
                    await ctx.WaitForTxAsync(txid);
                })
                .OnDelete(async ctx =>
                {
                    var api = ctx.Services.GetRequiredService<ITodoApi>();
                    var txid = await api.DeleteAsync(ctx.User, ctx.Key, ctx.CancellationToken);
                    await ctx.WaitForTxAsync(txid);
                }));
}
