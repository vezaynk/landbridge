using DynamicData;
using DynamicData.Binding;
using ElectricSql;
using ElectricSql.AspNetCore;
using LiveSet;
using LiveSet.Blazor;
using LiveSet.BrowserStorage;
using LiveSet.Fetch;
using LiveSet.ElectricSql;
using LiveSet.Postgrest;
using LiveSet.Supabase;
using LiveSet.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

// Spec §12.6: one Native AOT publish that actually uses LiveSet, the Electric connector, and LiveSet.Blazor.
var items = new InMemoryLiveSource<Item, int>(row => row.Id);
var projects = new InMemoryLiveSource<Project, int>(row => row.Id);
var services = new ServiceCollection();
services.AddScoped(_ => new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance));
services.AddScoped(sp => sp.GetRequiredService<ComponentStatePersistenceManager>().State);
services.AddElectricSql(options => options.BaseUri = new Uri("http://127.0.0.1:9"));
services.AddHttpClient(SupabaseLiveSetExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(static () => new AotPostgrest());
services.AddHttpClient(PostgrestLiveSetExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(static () => new AotPostgrest());
services.AddLiveSet()
    .AddBlazor()
    .AddPostgrest(o => o.Url = new Uri("http://127.0.0.1:9"))
    .AddTable<SupabaseItem, Guid>("postgrest", row => row.Id, table => table
        .Postgrest("items", AotJson.Default.SupabaseItem, o => o.ReadOnlyColumns(row => row.Version))
        .OnDemand())
    .AddSupabase(o =>
    {
        // No server: the rows are read without a live subscription.
        o.Url = new Uri("http://127.0.0.1:9");
        o.ApiKey = "sb_publishable_aot";
        o.ConnectWebSocket = static (_, _) => throw new InvalidOperationException("offline");
        o.RealtimeGracePeriod = TimeSpan.FromMilliseconds(1);
    })
    .AddTable<SupabaseItem, Guid>(row => row.Id, table => table
        .Supabase("items", AotJson.Default.SupabaseItem, o => o.ReadOnlyColumns(row => row.Version))
        .OnDemand())
    .AddTable<SupabaseItem, (Guid Id, int Rank)>("pair", row => (row.Id, row.Rank), table => table
        .Postgrest("items", AotJson.Default.SupabaseItem, o => o.ReadOnlyColumns(row => row.Version))
        .OnDemand())
    .AddTable<Item, int>(row => row.Id, table => table
        .InMemory(items)
        .AddIndex(row => row.ProjectId)
        .AddIndex(row => row.Id, LiveIndexer.Ordered)
        .AddIndex(row => row.Title, LiveIndexer.Hash(StringComparer.OrdinalIgnoreCase))
        .AddIndex(row => row.Title, LiveIndexer.Prefix)
        .AddIndex(row => row.Title, LiveIndexer.Trigram)
        .AddIndex(row => row.Tags, LiveIndexer.Elements<string>())
        .PrerenderSeed(AotJson.Default.Item)
        .OnUpdate(async context => await context.WaitForTxAsync(42L)))
    .AddTable<Project, int>(row => row.Id, table => table
        .InMemory(projects)
        .PrerenderSeed(AotJson.Default.Project))
    .AddTable<Draft, int>(row => row.Id, table => table.Local([new Draft(1, "draft")]))
    .AddTable<Draft, int>("secondaryDrafts", row => row.Id, table => table.Local([new Draft(2, "keyed-draft")]))
    .AddTable<Note, int>(row => row.Id, table => table.LocalStorage("notes", AotJson.Default.Note))
    .AddTable<Memo, int>(row => row.Id, table => table.IndexedDB("memos", AotJson.Default.Memo))
    .AddTable<PullItem, int>(row => row.Id, table => table
        .Fetch((_, _) => Task.FromResult<IEnumerable<PullItem>>([new PullItem(1, "pulled")]), o => o.RefreshAfterMutations = false)
        .OnInsert(ctx =>
        {
            ctx.WriteUpsert(ctx.Modified! with { Text = ctx.Modified.Text.ToUpperInvariant() });
            return Task.CompletedTask;
        }))
    .AddTable<SubsetPullItem, int>(row => row.Id, table => table
        .OnDemand()
        .JsonContract(AotJson.Default.SubsetPullItem)
        .Fetch((req, _) =>
        {
            SubsetPullItem[] seed = [new(1, "one", 10), new(2, "two", 10), new(3, "three", 20)];
            IEnumerable<SubsetPullItem> res = seed;
            if (req.Subset?.Where is LiveWhereAnd andNode)
            {
                foreach (var c in andNode.Clauses)
                {
                    if (c is LiveWhereComparison { Column: "group_id", Value: int gid })
                    {
                        res = res.Where(r => r.GroupId == gid);
                    }
                }
            }
            else if (req.Subset?.Where is LiveWhereComparison { Column: "group_id", Value: int gid })
            {
                res = res.Where(r => r.GroupId == gid);
            }
            else if (req.Subset?.Where is LiveWhereIn { Column: "id", Values: var inValues })
            {
                var idSet = inValues.OfType<int>().ToHashSet();
                res = res.Where(r => idSet.Contains(r.Id));
            }

            return Task.FromResult(res);
        })
        .Public())
    .AddTable<ShapeProbe, int>(row => row.Id, table => table.Electric(new ShapeDefinition<ShapeProbe>("shape_probe")))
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

projects.Default.Reset([new Project(1, "One")]);
items.Default.Reset([new Item(1, "alpha", 1, ["core"]), new Item(2, "beta", 1, ["ui"]), new Item(3, "hidden", 2, ["bg"])]);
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
if ((await todos.Where(row => row.Id >= 1).OrderByDescending(row => row.Id).ToListAsync()) is not [var newest, ..] list || newest.Id != list.Max(row => row.Id))
{
    throw new InvalidOperationException("ToListAsync returned the wrong rows.");
}

using var indexed = todos.Where(byProject.Is(projectPick)).AsObservableCache();
using var autoIndexed = todos.Where(row => row.ProjectId == projectPick.Value).AsObservableCache();
using var rangeIndexed = todos.Where(row => row.Id >= 2).OrderByDescending(row => row.Id).Take(1).AsObservableCache();
using var tagIndexed = todos.Where(row => row.Tags != null && row.Tags.Contains("core")).AsObservableCache();
using var trigramIndexed = todos.Where(row => row.Title.Contains("hid", StringComparison.OrdinalIgnoreCase)).AsObservableCache();
projectPick.Value = 2;
if (indexed.Count != 1
    || indexed.Items.Single().Id != 3
    || autoIndexed.Count != 1
    || autoIndexed.Items.Single().Id != 3
    || rangeIndexed.Items.Single().Id != 3
    || tagIndexed.Items.Single().Id != 1
    || trigramIndexed.Items.Single().Id != 3)
{
    throw new InvalidOperationException("Index lookup failed under AOT.");
}

using var binder = new LiveBinder(action => { action(); return Task.CompletedTask; }, () => { });
var boundVar = binder.ReactiveVar("a");
var boundTop = binder.LiveQuery(
    (todos, boundVar),
    static x => x.todos.Where(x.boundVar, (row, q) => row.Title.Contains(q, StringComparison.OrdinalIgnoreCase)),
    order: LiveOrder.By((Item i) => i.Id),
    limit: 1);
var boundRow = binder.LiveRow(todos, 1);
var filteredInMem = todos.Filter(static row => row.ProjectId == 1);
using var filteredCache = filteredInMem.AsObservableCache();
if (boundTop.Count != 1 || !boundRow.HasValue || boundRow.Value?.Title != "alpha" || filteredCache.Count != 2)
{
    throw new InvalidOperationException("LiveBinder DX hooks or Filter failed under AOT.");
}

// Query-driven OnDemand subset pushdown, array Contains, OrderByDescending, Limit, and ElectricSubsetTranslator under Native AOT.
var subsetPulled = scope.ServiceProvider.GetRequiredService<ILiveTable<SubsetPullItem, int>>();
using var groupPick = new ReactiveVar<int>(10);
int[] candidateIds = [1, 2, 3];
var subsetQuery = subsetPulled
    .Where(r => r.GroupId == groupPick.Value && candidateIds.Contains(r.Id) && !string.IsNullOrEmpty(r.Text))
    .OrderByDescending(r => r.Id)
    .Take(1);
var subsetStatus = subsetQuery.Sources[0];
using (var subsetCache = subsetQuery.AsObservableCache())
{
    for (var i = 0; i < 50 && !subsetStatus.IsSynced; i++)
    {
        await Task.Delay(10);
    }

    if (!subsetStatus.IsSynced || subsetCache.Count != 1 || subsetCache.Items.Single().Id != 2)
    {
        throw new InvalidOperationException("OnDemand subset query failed under Native AOT.");
    }

    groupPick.Value = 20;
    for (var i = 0; i < 50 && (subsetCache.Count != 1 || subsetCache.Items.Single().Id != 3); i++)
    {
        await Task.Delay(10);
    }

    if (subsetCache.Items.Single().Id != 3)
    {
        throw new InvalidOperationException("Reactive subset switch failed under Native AOT.");
    }
}

var (aotEmpty, aotElectricParams) = ElectricSubsetTranslator.Translate(subsetQuery.TranslateCurrentSubset());
if (aotEmpty || aotElectricParams.WhereExpr is null || aotElectricParams.Limit != 1)
{
    throw new InvalidOperationException("ElectricSubsetTranslator failed under Native AOT.");
}

// A query's input: the expression reads a plain value, an array and a ReactiveVar from the tuple.
var inputGroup = 10;
using var inputText = new ReactiveVar<string>("");
LiveQuery<SubsetPullItem> FromInput() => binder.LiveQuery(
    (subsetPulled, inputGroup, candidateIds, inputText),
    static x => x.subsetPulled.Where(r => r.GroupId == x.inputGroup && x.candidateIds.Contains(r.Id) && r.Text.Contains(x.inputText.Value)));
var beforeSwitch = FromInput();
await beforeSwitch.WaitForLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));
var sameInput = ReferenceEquals(beforeSwitch, FromInput());
var groupsBefore = beforeSwitch.Count > 0 && beforeSwitch.All(r => r.GroupId == 10);
inputGroup = 20;
await FromInput().WaitForLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));
var groupsAfter = FromInput().Count > 0 && FromInput().All(r => r.GroupId == 20);
inputText.Value = "no such text";
for (var i = 0; i < 50 && FromInput().Count != 0; i++)
{
    await Task.Delay(10); // The old rows stay until the new ones have loaded.
}

