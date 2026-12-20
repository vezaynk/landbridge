using System.Reactive.Subjects;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LiveSet.Tests;

public sealed class DynamicSubsetAndKeyedTableTests
{
    public enum EntityLifecycle
    {
        Draft = 0,
        Active = 1,
        Closed = 2,
    }

    public sealed record DynamicEntity(
        string Id,
        string TypeName,
        EntityLifecycle Lifecycle,
        IReadOnlyDictionary<string, object?> Fields);

    [Fact]
    public async Task KeyedTables_ShareSameRowContract_IsolateRemoteAndLocalSources()
    {
        var catalogSource = new InMemoryLiveSource<DynamicEntity, string>(e => e.Id);
        var operationalSource = new InMemoryLiveSource<DynamicEntity, string>(e => e.Id);

        catalogSource.Default.Reset([
            new DynamicEntity("cat:1", "UiApp", EntityLifecycle.Active, new Dictionary<string, object?> { ["name"] = "Studio" }),
        ]);
        operationalSource.Default.Reset([
            new DynamicEntity("op:1", "WorkItem", EntityLifecycle.Active, new Dictionary<string, object?> { ["title"] = "Ship v1" }),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<DynamicEntity, string>("catalog", e => e.Id, t => t.InMemory(catalogSource))
            .AddTable<DynamicEntity, string>("operational", e => e.Id, t => t.InMemory(operationalSource))
            .AddTable<DynamicEntity, string>("draftA", e => e.Id, t => t.Local([
                new DynamicEntity("draft:a1", "Draft", EntityLifecycle.Draft, new Dictionary<string, object?>()),
            ]))
            .AddTable<DynamicEntity, string>("draftB", e => e.Id, t => t.Local([
                new DynamicEntity("draft:b1", "Draft", EntityLifecycle.Draft, new Dictionary<string, object?>()),
            ]));

        // Duplicate keyed name for same (TRow, TKey) throws cleanly.
        Assert.Throws<InvalidOperationException>(() =>
            services.AddLiveSet().AddTable<DynamicEntity, string>("catalog", e => e.Id, t => t.InMemory(catalogSource)));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();

        var catalog = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("catalog");
        var operational = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("operational");
        var draftA = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("draftA");
        var draftB = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("draftB");
        var tx = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var catCache = catalog.Connect().AsObservableCache();
        using var opCache = operational.Connect().AsObservableCache();
        using var draftACache = draftA.Connect().AsObservableCache();
        using var draftBCache = draftB.Connect().AsObservableCache();

        Assert.Equal(["cat:1"], catCache.Keys);
        Assert.Equal(["op:1"], opCache.Keys);
        Assert.Equal(["draft:a1"], draftACache.Keys);
        Assert.Equal(["draft:b1"], draftBCache.Keys);

        // Multi-table transaction across two keyed .Local() tables sharing the same (TRow, TKey).
        var localInsert = draftA.Insert(new DynamicEntity("draft:a2", "Draft", EntityLifecycle.Draft, new Dictionary<string, object?>()));
        await localInsert.IsPersisted;

        Assert.Equal(["draft:a1", "draft:a2"], draftACache.Keys.OrderBy(static k => k));
        Assert.Equal(["draft:b1"], draftBCache.Keys);
        Assert.NotNull(tx);
    }

    [Fact]
    public async Task OnDemand_DirectSubset_DynamicColumns_TrustSourceOrdering_AndCustomWhere()
    {
        var source = new InMemoryLiveSource<DynamicEntity, string>(e => e.Id);
        source.Default.Reset([
            new DynamicEntity("item:1", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?>
            {
                ["rank"] = "0|c",
                ["priority"] = 2,
                ["tag"] = "erp",
            }),
            new DynamicEntity("item:2", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?>
            {
                ["rank"] = "0|a",
                ["priority"] = 1,
                ["tag"] = "erp",
            }),
            new DynamicEntity("item:3", "Ticket", EntityLifecycle.Closed, new Dictionary<string, object?>
            {
                ["rank"] = "0|b",
                ["priority"] = 1,
                ["tag"] = "other",
            }),
            new DynamicEntity("item:4", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?>
            {
                ["rank"] = "0|b",
                ["priority"] = 3,
                ["tag"] = "erp",
            }),
        ]);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<DynamicEntity, string>(e => e.Id, t => t
                .InMemory(source)
                .DynamicColumns(static e => e.Fields)
                .OnDemand(o =>
                {
                    o.Strict = true;
                    o.TrustSourceOrdering = true;
                })
                .OnInsert(async ctx =>
                {
                    await gate.Task;
                    source.Default.Upsert([ctx.Modified!], 10L);
                    await ctx.WaitForTxAsync(10L);
                }));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<DynamicEntity, string>>();

        // 1. TrustSourceOrdering enables string + enum OrderBy + string TKey Limit/Offset pushdown in strict mode.
        var linqQuery = table
            .Where(e => e.Lifecycle == EntityLifecycle.Active && (string?)e.Fields["tag"] == "erp")
            .OrderBy(e => (string?)e.Fields["rank"])
            .Limit(2);

        var translated = linqQuery.TranslateCurrentSubset();
        Assert.Equal(2, translated.Limit);
        Assert.Equal(["rank", "Id"], translated.OrderBy.Select(static o => o.Column));

        // 2. Direct LiveSubset AST query + LiveWhereCustom structural deduplication + optimistic overlay matching.
        var customA = LiveWhereNode.Custom<DynamicEntity, string>(
            "tag=erp",
            e => e.Fields.TryGetValue("tag", out var v) && Equals(v, "erp"));
        var customB = LiveWhereNode.Custom<DynamicEntity, string>(
            "tag=erp",
            e => e.Fields.TryGetValue("tag", out var v) && Equals(v, "erp"));
        Assert.Equal(customA, customB);
        Assert.Equal(customA.GetHashCode(), customB.GetHashCode());

        var directSubset = new LiveSubset(
            where: LiveWhereNode.And(
                LiveWhereNode.Compare("TypeName", LiveComparisonOperator.Equal, "Ticket", columnCanBeNull: false),
                LiveWhereNode.Compare("Lifecycle", LiveComparisonOperator.Equal, EntityLifecycle.Active, columnCanBeNull: false),
                customA),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2);

        using var q1 = table.Query(directSubset).AsObservableCache();
        using var q2 = table.Query(new LiveSubset(
            where: LiveWhereNode.And(
                LiveWhereNode.Compare("TypeName", LiveComparisonOperator.Equal, "Ticket", columnCanBeNull: false),
                LiveWhereNode.Compare("Lifecycle", LiveComparisonOperator.Equal, EntityLifecycle.Active, columnCanBeNull: false),
                customB),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2)).AsObservableCache();

        // Identical custom subsets collapse to ONE upstream subscription!
        Assert.Single(source.Default.ActiveSubsets);
        Assert.Equal(["item:2", "item:4"], q1.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));
        Assert.Equal(["item:2", "item:4"], q2.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));

        // Optimistic insert matching dynamic columns & custom predicate enters the top-2 window immediately!
        var pendingTx = table.Insert(new DynamicEntity("item:0", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?>
        {
            ["rank"] = "0|0",
            ["priority"] = 1,
            ["tag"] = "erp",
        }));

        Assert.Equal(["item:0", "item:2"], q1.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));

