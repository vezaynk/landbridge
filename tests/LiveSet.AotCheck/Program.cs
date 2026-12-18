using DynamicData;
using DynamicData.Binding;
using ElectricSql;
using ElectricSql.AspNetCore;
using LiveSet;
using LiveSet.Blazor;
using LiveSet.BrowserStorage;
using LiveSet.Fetch;
using LiveSet.ElectricSql;
using LiveSet.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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
    .AddTable<Draft, int>(row => row.Id, table => table.Local([new Draft(1, "draft")]))
    .AddTable<Note, int>(row => row.Id, table => table.LocalStorage("notes", AotJson.Default.Note))
    .AddTable<Memo, int>(row => row.Id, table => table.IndexedDB("memos", AotJson.Default.Memo))
    .AddTable<PullItem, int>(row => row.Id, table => table.Fetch((_, _) => Task.FromResult<IEnumerable<PullItem>>([new PullItem(1, "pulled")])))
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
// Resolving the registration builds the Electric factory and its source key. It does not open a stream.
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
var pulled = scope.ServiceProvider.GetRequiredService<ILiveTable<PullItem, int>>();
using (var pullCache = pulled.Connect().AsObservableCache())
{
    for (var i = 0; i < 50 && !((ILiveStatus)pulled).IsSynced; i++)
    {
        await Task.Delay(10);
    }

    if (!((ILiveStatus)pulled).IsSynced || pullCache.Lookup(1).Value.Text != "pulled")
    {
        throw new InvalidOperationException("Fetch table did not sync.");
    }
}

var notes = scope.ServiceProvider.GetRequiredService<ILiveTable<Note, int>>();
using var noteCache = notes.Connect().AsObservableCache();
await notes.Batch(b =>
{
    b.Insert(new Note(7, "saved"));
    b.Insert(new Note(8, "second-note"));
    b.Delete(8);
}).IsPersisted;
var memos = scope.ServiceProvider.GetRequiredService<ILiveTable<Memo, int>>();
using var memoCache = memos.Connect().AsObservableCache();
await memos.Insert(new Memo(11, "indexed")).IsPersisted;
var addDraft = scope.ServiceProvider.GetRequiredService<LiveAction<string>>();
await addDraft.ExecuteAsync("from-action");
if (draftCache.Count != 3 ||
    !storage.Items.TryGetValue("notes", out var savedNotes) ||
    !savedNotes.Contains("\"saved\"", StringComparison.Ordinal) ||
    memoCache.Count != 1 ||
    !storage.IndexedDb.TryGetValue("memos", out var savedMemos) ||
    !savedMemos.TryGetValue("11", out var savedMemo) ||
    !savedMemo.Contains("\"indexed\"", StringComparison.Ordinal))
{
    throw new InvalidOperationException("Local, action, or browser-storage batch did not persist.");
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
    throw new InvalidOperationException("Electric source key omitted the table.");
}

// BrowserVisibility (LiveSet.ElectricSql) JS interop under Native AOT.
await using (var visibility = new BrowserVisibility(storage))
{
    RuntimeVisibilityState? observedState = null;
    using var visSub = visibility.Subscribe(s => observedState = s);
    visibility.OnVisibilityChanged(true);
    if (visibility.CurrentState != RuntimeVisibilityState.Hidden || observedState != RuntimeVisibilityState.Hidden)
    {
        throw new InvalidOperationException("BrowserVisibility failed under AOT.");
    }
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

internal sealed record Note(int Id, string Text);

internal sealed record Memo(int Id, string Text);

internal sealed record PullItem(int Id, string Text);

[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Memo))]
internal sealed partial class AotJson : JsonSerializerContext;

/// <summary>A stand-in for the browser's localStorage and IndexedDB module.</summary>
internal sealed class MemoryStorage : IJSRuntime
{
    private readonly MemoryModule _module;

    public MemoryStorage() => _module = new MemoryModule(this);

    public Dictionary<string, string> Items { get; } = [];

    public Dictionary<string, Dictionary<string, string>> IndexedDb { get; } = [];

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        if (identifier == "import")
        {
            return new((TValue)(object)_module);
        }

        var key = (string)args![0]!;
        if (identifier == "localStorage.setItem")
        {
            Items[key] = (string)args[1]!;
            return default;
        }

        return new((TValue)(object?)Items.GetValueOrDefault(key)!);
    }

    private sealed class MemoryModule(MemoryStorage owner) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            switch (identifier)
            {
                case "watchStorage":
                case "idbWatch":
                    return new((TValue)(object)new NoopHandle());

                case "subscribe":
                    return new((TValue)(object)1);

                case "unsubscribe":
                    return default;

                case "idbReadAll":
                {
                    var database = (string)args![0]!;
                    var store = owner.IndexedDb.GetValueOrDefault(database);
                    return new((TValue)(object)SerializeMap(store));
                }

                case "idbRead":
                {
                    var database = (string)args![0]!;
                    var keys = (string[])args[1]!;
                    var store = owner.IndexedDb.GetValueOrDefault(database);
                    Dictionary<string, string> found = [];
                    if (store is not null)
                    {
                        foreach (var key in keys)
                        {
                            if (store.TryGetValue(key, out var value))
                            {
                                found[key] = value;
                            }
                        }
                    }

                    return new((TValue)(object)SerializeMap(found));
                }

                case "idbApply":
                {
                    var database = (string)args![0]!;
                    var putsJson = (string)args[1]!;
                    var deletes = (string[])args[2]!;
                    if (!owner.IndexedDb.TryGetValue(database, out var store))
                    {
                        store = owner.IndexedDb[database] = [];
                    }

                    foreach (var key in deletes)
                    {
                        store.Remove(key);
                    }

                    using var doc = JsonDocument.Parse(putsJson);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        store[prop.Name] = prop.Value.GetString()!;
                    }

                    return default;
                }

                default:
                    throw new NotSupportedException(identifier);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string SerializeMap(Dictionary<string, string>? map)
        {
            var buffer = new ArrayBufferWriter<byte>(64);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                if (map is not null)
                {
                    foreach (var (key, value) in map)
                    {
                        writer.WriteString(key, value);
                    }
                }

                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    private sealed class NoopHandle : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) => default;

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