if (!sameInput || !groupsBefore || !groupsAfter || FromInput().Count != 0)
{
    throw new InvalidOperationException($"Query input failed under Native AOT: same={sameInput}, before={groupsBefore}, after={groupsAfter}, left={FromInput().Count}.");
}

// Keyed table + direct table.Query(LiveSubset, filter) under Native AOT.
var keyedDrafts = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Draft, int>>("secondaryDrafts");
var directDraftSubset = new LiveSubset(
    where: LiveWhereNode.Compare("Id", LiveComparisonOperator.Equal, 2, columnCanBeNull: false));
using (var keyedCache = keyedDrafts.Query(
    directDraftSubset,
    filter: static d => d.Text.StartsWith("keyed", StringComparison.Ordinal)).AsObservableCache())
{
    if (keyedCache.Count != 1 || keyedCache.Items.Single().Id != 2)
    {
        throw new InvalidOperationException("Keyed table or direct LiveSubset query failed under Native AOT.");
    }
}

var tieBreakSubset = subsetPulled.OrderBy(r => r.GroupId).Take(1).TranslateCurrentSubset();
if (tieBreakSubset.OrderBy.Count != 2 || tieBreakSubset.OrderBy[1].Column != "id" || tieBreakSubset.Limit != 1)
{
    throw new InvalidOperationException("Primary-key tie-break discovery failed under Native AOT.");
}

