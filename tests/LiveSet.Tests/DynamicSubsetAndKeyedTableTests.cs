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

        // 1. TrustSourceOrdering enables string + enum OrderBy + string TKey Limit/Offset pushdown in strict mode,
        //    covering cast indexer ((string?), (int)) and static GetValueOrDefault extension forms.
        var linqQuery = table
            .Where(e => e.Lifecycle == EntityLifecycle.Active
                && (string?)e.Fields["tag"] == "erp"
                && (int)e.Fields["priority"]! >= 1
                && (string?)e.Fields.GetValueOrDefault("tag") == "erp")
            .OrderBy(e => (string?)e.Fields["rank"])
            .Limit(2);

        var translated = linqQuery.TranslateCurrentSubset();
        Assert.Equal(2, translated.Limit);
        Assert.Equal(["rank", "Id"], translated.OrderBy.Select(static o => o.Column));

        var idOrderSlice = table.OrderBy(e => e.Id).Limit(2).TranslateCurrentSubset();
        Assert.Equal(2, idOrderSlice.Limit);
        Assert.Equal(["Id"], idOrderSlice.OrderBy.Select(static o => o.Column));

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

    [Fact]
    public async Task CustomWhere_WithoutLocalPredicate_UsesServerSubsetMembershipInOnDemand_AndRejectsClientEvaluation()
    {
        var serverRows = new List<DynamicEntity>
        {
            new("item:1", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|c", ["tag"] = "erp" }),
            new("item:2", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|a", ["tag"] = "erp" }),
            new("item:3", "Ticket", EntityLifecycle.Closed, new Dictionary<string, object?> { ["rank"] = "0|b", ["tag"] = "other" }),
            new("item:4", "Ticket", EntityLifecycle.Active, new Dictionary<string, object?> { ["rank"] = "0|b", ["tag"] = "erp" }),
        };

        var customFactory = new TagPayloadSubsetSourceFactory(serverRows);
        var pendingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inMemorySource = new InMemoryLiveSource<DynamicEntity, string>(e => e.Id);
        inMemorySource.Default.Reset(serverRows);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<DynamicEntity, string>("serverOnDemand", e => e.Id, t => t
                .DynamicColumns(static e => e.Fields)
                .OnDemand(o =>
                {
                    o.TrustSourceOrdering = true;
                    o.TrustCustomWhere = true;
                })
                .Source(_ => customFactory)
                .OnInsert(ctx => pendingGate.Task)
                .OnUpdate(ctx => pendingGate.Task))
            .AddTable<DynamicEntity, string>("untrustedCustomOnDemand", e => e.Id, t => t
                .DynamicColumns(static e => e.Fields)
                .OnDemand(o => o.TrustSourceOrdering = true)
                .Source(_ => customFactory))
            .AddTable<DynamicEntity, string>("inMemoryOnDemand", e => e.Id, t => t
                .InMemory(inMemorySource)
                .DynamicColumns(static e => e.Fields)
                .OnDemand())
            .AddTable<DynamicEntity, string>("progressiveClient", e => e.Id, t => t
                .InMemory(inMemorySource)
                .DynamicColumns(static e => e.Fields)
                .Progressive());

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();

        var serverTable = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("serverOnDemand");
        var untrustedCustomTable = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("untrustedCustomOnDemand");
        var inMemoryOnDemandTable = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("inMemoryOnDemand");
        var progressiveTable = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<DynamicEntity, string>>("progressiveClient");

        // 1. Server-backed OnDemand subset with TrustCustomWhere = true pushes predicate-less Custom("tag=erp") & Limit(2),
        //    returning ONLY matching rows ("item:2", "item:4") — never "item:3" ("other").
        var trustedTranslated = serverTable.Query(new LiveSubset(
            where: LiveWhereNode.Custom("tag=erp"),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2)).TranslateCurrentSubset();
        Assert.Equal(2, trustedTranslated.Limit);

        // Without TrustCustomWhere = true, predicate-less Custom is rejected and Custom with localPredicate withholds Limit!
        Assert.Throws<NotSupportedException>(() =>
            untrustedCustomTable.Query(new LiveSubset(where: LiveWhereNode.Custom("tag=erp"))));
        var untrustedWithLocalTranslated = untrustedCustomTable.Query(new LiveSubset(
            where: LiveWhereNode.Custom<DynamicEntity, string>("tag=erp", static e => Equals(e.Fields.GetValueOrDefault("tag"), "erp")),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2)).TranslateCurrentSubset();
        Assert.Null(untrustedWithLocalTranslated.Limit);

        using var otherCache = serverTable.Query(new LiveSubset(
            where: LiveWhereNode.Custom("tag=other"))).AsObservableCache();
        using var erpTop2Cache = serverTable.Query(new LiveSubset(
            where: LiveWhereNode.Custom("tag=erp"),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 2)).AsObservableCache();

        Assert.Equal(["item:3"], otherCache.Keys);
        Assert.Equal(["item:2", "item:4"], erpTop2Cache.Items.OrderBy(static x => (string?)x.Fields["rank"]).Select(static x => x.Id));

        // 1b. Even when TrustCustomWhere = true, supplying a narrowing localPredicate withholds server Limit/Offset so
        //     server-side Top-N on the payload ("tag=erp", whose top row is "item:2") cannot starve "item:4"!
        var trustedWithLocalQuery = serverTable.Query(new LiveSubset(
            where: LiveWhereNode.Custom<DynamicEntity, string>("tag=erp", static e => e.Id == "item:4"),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1));
        Assert.Null(trustedWithLocalQuery.TranslateCurrentSubset().Limit);
        using var trustedWithLocalCache = trustedWithLocalQuery.AsObservableCache();
        Assert.Equal(["item:4"], trustedWithLocalCache.Keys);

        using var trustedWithSecondLocalCache = serverTable.Query(new LiveSubset(
            where: LiveWhereNode.Custom<DynamicEntity, string>("tag=erp", static e => e.Id == "item:1"),
            orderBy: [new LiveOrderClause("rank", LiveSortDirection.Ascending)],
            limit: 1)).AsObservableCache();
        Assert.Equal(["item:1"], trustedWithSecondLocalCache.Keys);

        // 2. Pending optimistic insert without a localPredicate does NOT falsely leak into predicate-less Custom("tag=erp"),
        //    while pending optimistic update on an already server-retained row ("item:2") applies immediately!
        var nonMatchingInsertTx = serverTable.Insert(new DynamicEntity(
            "item:0",
            "Ticket",
            EntityLifecycle.Active,
            new Dictionary<string, object?> { ["rank"] = "0|0", ["tag"] = "other" }));
        Assert.False(erpTop2Cache.Lookup("item:0").HasValue);

        var retainedUpdateTx = serverTable.Update("item:2", r => r with
        {
            Fields = new Dictionary<string, object?>(r.Fields) { ["rank"] = "0|00" },
        });
        Assert.Equal("0|00", erpTop2Cache.Lookup("item:2").Value.Fields["rank"]);

        pendingGate.SetResult();
        await nonMatchingInsertTx.IsPersisted;
        await retainedUpdateTx.IsPersisted;

        // 3. Progressive and InMemory OnDemand tables reject predicate-less Custom(...) instead of matching non-matching rows.
        Assert.Throws<NotSupportedException>(() =>
            progressiveTable.Query(new LiveSubset(where: LiveWhereNode.Custom("tag=erp"))));
        Assert.Throws<NotSupportedException>(() =>
            inMemoryOnDemandTable.Query(new LiveSubset(where: LiveWhereNode.Custom("tag=erp"))));

        // 4. LiveSubsetEvaluator.Evaluate preserves stable input ordering when equal sort keys have no tieBreaker,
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

    private sealed class TagPayloadSubsetSourceFactory(IReadOnlyList<DynamicEntity> rows)
        : ILiveSourceFactory<DynamicEntity, string>,
          ILiveSync<DynamicEntity, string>,
          ILiveSubsetLoader<DynamicEntity, string>
    {
        public bool IsRequestDependent => false;

        public IObservable<SyncBatch<DynamicEntity, string>> Batches =>
            Observable.Return(new SyncBatch<DynamicEntity, string>([], [], IsReset: true, IsSynced: true))
                .Concat(Observable.Never<SyncBatch<DynamicEntity, string>>());

        public LiveSourceRef Resolve(LiveSourceRequest request) => new("server:tags");

        public LiveSource<DynamicEntity, string> Create(LiveSourceRef source, LiveSeed<DynamicEntity>? seed) =>
            new(this, subsetLoader: this);

        public IDisposable SubscribeSubset(
            LiveSubset subset,
            Action<IReadOnlyList<DynamicEntity>> onSnapshot,
            Action<Exception> onError)
        {
            var requiredTag = ExtractCustomTag(subset.Where);
            IEnumerable<DynamicEntity> query = rows;
            if (requiredTag is not null)
            {
                query = query.Where(r => r.Fields.TryGetValue("tag", out var v) && Equals(v, requiredTag));
            }

            if (subset.OrderBy.Count > 0)
            {
                query = query
                    .OrderBy(r => (string?)r.Fields.GetValueOrDefault(subset.OrderBy[0].Column), StringComparer.Ordinal)
                    .ThenBy(static r => r.Id, StringComparer.Ordinal);
            }

            if (subset.Offset is > 0)
            {
                query = query.Skip(subset.Offset.Value);
            }

            if (subset.Limit is { } lim)
            {
                query = query.Take(lim);
            }

            onSnapshot([.. query]);
            return Disposable.Empty;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string? ExtractCustomTag(LiveWhereNode? node) => node switch
        {
            LiveWhereCustom<string> { Payload: var p } when p.StartsWith("tag=", StringComparison.Ordinal) => p["tag=".Length..],
            LiveWhereAnd a => a.Clauses.Select(ExtractCustomTag).FirstOrDefault(static t => t is not null),
            _ => null,
        };
    }
}
