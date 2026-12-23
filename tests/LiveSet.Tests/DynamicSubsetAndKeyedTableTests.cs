using System.Linq.Expressions;
using System.Reactive.Disposables;
using System.Reactive.Linq;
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

        Assert.Equal("catalog", catalog.Name);
        Assert.Equal("operational", operational.Name);
        Assert.Equal("draftA", draftA.Name);
        Assert.Equal("draftB", draftB.Name);

        using var catCache = catalog.Connect().AsObservableCache();
        using var opCache = operational.Connect().AsObservableCache();
        using var draftACache = draftA.Connect().AsObservableCache();
        using var draftBCache = draftB.Connect().AsObservableCache();

        Assert.Equal(["cat:1"], catCache.Keys);
        Assert.Equal(["op:1"], opCache.Keys);
        Assert.Equal(["draft:a1"], draftACache.Keys);
        Assert.Equal(["draft:b1"], draftBCache.Keys);

        // Multi-table transaction resolving keyed tables directly via b.Table<TRow, TKey>(name).
        var crossKeyedTx = tx.Execute(b =>
        {
            var resolvedA = b.Table<DynamicEntity, string>("draftA");
            var resolvedB = b.Table<DynamicEntity, string>("draftB");
            b.Insert(resolvedA, new DynamicEntity("draft:a2", "Draft", EntityLifecycle.Draft, new Dictionary<string, object?>()));
            b.Insert(resolvedB, new DynamicEntity("draft:b2", "Draft", EntityLifecycle.Draft, new Dictionary<string, object?>()));
        });
        await crossKeyedTx.IsPersisted;

        Assert.Equal(["draft:a1", "draft:a2"], draftACache.Keys.OrderBy(static k => k));
        Assert.Equal(["draft:b1", "draft:b2"], draftBCache.Keys.OrderBy(static k => k));
    }

    [Fact]
    public async Task OnDemand_DirectSubset_DynamicColumns_AndTrustSourceOrdering()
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

        // 1. TrustSourceOrdering enables string + enum OrderBy + string TKey Limit/Offset pushdown in strict mode,
        //    covering cast indexer ((string?), (int)) and both 2-arg and 3-arg static GetValueOrDefault extension forms.
        var linqQuery = table
            .Where(e => e.Lifecycle == EntityLifecycle.Active
                && (string?)e.Fields["tag"] == "erp"
                && (int)e.Fields["priority"]! >= 1
                && (string?)e.Fields.GetValueOrDefault("tag") == "erp"
                && (string?)e.Fields.GetValueOrDefault("tag", default) == "erp")
            .OrderBy(e => (string?)e.Fields["rank"])
            .Limit(2);

        var translated = linqQuery.TranslateCurrentSubset();
        Assert.Equal(2, translated.Limit);
        Assert.Equal(["rank", "Id"], translated.OrderBy.Select(static o => o.Column));

        var idOrderSlice = table.OrderBy(e => e.Id).Limit(2).TranslateCurrentSubset();
        Assert.Equal(2, idOrderSlice.Limit);
        Assert.Equal(["Id"], idOrderSlice.OrderBy.Select(static o => o.Column));

        // 2. Direct LiveSubset AST query + structural deduplication + client Filter separation + optimistic overlay matching.
        var directSubset = new LiveSubset(
            where: LiveWhereNode.And(
                LiveWhereNode.Compare("TypeName", LiveComparisonOperator.Equal, "Ticket", columnCanBeNull: false),
                LiveWhereNode.Compare("Lifecycle", LiveComparisonOperator.Equal, EntityLifecycle.Active, columnCanBeNull: false),
                LiveWhereNode.Compare("tag", LiveComparisonOperator.Equal, "erp", columnCanBeNull: true)),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2);

        using var q1 = table.Query(directSubset).AsObservableCache();
        using var q2 = table.Query(new LiveSubset(
            where: LiveWhereNode.And(
                LiveWhereNode.Compare("TypeName", LiveComparisonOperator.Equal, "Ticket", columnCanBeNull: false),
                LiveWhereNode.Compare("Lifecycle", LiveComparisonOperator.Equal, EntityLifecycle.Active, columnCanBeNull: false),
                LiveWhereNode.Compare("tag", LiveComparisonOperator.Equal, "erp", columnCanBeNull: true)),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2)).AsObservableCache();

        // Identical subsets collapse to ONE upstream subscription!
        Assert.Single(source.Default.ActiveSubsets);
        Assert.Equal(["item:2", "item:4"], q1.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));
        Assert.Equal(["item:2", "item:4"], q2.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));

        // Concurrent queries sharing the same LiveSubset with different client `filter` delegates never collide in cache!
        var sharedBaseSubset = new LiveSubset(
            where: LiveWhereNode.Compare("tag", LiveComparisonOperator.Equal, "erp", columnCanBeNull: true),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1);
        using var filteredA = table.Query(sharedBaseSubset, filter: static e => e.Id == "item:4").AsObservableCache();
        using var filteredB = table.Query(sharedBaseSubset).Filter(static e => e.Id == "item:1").AsObservableCache();
        Assert.Equal(["item:4"], filteredA.Keys);
        Assert.Equal(["item:1"], filteredB.Keys);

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

    [Fact]
    public async Task DirectSubset_WithholdsStringKeySlice_WhenTrustSourceOrderingIsFalse()
    {
        var source = new InMemoryLiveSource<DynamicEntity, string>(e => e.Id);
        source.Default.Reset([
            new DynamicEntity("item:b", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|a" }),
            new DynamicEntity("item:a", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|a" }),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<DynamicEntity, string>(e => e.Id, t => t
                .InMemory(source)
                .DynamicColumns(static e => e.Fields)
                .OnDemand());

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<DynamicEntity, string>>();

        // Without TrustSourceOrdering, string-keyed tables withhold server Limit/Offset for both LINQ and direct LiveSubset queries.
        var linqTranslated = table.OrderBy(e => (string?)e.Fields["rank"]).Limit(1).TranslateCurrentSubset();
        Assert.Null(linqTranslated.Limit);

        var directQuery = table.Query(new LiveSubset(
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1));
        var directTranslated = directQuery.TranslateCurrentSubset();
        Assert.Null(directTranslated.Limit);

        using var cache = directQuery.AsObservableCache();
        Assert.Equal(["item:a"], cache.Keys);
    }

    private sealed record IntKeyDynamicEntity(
        int Id,
        string Title,
        EntityLifecycle Lifecycle,
        int Priority,
        IReadOnlyDictionary<string, object?> Fields);

    [Fact]
    public async Task DirectSubset_IntKey_WithholdsStringEnumAndDynamicOrderSlices_WhenTrustSourceOrderingIsFalse()
    {
        var rawRows = new List<IntKeyDynamicEntity>
        {
            new(1, "m", EntityLifecycle.Closed, 30, new Dictionary<string, object?> { ["rank"] = "0|m" }),
            new(2, "z", EntityLifecycle.Closed, 10, new Dictionary<string, object?> { ["rank"] = "0|z" }),
            new(3, "a", EntityLifecycle.Active, 20, new Dictionary<string, object?> { ["rank"] = "0|a" }),
        };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<IntKeyDynamicEntity, int>("untrusted", e => e.Id, t => t
                .DynamicColumns(static e => e.Fields)
                .OnDemand()
                .Source(_ => newUnsortedLimitSource(rawRows)))
            .AddTable<IntKeyDynamicEntity, int>("trusted", e => e.Id, t => t
                .DynamicColumns(static e => e.Fields)
                .OnDemand(o => o.TrustSourceOrdering = true)
                .Source(_ => newUnsortedLimitSource(rawRows)));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var untrusted = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<IntKeyDynamicEntity, int>>("untrusted");
        var trusted = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<IntKeyDynamicEntity, int>>("trusted");

        // 1. On an int-keyed table with TrustSourceOrdering = false, direct Query(LiveSubset) withholds OrderBy and Limit
        //    for string ("Title"), enum ("Lifecycle"), and dynamic ("rank") columns so an unsorted server Limit cannot truncate "a"!
        var stringOrderQuery = untrusted.Query(new LiveSubset(
            orderBy: [new LiveOrderClause(nameof(IntKeyDynamicEntity.Title), LiveSortDirection.Ascending)],
            limit: 1));
        Assert.Empty(stringOrderQuery.TranslateCurrentSubset().OrderBy);
        Assert.Null(stringOrderQuery.TranslateCurrentSubset().Limit);
        using var stringCache = stringOrderQuery.AsObservableCache();
        Assert.Equal([3], stringCache.Items.Select(static r => r.Id));

        var enumOrderQuery = untrusted.Query(new LiveSubset(
            orderBy: [new LiveOrderClause(nameof(IntKeyDynamicEntity.Lifecycle), LiveSortDirection.Ascending)],
            limit: 1));
        Assert.Empty(enumOrderQuery.TranslateCurrentSubset().OrderBy);
        Assert.Null(enumOrderQuery.TranslateCurrentSubset().Limit);
        using var enumCache = enumOrderQuery.AsObservableCache();
        Assert.Equal([3], enumCache.Items.Select(static r => r.Id));

        var dynamicOrderQuery = untrusted.Query(new LiveSubset(
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1));
        Assert.Empty(dynamicOrderQuery.TranslateCurrentSubset().OrderBy);
        Assert.Null(dynamicOrderQuery.TranslateCurrentSubset().Limit);
        using var dynamicCache = dynamicOrderQuery.AsObservableCache();
        Assert.Equal([3], dynamicCache.Items.Select(static r => r.Id));

        // 2. Integer OrderBy ("Priority") on the same untrusted int-keyed table IS collation-independent and DOES push Limit=1!
        var intOrderTranslated = untrusted.Query(new LiveSubset(
            orderBy: [new LiveOrderClause(nameof(IntKeyDynamicEntity.Priority), LiveSortDirection.Ascending)],
            limit: 1)).TranslateCurrentSubset();
        Assert.Equal(["Priority", "Id"], intOrderTranslated.OrderBy.Select(static o => o.Column));
        Assert.Equal(1, intOrderTranslated.Limit);

        // 3. When TrustSourceOrdering = true, string, enum, and dynamic OrderBy columns push OrderBy + Limit=1!
        var trustedDynamicTranslated = trusted.Query(new LiveSubset(
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1)).TranslateCurrentSubset();
        Assert.Equal(["rank", "Id"], trustedDynamicTranslated.OrderBy.Select(static o => o.Column));
        Assert.Equal(1, trustedDynamicTranslated.Limit);

        static UnsortedSliceSourceFactory newUnsortedLimitSource(IReadOnlyList<IntKeyDynamicEntity> rows) => new(rows);
    }

    private sealed class UnsortedSliceSourceFactory(IReadOnlyList<IntKeyDynamicEntity> rows)
        : ILiveSourceFactory<IntKeyDynamicEntity, int>,
          ILiveSync<IntKeyDynamicEntity, int>,
          ILiveSubsetLoader<IntKeyDynamicEntity, int>
    {
        public bool IsRequestDependent => false;

        public IObservable<SyncBatch<IntKeyDynamicEntity, int>> Batches =>
            Observable.Return(new SyncBatch<IntKeyDynamicEntity, int>([], [], IsReset: true, IsSynced: true))
                .Concat(Observable.Never<SyncBatch<IntKeyDynamicEntity, int>>());

        public LiveSourceRef Resolve(LiveSourceRequest request) => new("unsorted:int");

        public LiveSource<IntKeyDynamicEntity, int> Create(LiveSourceRef source, LiveSeed<IntKeyDynamicEntity>? seed) =>
            new(this, subsetLoader: this);

        public IDisposable SubscribeSubset(
            LiveSubset subset,
            Action<IReadOnlyList<IntKeyDynamicEntity>> onSnapshot,
            Action<Exception> onError)
        {
            // Deliberately applies Limit without re-sorting to catch premature server Limit pushdown!
            var result = subset.Limit is { } lim ? rows.Take(lim).ToArray() : rows;
            onSnapshot(result);
            return Disposable.Empty;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private enum BadlyNamedStage
    {
        Draft = 0,
        Active = 1,
        Closed = 2,
        // Alphabetically "Beta" < "Draft", even though numerically Beta (3) > Draft (0)!
        Beta = 3,
    }

    private sealed record RelationalFilterEntity(
        int Id,
        BadlyNamedStage Stage,
        string Title,
        double Score,
        int Priority,
        IReadOnlyDictionary<string, object?> Fields);

    [Fact]
    public async Task DirectSubset_BroadensRelationalEnumStringFloatAndDynamicWhereComparisons_MatchingLinq()
    {
        var rawRows = new List<RelationalFilterEntity>
        {
            new(1, BadlyNamedStage.Draft, "m", double.NaN, 30, new Dictionary<string, object?> { ["rank"] = "0|m", ["dynScore"] = 0.5 }),
            new(2, BadlyNamedStage.Active, "Z", 1.5, 20, new Dictionary<string, object?> { ["rank"] = "0|z", ["dynScore"] = 2.5 }),
            new(3, BadlyNamedStage.Closed, "b", 2.0, 10, new Dictionary<string, object?> { ["rank"] = "0|b", ["dynScore"] = 3.5 }),
            new(4, BadlyNamedStage.Beta, "a", 3.5, 5, new Dictionary<string, object?> { ["rank"] = "0|a", ["dynScore"] = 4.5 }),
        };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<RelationalFilterEntity, int>(e => e.Id, t => t
                .DynamicColumns(static e => e.Fields)
                .OnDemand(o => o.TrustSourceOrdering = true)
                .Source(_ => new HostileCollationSubsetSourceFactory(rawRows)));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<RelationalFilterEntity, int>>();

        // 1. Enum `Stage > Draft`: source compares enum string names ("Beta" < "Draft" and "Active" < "Draft" and "Closed" < "Draft"!).
        //    Direct Query(LiveSubset) must broaden `Stage > Draft` out of the pushed Where and withhold Limit=1, returning Beta (Id=4)
        //    just like LINQ Where!
        var linqEnumTop = table.Where(e => e.Stage > BadlyNamedStage.Draft).OrderBy(e => e.Priority).Limit(1);
        var directEnumTop = table.Query(new LiveSubset(
            where: LiveWhereNode.Compare(nameof(RelationalFilterEntity.Stage), LiveComparisonOperator.GreaterThan, BadlyNamedStage.Draft, columnCanBeNull: false),
            orderBy: [new LiveOrderClause(nameof(RelationalFilterEntity.Priority), LiveSortDirection.Ascending)],
            limit: 1));
        var directEnumAll = table.Query(new LiveSubset(
            where: LiveWhereNode.Compare(nameof(RelationalFilterEntity.Stage), LiveComparisonOperator.GreaterThan, BadlyNamedStage.Draft, columnCanBeNull: false)));

        Assert.Null(directEnumTop.TranslateCurrentSubset().Where);
        Assert.Null(directEnumTop.TranslateCurrentSubset().Limit);
        Assert.Null(directEnumAll.TranslateCurrentSubset().Where);

        using var linqEnumCache = linqEnumTop.AsObservableCache();
        using var directEnumTopCache = directEnumTop.AsObservableCache();
        using var directEnumAllCache = directEnumAll.AsObservableCache();
        Assert.Equal([4], linqEnumCache.Items.Select(static r => r.Id));
        Assert.Equal([4], directEnumTopCache.Items.Select(static r => r.Id));
        Assert.Equal([2, 3, 4], directEnumAllCache.Keys.OrderBy(static k => k));

        // 2. String `Title < "Z"`: an ASCII/C-collation database ('Z'=90 < 'a'=97) returns [] for `Title < "Z"`,
        //    whereas C# Comparer<string>.Default (culture order) orders "a" < "b" < "m" < "Z"!
        var directStringTop = table.Query(new LiveSubset(
            where: LiveWhereNode.Compare(nameof(RelationalFilterEntity.Title), LiveComparisonOperator.LessThan, "Z", columnCanBeNull: false),
            orderBy: [new LiveOrderClause(nameof(RelationalFilterEntity.Priority), LiveSortDirection.Ascending)],
            limit: 1));
        Assert.Null(directStringTop.TranslateCurrentSubset().Where);
        Assert.Null(directStringTop.TranslateCurrentSubset().Limit);
        using var directStringCache = directStringTop.AsObservableCache();
        Assert.Equal([4], directStringCache.Items.Select(static r => r.Id));

        // 3. Double `Score < 3.0`: source treats IEEE NaN as > +Infinity (Postgres semantics) or mishandles NaN; direct Query broadens
        //    relational float/double comparisons and evaluates C# `< 3.0` (false for NaN, true for 1.5 and 2.0) in memory!
        var directFloatTop = table.Query(new LiveSubset(
            where: LiveWhereNode.Compare(nameof(RelationalFilterEntity.Score), LiveComparisonOperator.LessThan, 3.0, columnCanBeNull: false),
            orderBy: [new LiveOrderClause(nameof(RelationalFilterEntity.Priority), LiveSortDirection.Ascending)],
            limit: 1));
        Assert.Null(directFloatTop.TranslateCurrentSubset().Where);
        Assert.Null(directFloatTop.TranslateCurrentSubset().Limit);
        using var directFloatCache = directFloatTop.AsObservableCache();
        Assert.Equal([3], directFloatCache.Items.Select(static r => r.Id));

        // 4. Dynamic column relational comparisons (`rank > "0|b"` and `dynScore > 2.0`) also broaden and withhold Limit.
        var directDynQuery = table.Query(new LiveSubset(
            where: LiveWhereNode.And(
                LiveWhereNode.Compare(nameof(RelationalFilterEntity.Priority), LiveComparisonOperator.LessThanOrEqual, 25, columnCanBeNull: false),
                LiveWhereNode.Compare("rank", LiveComparisonOperator.GreaterThan, "0|b", columnCanBeNull: true),
                LiveWhereNode.Compare("dynScore", LiveComparisonOperator.GreaterThan, 2.0, columnCanBeNull: true)),
            orderBy: [new LiveOrderClause(nameof(RelationalFilterEntity.Priority), LiveSortDirection.Ascending)],
            limit: 1));
        var translatedPartial = directDynQuery.TranslateCurrentSubset();
        // Safe integer conjunct `Priority <= 25` still pushes, while dynamic relational clauses and Limit are withheld!
        Assert.IsType<LiveWhereComparison>(translatedPartial.Where);
        Assert.Null(translatedPartial.Limit);
        using var directDynCache = directDynQuery.AsObservableCache();
        Assert.Equal([2], directDynCache.Items.Select(static r => r.Id));

        // 5. De Morgan negation `Not(And(Priority == 30, Stage > Draft))` broadens to unconditional instead of narrowing to `Priority != 30`!
        var deMorganQuery = table.Query(new LiveSubset(
            where: LiveWhereNode.Not(LiveWhereNode.And(
                LiveWhereNode.Compare(nameof(RelationalFilterEntity.Priority), LiveComparisonOperator.Equal, 30, columnCanBeNull: false),
                LiveWhereNode.Compare(nameof(RelationalFilterEntity.Stage), LiveComparisonOperator.GreaterThan, BadlyNamedStage.Draft, columnCanBeNull: false))!)));
        Assert.Null(deMorganQuery.TranslateCurrentSubset().Where);
        using var deMorganCache = deMorganQuery.AsObservableCache();
        // All 4 rows satisfy `!(Priority == 30 && Stage > Draft)` because Id=1 has Priority==30 && Stage==Draft (false -> !false == true)!
        Assert.Equal([1, 2, 3, 4], deMorganCache.Keys.OrderBy(static k => k));
    }

    private sealed class HostileCollationSubsetSourceFactory(IReadOnlyList<RelationalFilterEntity> rows)
        : ILiveSourceFactory<RelationalFilterEntity, int>,
          ILiveSync<RelationalFilterEntity, int>,
          ILiveSubsetLoader<RelationalFilterEntity, int>
    {
        public bool IsRequestDependent => false;

        public IObservable<SyncBatch<RelationalFilterEntity, int>> Batches =>
            Observable.Return(new SyncBatch<RelationalFilterEntity, int>([], [], IsReset: true, IsSynced: true))
                .Concat(Observable.Never<SyncBatch<RelationalFilterEntity, int>>());

        public LiveSourceRef Resolve(LiveSourceRequest request) => new("hostile:collation");

        public LiveSource<RelationalFilterEntity, int> Create(LiveSourceRef source, LiveSeed<RelationalFilterEntity>? seed) =>
            new(this, subsetLoader: this);

        public IDisposable SubscribeSubset(
            LiveSubset subset,
            Action<IReadOnlyList<RelationalFilterEntity>> onSnapshot,
            Action<Exception> onError)
        {
            // Simulates a database whose enum comparison uses string names ("Beta" < "Draft"!) and case-insensitive text collation!
            IEnumerable<RelationalFilterEntity> query = rows;
            if (subset.Where is not null)
            {
                query = query.Where(r => MatchesHostileServerWhere(r, subset.Where));
            }

            if (subset.OrderBy.Count > 0 && subset.OrderBy[0].Column == nameof(RelationalFilterEntity.Priority))
            {
                query = subset.OrderBy[0].Direction == LiveSortDirection.Descending
                    ? query.OrderByDescending(static r => r.Priority).ThenBy(static r => r.Id)
                    : query.OrderBy(static r => r.Priority).ThenBy(static r => r.Id);
            }

            if (subset.Limit is { } lim)
            {
                query = query.Take(lim);
            }

            onSnapshot(query.ToArray());
            return Disposable.Empty;
        }

        private static bool MatchesHostileServerWhere(RelationalFilterEntity row, LiveWhereNode node) => node switch
        {
            LiveWhereAnd a => a.Clauses.All(c => MatchesHostileServerWhere(row, c)),
            LiveWhereOr o => o.Clauses.Any(c => MatchesHostileServerWhere(row, c)),
            LiveWhereNot n => !MatchesHostileServerWhere(row, n.Operand),
            LiveWhereComparison { Column: nameof(RelationalFilterEntity.Stage), Operator: LiveComparisonOperator.GreaterThan, Value: var v } =>
                string.Compare(row.Stage.ToString(), v?.ToString(), StringComparison.Ordinal) > 0,
            LiveWhereComparison { Column: nameof(RelationalFilterEntity.Title), Operator: LiveComparisonOperator.LessThan, Value: string s } =>
                string.Compare(row.Title, s, StringComparison.Ordinal) < 0,
            LiveWhereComparison { Column: nameof(RelationalFilterEntity.Score), Operator: LiveComparisonOperator.LessThan } =>
                false,
            LiveWhereComparison { Column: nameof(RelationalFilterEntity.Priority), Operator: LiveComparisonOperator.LessThanOrEqual, Value: int p } =>
                row.Priority <= p,
            LiveWhereComparison { Column: nameof(RelationalFilterEntity.Priority), Operator: LiveComparisonOperator.Equal, Value: int p } =>
                row.Priority == p,
            _ => true,
        };

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DirectSubset_ClientFilterWithholdsSlice_SharesUpstreamFetch_AndEvaluatePreservesStableTieBreaking()
    {
        var serverRows = new List<DynamicEntity>
        {
            new("item:1", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|c", ["tag"] = "erp" }),
            new("item:2", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|a", ["tag"] = "erp" }),
            new("item:3", "Ticket", EntityLifecycle.Closed, new Dictionary<string, object?> { ["rank"] = "0|b", ["tag"] = "other" }),
            new("item:4", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|b", ["tag"] = "erp" }),
        };

        var inMemorySource = new InMemoryLiveSource<DynamicEntity, string>(e => e.Id);
        inMemorySource.Default.Reset(serverRows);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<DynamicEntity, string>("inMemoryOnDemand", e => e.Id, t => t
                .InMemory(inMemorySource)
                .DynamicColumns(static e => e.Fields)
                .OnDemand(o => o.TrustSourceOrdering = true));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("inMemoryOnDemand");

        // 1. Client C# predicates pass via `filter:` / `.Filter(...)` outside LiveSubset, automatically withholding server
        //    Limit/Offset so client filtering runs before Top-N!
        var baseErpSubset = new LiveSubset(
            where: LiveWhereNode.Compare("tag", LiveComparisonOperator.Equal, "erp", columnCanBeNull: true),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1);
        var queryWithFilterA = table.Query(baseErpSubset, filter: static e => e.Id == "item:4");
        Assert.Null(queryWithFilterA.TranslateCurrentSubset().Limit);
        using var filterCacheA = queryWithFilterA.AsObservableCache();
        using var filterCacheB = table.Query(baseErpSubset)
            .Filter(static e => e.Id == "item:1")
            .AsObservableCache();
        Assert.Equal(["item:4"], filterCacheA.Keys);
        Assert.Equal(["item:1"], filterCacheB.Keys);

        // 2. LiveSubsetEvaluator.Evaluate preserves stable input ordering when equal sort keys have no tieBreaker,
        //    and applies key tieBreaker deterministically when provided.
        var tiedRows = new[]
        {
            new DynamicEntity("item:z", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|same" }),
            new DynamicEntity("item:a", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|same" }),
            new DynamicEntity("item:m", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|same" }),
        };
        var resolver = new LiveColumnResolver<DynamicEntity>(
            typeof(DynamicEntity).GetProperties(),
            explicitMappings: null,
            typeInfo: null,
            dynamicColumns: static (r, col) => r.Fields.TryGetValue(col, out var v) ? (true, v) : (true, null));
        var equalOrderSubset = new LiveSubset(
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2);
        var stableNoTieBreaker = LiveSubsetEvaluator.Evaluate(tiedRows, equalOrderSubset, resolver);
        Assert.Equal(["item:z", "item:a"], stableNoTieBreaker.Select(static r => r.Id));

        var keyTieBroken = LiveSubsetEvaluator.Evaluate(
            tiedRows,
            equalOrderSubset,
            resolver,
            Comparer<DynamicEntity>.Create(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id)));
        Assert.Equal(["item:a", "item:m"], keyTieBroken.Select(static r => r.Id));
    }

    [Fact]
    public async Task UnmappedColumns_UnderNegationAndDeMorgan_BroadenConservativelyInsteadOfDroppingRows()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([
            new Todo(1, "Open A", Done: false, ProjectId: 10),
            new Todo(2, "Done B", Done: true, ProjectId: 20),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>("eager", t => t.Id, t => t.InMemory(source))
            .AddTable<Todo, int>("ondemand", t => t.Id, t => t.InMemory(source).OnDemand())
            .AddTable<Todo, int>("strict", t => t.Id, t => t.InMemory(source).OnDemand(o => o.Strict = true));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var eager = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Todo, int>>("eager");
        var onDemand = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Todo, int>>("ondemand");
        var strict = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Todo, int>>("strict");

        foreach (var table in new[] { eager, onDemand })
        {
            // 1. IsNotNull("unmapped_col") is LiveWhereNot(LiveWhereIsNull("unmapped_col")): must broaden to keep all rows!
            using var notNullCache = table.Query(new LiveSubset(where: LiveWhereNode.IsNotNull("unmapped_col"))).AsObservableCache();
            Assert.Equal([1, 2], notNullCache.Keys.OrderBy(static k => k));

            // 2. Not(Compare("unmapped_col", Equal, "x")) must broaden to keep all rows!
            using var notEqCache = table.Query(new LiveSubset(
                where: LiveWhereNode.Not(LiveWhereNode.Compare("unmapped_col", LiveComparisonOperator.Equal, "x")))).AsObservableCache();
            Assert.Equal([1, 2], notEqCache.Keys.OrderBy(static k => k));

            // 3. De Morgan !(Done == true && unmapped == "x") === (Done != true || unmapped != "x"):
            //    Id=1 has Done==false (already true), Id=2 has Done==true but unmapped!=x broadens to true -> keeps [1, 2]!
            using var notAndCache = table.Query(new LiveSubset(
                where: LiveWhereNode.Not(LiveWhereNode.And(
                    LiveWhereNode.Compare(nameof(Todo.Done), LiveComparisonOperator.Equal, true, columnCanBeNull: false),
                    LiveWhereNode.Compare("unmapped_col", LiveComparisonOperator.Equal, "x"))!))).AsObservableCache();
            Assert.Equal([1, 2], notAndCache.Keys.OrderBy(static k => k));

            // 4. De Morgan !(Done == true || unmapped == "x") === (Done != true && unmapped != "x"):
            //    Id=2 has Done==true (definitely false regardless of unmapped!), Id=1 has Done==false && broadened true -> keeps [1]!
            using var notOrCache = table.Query(new LiveSubset(
                where: LiveWhereNode.Not(LiveWhereNode.Or(
                    LiveWhereNode.Compare(nameof(Todo.Done), LiveComparisonOperator.Equal, true, columnCanBeNull: false),
                    LiveWhereNode.Compare("unmapped_col", LiveComparisonOperator.Equal, "x"))!))).AsObservableCache();
            Assert.Equal([1], notOrCache.Keys.OrderBy(static k => k));
        }
    }

    [Fact]
    public async Task ReactiveWhereExpressionStream_PushesDownRuntimeBuiltExpressions_WithStaleWhileRevalidate_AndComposesWithSubsets()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([
            new Todo(1, "Alpha", Done: false, ProjectId: 10),
            new Todo(2, "Beta", Done: true, ProjectId: 10),
            new Todo(3, "Gamma", Done: false, ProjectId: 20),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>("eager", t => t.Id, t => t.InMemory(source))
            .AddTable<Todo, int>("ondemand", t => t.Id, t => t.InMemory(source).OnDemand())
            .AddTable<Todo, int>("strict", t => t.Id, t => t.InMemory(source).OnDemand(o => o.Strict = true));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var eager = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Todo, int>>("eager");
        var onDemand = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Todo, int>>("ondemand");
        var strict = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<Todo, int>>("strict");

        static Expression<Func<Todo, bool>> BuildRuntimeProjectPredicate(int projectId)
        {
            var param = Expression.Parameter(typeof(Todo), "t");
            var prop = Expression.Property(param, nameof(Todo.ProjectId));
            var body = Expression.Equal(prop, Expression.Constant(projectId));
            return Expression.Lambda<Func<Todo, bool>>(body, param);
        }

        using var exprVar = new ReactiveVar<Expression<Func<Todo, bool>>?>(BuildRuntimeProjectPredicate(10));

        var onDemandQuery = onDemand.Where(exprVar);
        Assert.Equal(
            new LiveSubset(where: LiveWhereNode.Compare(nameof(Todo.ProjectId), LiveComparisonOperator.Equal, 10, columnCanBeNull: false)),
            onDemandQuery.TranslateCurrentSubset());

        source.Default.DeferSubsetLoads = true;
        using var onDemandCache = onDemandQuery.AsObservableCache();
        using var eagerCache = eager.Where(exprVar).AsObservableCache();

        Assert.Equal([1, 2], eagerCache.Keys.OrderBy(static k => k));
        Assert.Empty(onDemandCache.Keys);

        source.Default.CompleteDeferredSubsets();
        Assert.Equal([1, 2], onDemandCache.Keys.OrderBy(static k => k));

        // Swap entire runtime-built Expression tree to ProjectId == 20 while deferred:
        // Eager updates immediately; OnDemand keeps [1, 2] displayed until the ProjectId == 20 subset loads!
        exprVar.Value = BuildRuntimeProjectPredicate(20);
        Assert.Equal([3], eagerCache.Keys.OrderBy(static k => k));
        Assert.Equal([1, 2], onDemandCache.Keys.OrderBy(static k => k));
        Assert.Equal(2, source.Default.ActiveSubsets.Count);

        source.Default.CompleteDeferredSubsets();
        Assert.Equal([3], onDemandCache.Keys.OrderBy(static k => k));
        Assert.True(SpinWait.SpinUntil(() => source.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));

        // Emit an expression that itself captures an inner ReactiveVar<bool>.Value, AND clear back to null (match all):
        source.Default.DeferSubsetLoads = false;
        using var innerDone = new ReactiveVar<bool>(false);
        exprVar.Value = t => t.Done == innerDone.Value;
        Assert.Equal([1, 3], onDemandCache.Keys.OrderBy(static k => k));
        Assert.Equal([1, 3], eagerCache.Keys.OrderBy(static k => k));

        innerDone.Value = true;
        Assert.Equal([2], onDemandCache.Keys.OrderBy(static k => k));
        Assert.Equal([2], eagerCache.Keys.OrderBy(static k => k));

        exprVar.Value = null;
        Assert.Equal([1, 2, 3], onDemandCache.Keys.OrderBy(static k => k));
        Assert.Equal([1, 2, 3], eagerCache.Keys.OrderBy(static k => k));

        // Non-ReactiveVar observables (BehaviorSubject, Select, chained CombineLatest) also snapshot in TranslateCurrentSubset()
        // and enforce Strict construction-time validation:
        using var subject = new BehaviorSubject<Expression<Func<Todo, bool>>?>(BuildRuntimeProjectPredicate(20));
        var projectedStream = subject.Select(static expr => expr);
        Assert.Equal(
            new LiveSubset(where: LiveWhereNode.Compare(nameof(Todo.ProjectId), LiveComparisonOperator.Equal, 20, columnCanBeNull: false)),
            onDemand.Where(projectedStream).TranslateCurrentSubset());

        using var badSubject = new BehaviorSubject<Expression<Func<Todo, bool>>?>(t => t.Title.Length > 2);
        Assert.Throws<LiveSubsetTranslationException>(() => strict.Where(badSubject));

        // TryFailSubset delivers transient error while allowing subsequent TryCompleteSubset recovery:
        source.Default.DeferSubsetLoads = true;
        var recoverSubset = new LiveSubset(where: LiveWhereNode.Compare(nameof(Todo.ProjectId), LiveComparisonOperator.Equal, 99, columnCanBeNull: false));
        using var recoverCache = onDemand.Query(recoverSubset).AsObservableCache();
        Assert.True(source.Default.TryFailSubset(recoverSubset, new InvalidOperationException("transient subset failure")));
        Assert.True(source.Default.TryCompleteSubset(recoverSubset));
        source.Default.DeferSubsetLoads = false;
    }
}