// OnDemand join FK IN (...) pushdown + manual BeginDraft under Native AOT.
var aotJoined = todos
    .Where(r => r.ProjectId == 1)
    .LeftJoin(subsetPulled, r => r.Id, (item, parent) => (item.Id, ParentText: parent?.Text));
using (var aotJoinCache = aotJoined.AsObservableCache())
{
    for (var i = 0; i < 50 && !aotJoined.Sources.All(static s => s.IsSynced); i++)
    {
        await Task.Delay(10);
    }

    if (aotJoinCache.Lookup(1).Value.ParentText != "one" || aotJoinCache.Lookup(2).Value.ParentText != "two")
    {
        throw new InvalidOperationException("OnDemand join FK IN pushdown failed under Native AOT.");
    }
}

var aotGroups = await todos
    .GroupBy(static r => r.ProjectId, static g => g.Select(g.Count(), g.Max(static r => r.Id), static (project, count, last) => (project, count, last)))
    .ToListAsync();
if (aotGroups.Count < 2 || aotGroups.Sum(static g => g.count) != (await todos.ToListAsync()).Count)
{
    throw new InvalidOperationException("GroupBy failed under Native AOT.");
}

var aotTxRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
using (var manualDraft = aotTxRunner.BeginDraft())
{
    var localDrafts = scope.ServiceProvider.GetRequiredService<ILiveTable<Draft, int>>();
    manualDraft.Mutate(tx => tx.Insert(localDrafts, new Draft(500, "manual-step-1")));
    manualDraft.Mutate(tx => tx.Delete(localDrafts, 500));
    await manualDraft.CommitAsync();
}

