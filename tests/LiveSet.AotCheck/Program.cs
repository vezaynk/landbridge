using DynamicData;
using DynamicData.Binding;
using ElectricSql;
using ElectricSql.AspNetCore;
using LiveSet;
using LiveSet.Blazor;
using LiveSet.ElectricSql;
using LiveSet.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

// Spec §12.6: one Native AOT publish that actually uses LiveSet, the Electric connector, and LiveSet.Blazor.
var items = new InMemoryLiveSource<Item, int>(row => row.Id);
var projects = new InMemoryLiveSource<Project, int>(row => row.Id);
var services = new ServiceCollection();
services.AddElectricSql(options => options.BaseUri = new Uri("http://127.0.0.1:9"));
services.AddLiveSet()
    .AddBlazor()
    .AddTable<Item, int>(row => row.Id, table => table
        .InMemory(items)
        .OnUpdate(async context => await context.WaitForTxAsync(42L)))
    .AddTable<Project, int>(row => row.Id, table => table.InMemory(projects))
    .AddElectricTable<ShapeProbe, int>(row => row.Id, table => table.Shape(new ShapeDefinition<ShapeProbe>("shape_probe")));

await using var provider = services.BuildServiceProvider();
using var scope = provider.CreateScope();
var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Item, int>>();
var projectTable = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
// Resolving the registration builds the Electric factory and its pool key. It does not open a stream.
_ = scope.ServiceProvider.GetRequiredService<ILiveTable<ShapeProbe, int>>();

// LiveSet.Blazor resolves under AOT. Prerender seeding (LiveSeedState.Persist) is deliberately not called: it is marked
// [RequiresDynamicCode] because PersistentComponentState only offers reflection-based JSON (spec §8.3, §12.6).
_ = scope.ServiceProvider.GetRequiredService<LiveSeedState>();

projects.Default.Reset([new Project(1, "One")]);
items.Default.Reset([new Item(1, "alpha", 1), new Item(2, "beta", 1), new Item(3, "hidden", 2)]);
var search = new ReactiveVar<string>("a");
var shown = new List<(int Id, string Title, string? Name)>();
using var subscription = projectTable.Connect()
    .RightJoinMany(
        todos.Connect().Filter(search, (row, query) => row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)),
        row => row.ProjectId,
        (_, project, group) => (Name: project.HasValue ? project.Value.Name : null, Group: group))
    .TransformMany(
        group => group.Group.Items.Select(row => (row.Id, row.Title, group.Name)),
        row => row.Id)
    .SortAndBind(
        shown,
        SortExpressionComparer<(int Id, string Title, string? Name)>.Ascending(row => row.Title).ThenByAscending(row => row.Id))
    .Subscribe();

var ordered = shown.OrderBy(row => row.Id).ToArray();
if (ordered is not [(1, "alpha", "One"), (2, "beta", "One")])
{
    throw new InvalidOperationException($"Join/filter produced [{string.Join(", ", ordered)}].");
}

var transaction = todos.Update(1, row => row with { Title = "ALPHA" });
if (transaction.State != LiveTransactionState.Persisting)
{
    throw new InvalidOperationException($"Expected a persisting transaction, got {transaction.State}.");
}

items.Default.Upsert([new Item(1, "ALPHA", 1)], 42L);
await transaction.IsPersisted;
if (transaction.State != LiveTransactionState.Completed || todos.PendingCount != 0)
{
    throw new InvalidOperationException("Handoff did not complete.");
}

var key = ElectricSourceKey.For<ShapeProbe, int>(new ShapeDefinition<ShapeProbe>("shape_probe"));
if (!key.Key.Contains("shape_probe", StringComparison.Ordinal))
{
    throw new InvalidOperationException("Electric pool key omitted the table.");
}

// ElectricSql.AspNetCore: map the proxy and send it two real requests (no Electric is running at 127.0.0.1:9).
var web = WebApplication.CreateSlimBuilder();
web.WebHost.UseUrls("http://127.0.0.1:0");
web.Services.AddElectricSql(options => options.BaseUri = new Uri("http://127.0.0.1:9"));
web.Services.AddElectricShapeProxy();
await using var proxyApp = web.Build();
proxyApp.MapElectricShapes("/electric/v1/shape", shapes => shapes
    .Add(new ShapeDefinition<ShapeProbe>("shape_probe"))
    .Add("per_user", "shape_probe", user => ShapeDefinition.ForTable<ShapeProbe>("shape_probe", "owner = $1", [user.Identity?.Name ?? ""])));
await proxyApp.StartAsync();
var address = proxyApp.Urls.First();
using (var http = new HttpClient())
{
    var unknown = await http.GetAsync($"{address}/electric/v1/shape?table=secrets&offset=-1");
    var unreachable = await http.GetAsync($"{address}/electric/v1/shape?table=shape_probe&log=full&offset=-1");
    if ((int)unknown.StatusCode != 403 || (int)unreachable.StatusCode != 502)
    {
        throw new InvalidOperationException($"Proxy answered {(int)unknown.StatusCode}/{(int)unreachable.StatusCode}, expected 403/502.");
    }
}

await proxyApp.StopAsync();

Console.WriteLine("LiveSet AOT check ok");

internal sealed record Item(int Id, string Title, int ProjectId);

internal sealed record Project(int Id, string Name);

internal sealed record ShapeProbe(int Id, string Title);
