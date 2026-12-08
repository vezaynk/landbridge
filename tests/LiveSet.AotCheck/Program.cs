using DynamicData;
using DynamicData.Binding;
using ElectricSql;
using ElectricSql.AspNetCore;
using LiveSet;
using LiveSet.Blazor;
using LiveSet.BrowserStorage;
using LiveSet.ElectricSql;
using LiveSet.Sharing;
using LiveSet.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

// Spec §12.6: one Native AOT publish that actually uses LiveSet, the Electric connector, and LiveSet.Blazor.
var items = new InMemoryLiveSource<Item, int>(row => row.Id);
var projects = new InMemoryLiveSource<Project, int>(row => row.Id);
var remoteAnnouncements = new List<Draft> { new(1, "welcome") };
var services = new ServiceCollection();
services.AddElectricSql(options => options.BaseUri = new Uri("http://127.0.0.1:9"));
services.AddLiveSet()
    .AddBlazor()
    .AddTable<Item, int>(row => row.Id, table => table
        .InMemory(items)
        .OnUpdate(async context => await context.WaitForTxAsync(42L)))
    .AddTable<Project, int>(row => row.Id, table => table.InMemory(projects).Shared())
    .AddTable<Draft, int>(row => row.Id, table => table.Local([new Draft(1, "draft")]))
    .AddTable<Announcement, int>(row => row.Id, table => table
        .Fetch((_, _) => Task.FromResult<IEnumerable<Announcement>>(remoteAnnouncements.Select(d => new Announcement(d.Id, d.Text)).ToArray()))
        .OnInsert(async ctx =>
        {
            remoteAnnouncements.Add(new Draft(ctx.Key, ctx.Modified!.Text));
            await ctx.RefetchAsync();
        }))
    .AddTable<Note, int>(row => row.Id, table => table.LocalStorage("notes", AotJson.Default.Note))
    .AddTable<Memo, int>(row => row.Id, table => table.IndexedDB("memos", AotJson.Default.Memo))
    .AddElectricTable<ShapeProbe, int>(row => row.Id, table => table.Shape(new ShapeDefinition<ShapeProbe>("shape_probe")))
    .AddAction<string>((label, tx) =>
    {
        var draftTable = tx.Table<Draft, int>();
        tx.Insert(draftTable, new Draft(99, label));
    });

var storage = new MemoryStorage();
services.AddSingleton<IJSRuntime>(storage);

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
using var subscription = todos
    .Where(search, (row, query) => row.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
    .LeftJoin(projectTable, row => row.ProjectId, (row, project) => (row.Id, row.Title, project?.Name))
    .SortAndBind(
        shown,
        SortExpressionComparer<(int Id, string Title, string? Name)>.Ascending(row => row.Title).ThenByAscending(row => row.Id))
    .Subscribe();

var ordered = shown.Order(LiveOrder.By(((int Id, string Title, string? Name) row) => row.Id)).ToArray();
if (ordered is not [(1, "alpha", "One"), (2, "beta", "One")])
{
    throw new InvalidOperationException($"Join/filter produced [{string.Join(", ", ordered)}].");
}

var byProject = new LiveIndex<Item, int>(row => row.ProjectId);
using var projectPick = new ReactiveVar<int>(1);
using var indexed = todos.Where(byProject.Is(projectPick)).AsObservableCache();
projectPick.Value = 2;
if (indexed.Count != 1 || indexed.Items.Single().Id != 3)
{
    throw new InvalidOperationException("Index lookup failed under AOT.");
}

// Shared table: singleton read access sees the same pooled rows as the scope's table.
var sharedProjects = provider.GetRequiredService<ILiveCollection<Project, int>>();
using var sharedProjectCache = sharedProjects.Connect().AsObservableCache();
if (sharedProjectCache.Count != 1 || !sharedProjects.Lookup(1).HasValue)
{
    throw new InvalidOperationException("Shared collection access failed under AOT.");
}

using var binder = new LiveBinder(action => { action(); return Task.CompletedTask; }, () => { });
var boundVar = binder.UseReactiveVar("a");
var boundTop = binder.UseLiveQuery(
    () => todos.Where(boundVar, (row, q) => row.Title.Contains(q, StringComparison.OrdinalIgnoreCase)),
    order: LiveOrder.By((Item i) => i.Id),
    limit: 1);
var boundRow = binder.UseLiveRow(todos, 1);
if (boundTop.Count != 1 || !boundRow.HasValue || boundRow.Value?.Title != "alpha")
{
    throw new InvalidOperationException("LiveBinder DX hooks failed under AOT.");
}

// Local and browser-storage tables (scoped sources, JSON through source-generated contracts).
var drafts = scope.ServiceProvider.GetRequiredService<ILiveTable<Draft, int>>();
using var draftCache = drafts.Connect().AsObservableCache();
await drafts.Insert(new Draft(2, "second")).IsPersisted;
var notes = scope.ServiceProvider.GetRequiredService<ILiveTable<Note, int>>();
using var noteCache = notes.Connect().AsObservableCache();
await notes.Batch(b =>
{
    b.Insert(new Note(7, "saved"));
    b.Insert(new Note(8, "second-note"));
    b.Delete(8);
}).IsPersisted;
var addDraft = scope.ServiceProvider.GetRequiredService<LiveAction<string>>();
await addDraft.ExecuteAsync("from-action");
var announcements = scope.ServiceProvider.GetRequiredService<ILiveTable<Announcement, int>>();
using var announcementCache = announcements.Connect().AsObservableCache();
await announcements.RefreshAsync();
await announcements.Insert(new Announcement(2, "shipped")).IsPersisted;
if (announcementCache.Count != 2 || draftCache.Count != 3 || !storage.Items.TryGetValue("notes", out var savedNotes) || !savedNotes.Contains("\"saved\"", StringComparison.Ordinal))
{
    throw new InvalidOperationException("Fetch, local, action, or browser-storage batch did not persist.");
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

internal sealed record Draft(int Id, string Text);

internal sealed record Announcement(int Id, string Text);

internal sealed record Note(int Id, string Text);

internal sealed record Memo(int Id, string Text);

[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Memo))]
internal sealed partial class AotJson : JsonSerializerContext;

/// <summary>A stand-in for the browser's localStorage.</summary>
internal sealed class MemoryStorage : IJSRuntime
{
    public Dictionary<string, string> Items { get; } = [];

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        var key = (string)args![0]!;
        if (identifier == "localStorage.setItem")
        {
            Items[key] = (string)args[1]!;
            return default;
        }

        return new((TValue)(object?)Items.GetValueOrDefault(key)!);
    }
}