// Local and browser-storage tables (scoped sources, JSON through source-generated contracts).
var drafts = scope.ServiceProvider.GetRequiredService<ILiveTable<Draft, int>>();
using var draftCache = drafts.Connect().AsObservableCache();
await drafts.Insert(new Draft(2, "second"));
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

    await pulled.Insert(new PullItem(2, "direct"));
    pulled.WriteBatch(b =>
    {
        b.Upsert(new PullItem(3, "batched"));
        b.Delete(1);
    });
    if (pullCache.Lookup(1).HasValue || pullCache.Lookup(2).Value.Text != "DIRECT" || pullCache.Lookup(3).Value.Text != "batched")
    {
        throw new InvalidOperationException("Fetch direct writes failed under Native AOT.");
    }
}

foreach (var supabaseItems in new[]
{
    scope.ServiceProvider.GetRequiredService<ILiveTable<SupabaseItem, Guid>>(),
    scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<SupabaseItem, Guid>>("postgrest"),
})
{
    using var supabaseCache = supabaseItems.Where(row => row.Text != null && row.Rank >= 1).OrderBy(row => row.Rank).AsObservableCache();
    for (var i = 0; i < 500 && supabaseCache.Count == 0; i++)
    {
        await Task.Delay(10);
    }

    await supabaseItems.Update(SupabaseItem.First, row => row with { Text = "changed" });
    if (supabaseCache.Lookup(SupabaseItem.First).Value is not { Text: "changed", Rank: 1, Version: 2 })
    {
        throw new InvalidOperationException("A PostgREST table failed under Native AOT.");
    }
}

// A key of two columns.
var pairs = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<SupabaseItem, (Guid Id, int Rank)>>("pair");
using (var pairCache = pairs.Where(row => row.Rank == 1).AsObservableCache())
{
    for (var i = 0; i < 500 && pairCache.Count == 0; i++)
    {
        await Task.Delay(10);
    }

    await pairs.Update((SupabaseItem.First, 1), row => row with { Text = "changed" });
    if (pairCache.Lookup((SupabaseItem.First, 1)).Value is not { Text: "changed", Version: 2 })
    {
        throw new InvalidOperationException("A key of two columns failed under Native AOT.");
    }
}

var notes = scope.ServiceProvider.GetRequiredService<ILiveTable<Note, int>>();
using var noteCache = notes.Connect().AsObservableCache();
await notes.Batch(b =>
{
    b.Insert(new Note(7, "saved"));
    b.Insert(new Note(8, "second-note"));
    b.Delete(8);
}).AsTask();
var memos = scope.ServiceProvider.GetRequiredService<ILiveTable<Memo, int>>();
using var memoCache = memos.Connect().AsObservableCache();
await memos.Insert(new Memo(11, "indexed"));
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
await transaction;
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