        gate.SetResult();
        await pendingTx.IsPersisted;
        Assert.Equal(["item:0", "item:2"], q1.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));

        // 3. Reactive IObservable<LiveSubset> query updates subsets seamlessly.
        using var subject = new BehaviorSubject<LiveSubset>(new LiveSubset(
            where: LiveWhereNode.Compare("priority", LiveComparisonOperator.GreaterThanOrEqual, 3)));
        using var reactiveCache = table.Query(subject).AsObservableCache();
        Assert.Equal(["item:4"], reactiveCache.Keys);

        subject.OnNext(new LiveSubset(
            where: LiveWhereNode.Compare("priority", LiveComparisonOperator.Equal, 2)));
        Assert.Equal(["item:1"], reactiveCache.Keys);

        // 4. Single-row Watch(key) pushes `Id == key` subset instead of LiveSubset.All.
        DynamicEntity? watched = null;
        using var watchSub = table.Watch("item:3").Subscribe(opt => watched = opt.HasValue ? opt.Value : null);
        Assert.NotNull(watched);
        Assert.Equal("item:3", watched!.Id);
        Assert.Contains(
            source.Default.ActiveSubsets,
            s => s.Where is LiveWhereComparison { Column: "Id", Operator: LiveComparisonOperator.Equal, Value: "item:3" });
    }
}