// Prerender seeding under Native AOT (JsonSerializer.IsReflectionEnabledByDefault == false):
// exercises both LiveComponentBase.PrerenderSeed and LiveSeedState.Persist/Release end to end.
if (JsonSerializer.IsReflectionEnabledByDefault)
{
    throw new InvalidOperationException("Expected reflection-based JSON serialization to be disabled under PublishAot.");
}

var prerenderComponent = new AotSeededComponent(scope.ServiceProvider, todos);
prerenderComponent.Initialize();
if (!prerenderComponent.Enabled)
{
    throw new InvalidOperationException("PrerenderSeed returned false under Native AOT.");
}

var seedState = scope.ServiceProvider.GetRequiredService<LiveSeedState>();
var rawProbe = new AotRawSeedProbe();
if (!seedState.Persist(rawProbe, projectTable))
{
    throw new InvalidOperationException("LiveSeedState.Persist returned false under Native AOT.");
}

// Capture the table's seed through the same PersistentComponentState byte path used during OnPersisting, then restore
// it into a cold client scope via ComponentStatePersistenceManager.RestoreStateAsync + PrerenderSeed.
var serverSeed = ((ILiveTableSeeding<Item>)todos).CreateSeed()
    ?? throw new InvalidOperationException("Synced table did not produce a LiveSeed under Native AOT.");
var serverState = scope.ServiceProvider.GetRequiredService<PersistentComponentState>();
var persistedBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
AotPcsAccessors.GetCurrentState(serverState) = persistedBytes;
AotPcsAccessors.SetPersistingState(serverState, true);
try
{
    var envelopeBuffer = new ArrayBufferWriter<byte>(256);
    using (var writer = new Utf8JsonWriter(envelopeBuffer))
    {
        writer.WriteStartObject();
        writer.WriteNumber("v", 1);
        writer.WriteString("source", serverSeed.SourceKey);
        writer.WriteNull("token");
        writer.WriteStartArray("rows");
        foreach (var seedRow in serverSeed.Rows)
        {
            writer.WriteStartObject();
            writer.WriteString("id", seedRow.SourceRowKey);
            writer.WritePropertyName("row");
            JsonSerializer.Serialize(writer, seedRow.Row, AotJson.Default.Item);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    var stringBuffer = new ArrayBufferWriter<byte>(envelopeBuffer.WrittenCount + 16);
    using (var stringWriter = new Utf8JsonWriter(stringBuffer))
    {
        stringWriter.WriteStringValue(envelopeBuffer.WrittenSpan);
    }

    AotPcsAccessors.PersistAsBytes(serverState, LiveSeedState.DefaultKey<Item, int>(), stringBuffer.WrittenSpan.ToArray());
}
finally
{
    AotPcsAccessors.SetPersistingState(serverState, false);
}

seedState.Release(rawProbe);
prerenderComponent.Dispose();

var persistedStore = new MemoryPersistentStateStore { Data = persistedBytes };
var coldItems = new InMemoryLiveSource<Item, int>(row => row.Id);
var clientServices = new ServiceCollection();
clientServices.AddScoped(_ => new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance));
clientServices.AddScoped(sp => sp.GetRequiredService<ComponentStatePersistenceManager>().State);
clientServices.AddLiveSet()
    .AddBlazor()
    .AddTable<Item, int>(row => row.Id, table => table.InMemory(coldItems).PrerenderSeed(AotJson.Default.Item));
await using (var clientProvider = clientServices.BuildServiceProvider())
{
    using var clientScope = clientProvider.CreateScope();
    var clientManager = clientScope.ServiceProvider.GetRequiredService<ComponentStatePersistenceManager>();
    await clientManager.RestoreStateAsync(persistedStore);

    var clientTodos = clientScope.ServiceProvider.GetRequiredService<ILiveTable<Item, int>>();
    using var clientComponent = new AotSeededComponent(clientScope.ServiceProvider, clientTodos);
    clientComponent.Initialize();
    using var seededCache = clientTodos.Connect().AsObservableCache();
    var restoredTitles = coldItems.Creates is [(_, { } restoredSeed)]
        ? restoredSeed.Rows.Select(r => r.Row).OrderBy(i => i.Id).Select(i => i.Title).ToArray()
        : [];
    if (!clientComponent.Enabled
        || ((ILiveStatus)clientTodos).IsSynced
        || restoredTitles is not ["ALPHA", "beta", "hidden"])
    {
        throw new InvalidOperationException($"Restored seed mismatch under Native AOT: [{string.Join(", ", restoredTitles)}].");
    }
}

Console.WriteLine("LiveSet AOT check ok");

internal sealed record Item(int Id, string Title, int ProjectId, string[]? Tags = null);

internal sealed record Project(int Id, string Name);

internal sealed record ShapeProbe(int Id, string Title);

internal sealed record Draft(int Id, string Text);

internal sealed record Note(int Id, string Text);

internal sealed record Memo(int Id, string Text);

internal sealed record PullItem(int Id, string Text);

internal sealed record SupabaseItem([property: JsonPropertyName("id")] Guid Id, [property: JsonPropertyName("text")] string? Text, [property: JsonPropertyName("rank")] int Rank, [property: JsonPropertyName("version")] int Version)
{
    public static readonly Guid First = new("00000000-0000-0000-0000-000000000001");
}

internal sealed class AotPostgrest : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isWrite = request.Method == HttpMethod.Patch;
        if (isWrite && await request.Content!.ReadAsStringAsync(cancellationToken) != "{\"text\":\"changed\"}")
        {
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
        }

        var row = $"[{{\"id\":\"{SupabaseItem.First}\",\"text\":\"{(isWrite ? "changed" : "one")}\",\"rank\":1,\"version\":{(isWrite ? 2 : 1)}}}]";
        var response = new HttpResponseMessage { Content = new StringContent(row) };
        response.Content.Headers.TryAddWithoutValidation("Content-Range", "0-0/1");
        return response;
    }
}

internal sealed record SubsetPullItem(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("group_id")] int GroupId);

[JsonSerializable(typeof(Item))]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Memo))]
[JsonSerializable(typeof(SubsetPullItem))]
[JsonSerializable(typeof(SupabaseItem))]
internal sealed partial class AotJson : JsonSerializerContext;

internal sealed class AotSeededComponent : LiveComponentBase
{
    private readonly ILiveTable<Item, int> _todos;

    public AotSeededComponent(IServiceProvider services, ILiveTable<Item, int> todos)
    {
        AotPcsAccessors.SetComponentServices(this, services);
        _todos = todos;
    }

    public bool Enabled { get; private set; }

    public void Initialize() => OnInitialized();

    protected override void OnInitialized() => Enabled = PrerenderSeed(_todos);
}

internal sealed class AotRawSeedProbe : IComponent
{
    public void Attach(RenderHandle renderHandle) { }

    public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
}

internal sealed class MemoryPersistentStateStore : IPersistentComponentStateStore
{
    public IDictionary<string, byte[]> Data { get; init; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);

    public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() => Task.FromResult(Data);

    public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> state)
    {
        foreach (var (k, v) in state)
        {
            Data[k] = v;
        }

        return Task.CompletedTask;
    }
}

internal static class AotPcsAccessors
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Services")]
    public static extern void SetComponentServices(LiveComponentBase component, IServiceProvider services);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_currentState")]
    public static extern ref IDictionary<string, byte[]>? GetCurrentState(PersistentComponentState state);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_PersistingState")]
    public static extern void SetPersistingState(PersistentComponentState state, bool persisting);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PersistAsBytes")]
    public static extern void PersistAsBytes(PersistentComponentState state, string key, byte[] value);
}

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
                    return new((TValue)(object)new LocalHandle(owner, (string)args![0]!));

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

    /// <summary>What <c>watchStorage</c> returns. With one tab, every write follows its last read.</summary>
    private sealed class LocalHandle(MemoryStorage owner, string key) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "read")
            {
                return new((TValue)(object?)owner.Items.GetValueOrDefault(key)!);
            }

            if (identifier == "write")
            {
                owner.Items[key] = (string)args![1]!;
            }

            return default;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoopHandle : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) => default;

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
