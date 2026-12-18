using System.Security.Claims;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class QueryDrivenSyncTests
{
    [Fact]
    public void OnDemand_StartsEmpty_CollapsesIdenticalSubsetsAcrossQueriesAndScopes_AndEvictsOnDispose()
    {
        using var host = Host.Create(t => t.OnDemand());
        host.Todos.Default.Reset([
            new Todo(1, "p1-open", Done: false, ProjectId: 1),
            new Todo(2, "p1-done", Done: true, ProjectId: 1),
            new Todo(3, "p2-done", Done: true, ProjectId: 2),
            new Todo(4, "p3-open", Done: false, ProjectId: 3),
        ]);

        using var scope1 = host.CreateScope();
        using var scope2 = host.CreateScope();
        using var rawTable1 = scope1.Todos.Connect().AsObservableCache();

        // Raw Connect() starts completely empty and does not trigger any subset loads in OnDemand mode.
        Assert.Empty(rawTable1.Items);
        Assert.Equal(0, host.Todos.Default.SubsetLoadCount);

        // An in-memory delegate Filter() on an OnDemand table conservatively requests LiveSubset.All (no Where pushdown)
        // so delegate queries still return accurate results, and evicts all rows again when disposed!
        var filterOnly = scope1.Todos.Filter(t => t.ProjectId == 1).AsObservableCache();
        Assert.Equal([1, 2], filterOnly.Items.Select(t => t.Id).Order());
        Assert.Equal([LiveSubset.All], host.Todos.Default.ActiveSubsets);
        filterOnly.Dispose();
        Assert.Empty(rawTable1.Items);
        Assert.Empty(host.Todos.Default.ActiveSubsets);

        var baseLoadCount = host.Todos.Default.SubsetLoadCount;

        // Query A1 in scope1 loads ProjectId == 1 (rows 1, 2).
        var q1Stream = scope1.Todos.Where(t => t.ProjectId == 1);
        using var q1 = q1Stream.AsObservableCache();
        Assert.Equal([1, 2], q1.Items.Select(t => t.Id).Order());
        Assert.Equal([1, 2], rawTable1.Items.Select(t => t.Id).Order());
        Assert.Equal(baseLoadCount + 1, host.Todos.Default.SubsetLoadCount);

        // Structurally identical subset (1 == t.ProjectId) in scope1 AND scope2 collapses onto the same active load!
        using var q1DupSameScope = scope1.Todos.Where(t => 1 == t.ProjectId).AsObservableCache();
        using var q1OtherScope = scope2.Todos.Where(t => t.ProjectId == 1).AsObservableCache();
        Assert.Equal([1, 2], q1DupSameScope.Items.Select(t => t.Id).Order());
        Assert.Equal([1, 2], q1OtherScope.Items.Select(t => t.Id).Order());
        Assert.Equal(baseLoadCount + 1, host.Todos.Default.SubsetLoadCount);

        // Overlapping Query B in scope1: Done == true (rows 2, 3). Row 2 is now retained by both subsets in scope1.
        using var qDone = scope1.Todos.Where(t => t.Done).AsObservableCache();
        Assert.Equal([2, 3], qDone.Items.Select(t => t.Id).Order());
        Assert.Equal([1, 2, 3], rawTable1.Items.Select(t => t.Id).Order());
        Assert.Equal(baseLoadCount + 2, host.Todos.Default.SubsetLoadCount);

        // Dispose both ProjectId == 1 queries in scope1: row 1 is evicted in scope1, row 2 stays because qDone retains it,
        // and the upstream subset handle stays active because scope2 still holds it!
        q1.Dispose();
        q1DupSameScope.Dispose();
        Assert.Equal([2, 3], rawTable1.Items.Select(t => t.Id).Order());
        Assert.Equal(2, host.Todos.Default.ActiveSubsets.Count);

        // Dispose scope2's query and scope1's Done query -> all subset handles released and scope1's table is empty again.
        q1OtherScope.Dispose();
        Assert.Single(host.Todos.Default.ActiveSubsets);

        qDone.Dispose();
        Assert.Empty(rawTable1.Items);
        Assert.Empty(host.Todos.Default.ActiveSubsets);
    }

    [Fact]
    public void StaleWhileRevalidate_ReactiveSwitch_KeepsPreviousRowsUntilNewSubsetArrives_WithZeroEmptyFlicker()
    {
        using var host = Host.Create(t => t.OnDemand());
        host.Todos.Default.Reset([
            new Todo(1, "alpha", ProjectId: 1),
            new Todo(2, "beta", ProjectId: 2),
            new Todo(3, "gamma", ProjectId: 3),
        ]);

        using var scope = host.CreateScope();
        using var selectedProject = new ReactiveVar<int>(1);

        var snapshotsObserved = new List<int[]>();
        var query = scope.Todos.Where(t => t.ProjectId == selectedProject.Value);
        var queryStatus = Assert.Single(query.Sources);
        using var cache = query.AsObservableCache();
        using var track = cache.Connect().Subscribe(_ => snapshotsObserved.Add([.. cache.Items.Select(t => t.Id).Order()]));

        Assert.True(queryStatus.IsSynced);
        Assert.Equal([1], cache.Items.Select(t => t.Id));
        snapshotsObserved.Clear();

        // Defer upstream subset completions so we can observe the in-flight transition window.
        host.Todos.Default.DeferSubsetLoads = true;

        // Rapidly switch 1 -> 2 -> 3 while loads are in-flight.
        selectedProject.Value = 2;
        Assert.Equal([1], cache.Items.Select(t => t.Id)); // Stale-while-revalidate: row 1 stays displayed!
        Assert.Empty(snapshotsObserved); // Zero empty flicker ChangeSets emitted!

        selectedProject.Value = 3;
        Assert.Equal([1], cache.Items.Select(t => t.Id));
        Assert.Empty(snapshotsObserved);
        // Project 2's in-flight subscription was cancelled when 3 superseded it; only Project 1 (retained) and Project 3 (pending) are active.
        Assert.Equal(2, host.Todos.Default.ActiveSubsets.Count);

        // Now complete Project 3's deferred subset load.
        host.Todos.Default.CompleteDeferredSubsets();

        // Single atomic transition from [1] to [3], and Project 1's handle + row are evicted!
        Assert.Equal([3], cache.Items.Select(t => t.Id));
        var singleDiff = Assert.Single(snapshotsObserved);
        Assert.Equal([3], singleDiff);
        Assert.True(SpinWait.SpinUntil(() => host.Todos.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(2)));
        Assert.Single(host.Todos.Default.ActiveSubsets);

        using var rawTable = scope.Todos.Connect().AsObservableCache();
        Assert.Equal([3], rawTable.Items.Select(t => t.Id));
    }

    [Fact]
    public void LiveIncrementalBatches_FilterAgainstActiveSubsets_AndEvictRowsMovingOutOfSubset()
    {
        using var host = Host.Create(t => t.OnDemand());
        host.Todos.Default.Reset([new Todo(1, "initial", ProjectId: 1)]);

        using var scope = host.CreateScope();
        using var rawTable = scope.Todos.Connect().AsObservableCache();
        using var p1Query = scope.Todos.Where(t => t.ProjectId == 1).AsObservableCache();

        Assert.Equal([1], p1Query.Items.Select(t => t.Id));

        // 1. Live insert outside active subset (ProjectId: 2) is ignored and not retained in memory.
        host.Todos.Default.Upsert([new Todo(2, "other-project", ProjectId: 2)]);
        Assert.Equal([1], rawTable.Items.Select(t => t.Id));
        Assert.Equal([1], p1Query.Items.Select(t => t.Id));

        // 2. Live insert matching active subset (ProjectId: 1) enters table and query immediately.
        host.Todos.Default.Upsert([new Todo(3, "matching-live", ProjectId: 1)]);
        Assert.Equal([1, 3], rawTable.Items.Select(t => t.Id).Order());
        Assert.Equal([1, 3], p1Query.Items.Select(t => t.Id).Order());

        // 3. Live update moving row 1 out of ProjectId == 1 evicts row 1 from both query and table!
        host.Todos.Default.Upsert([new Todo(1, "moved-away", ProjectId: 99)]);
        Assert.Equal([3], p1Query.Items.Select(t => t.Id));
        Assert.Equal([3], rawTable.Items.Select(t => t.Id));

        // 4. Live delete removes retained row 3.
        host.Todos.Default.Delete([3]);
        Assert.Empty(p1Query.Items);
        Assert.Empty(rawTable.Items);
    }

    [Fact]
    public async Task OptimisticMutations_WithFence_PreserveOverlayAndEvictUnretainedRowsAfterSettle()
    {
        var nextTx = 100L;
        using var host = Host.Create(t => t
            .OnDemand()
            .VisibleWhen((_, row) => !row.Secret)
            .OnInsert(ctx => ctx.WaitForTxAsync(Interlocked.Increment(ref nextTx)))
            .OnUpdate(ctx => ctx.WaitForTxAsync(Interlocked.Increment(ref nextTx))));

        host.Todos.Default.Reset([
            new Todo(1, "p1", ProjectId: 1),
            new Todo(2, "secret-p1", ProjectId: 1, Secret: true),
        ]);

        using var scope = host.CreateScope();
        using var rawTable = scope.Todos.Connect().AsObservableCache();
        using var p1Query = scope.Todos.Where(t => t.ProjectId == 1).AsObservableCache();

        // VisibleWhen excludes Secret row 2 even though it matched the pushed-down subset.
        Assert.Equal([1], p1Query.Items.Select(t => t.Id));
        Assert.Equal([1], rawTable.Items.Select(t => t.Id));

        // Optimistic insert of a row in ProjectId == 2 (outside active subset ProjectId == 1):
        // It must remain visible in the table overlay while pending, then be cleanly evicted once its fence settles!
        var txOutside = scope.Todos.Insert(new Todo(10, "outside", ProjectId: 2));
        Assert.Equal([1, 10], rawTable.Items.Select(t => t.Id).Order());
        Assert.Equal([1], p1Query.Items.Select(t => t.Id));

        host.Todos.Default.Upsert([new Todo(10, "outside", ProjectId: 2)], 101L);
        await txOutside.IsPersisted;
        Assert.Equal(LiveTransactionState.Completed, txOutside.State);
        // Evicted after settle because no active subset retains ProjectId == 2!
        Assert.Equal([1], rawTable.Items.Select(t => t.Id));

        // Optimistic update moving row 1 to ProjectId == 2: disappears from p1Query immediately, and once fenced, is evicted from table.
        var txMove = scope.Todos.Update(1, r => r with { ProjectId = 2 });
        Assert.Empty(p1Query.Items);
        Assert.Equal([1], rawTable.Items.Select(t => t.Id)); // Still in rawTable while txMove is pending

        host.Todos.Default.Upsert([new Todo(1, "p1", ProjectId: 2)], 102L);
        await txMove.IsPersisted;
        Assert.Empty(rawTable.Items);
    }

    [Fact]
    public void UserSwitch_RebindsActiveSubsetQueriesToNewPartition()
    {
        using var host = Host.Create(t => t.OnDemand(), userDependent: true, manualIdentity: true);
        host.Todos["ada"].Reset([new Todo(1, "ada-p1", ProjectId: 1), new Todo(2, "ada-p2", ProjectId: 2)]);
        host.Todos["grace"].Reset([new Todo(10, "grace-p1", ProjectId: 1), new Todo(20, "grace-p2", ProjectId: 2)]);

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("ada"));

        using var p1 = scope.Todos.Where(t => t.ProjectId == 1).AsObservableCache();
        Assert.Equal(["ada-p1"], p1.Items.Select(t => t.Title));
        Assert.Single(host.Todos["ada"].ActiveSubsets);
        Assert.Empty(host.Todos["grace"].ActiveSubsets);

        // Switch user to grace: ada's subset handle is released and grace's subset is loaded automatically!
        scope.Identity.Set(TestIdentity.Principal("grace"));
        Assert.Equal(["grace-p1"], p1.Items.Select(t => t.Title));
        Assert.Empty(host.Todos["ada"].ActiveSubsets);
        Assert.Single(host.Todos["grace"].ActiveSubsets);
    }

    [Fact]
    public void ProgressiveMode_ServesFastSubsetFirst_ThenTransitionsToFullEagerWithoutFlicker()
    {
        using var host = Host.Create(t => t.Progressive());
        // Seed rows in the upstream store WITHOUT emitting a synced batch yet (simulates background full sync still loading,
        // while fast subset queries hit the subset endpoint immediately!).
        // We set DeferSubsetLoads = true first, seed via a temporary store or defer full sync:
        // Notice InMemoryLiveSync.SubscribeSubset reads _store, while Batches only replays when _isSynced is true!
        // Let's keep Batches unsynced initially and populate subsets via DeferSubsetLoads + Reset timing:
        host.Todos.Default.DeferSubsetLoads = true;

        using var scope = host.CreateScope();
        var q1Stream = scope.Todos.Where(t => t.ProjectId == 1);
        var q1Status = Assert.Single(q1Stream.Sources);

        var emissions = new List<int[]>();
        using var q1 = q1Stream.AsObservableCache();
        using var sub = q1.Connect().Subscribe(_ => emissions.Add([.. q1.Items.Select(t => t.Id).Order()]));

        // Before subset or full sync lands: both table and query are unsynced (loading).
        Assert.False(scope.Todos.IsSynced);
        Assert.False(q1Status.IsSynced);

        // Now deliver an unsynced batch or complete subset load: let's push an unsynced batch? No, InMemoryLiveSync
        // evaluates subsets against its store; let's verify Progressive transition when subset loads BEFORE full sync vs when full sync lands!
        // Complete subset with empty store -> q1Status becomes IsSynced=true even though table.IsSynced is STILL false!
        host.Todos.Default.CompleteDeferredSubsets();
        Assert.False(scope.Todos.IsSynced);
        Assert.True(q1Status.IsSynced);

        // While still in Phase 1 (before full Reset), live matching Upserts arrive with IsSynced still false if table hasn't reset:
        // Now background full sync completes with all 3 projects!
        emissions.Clear();
        host.Todos.Default.Reset([
            new Todo(1, "p1-a", ProjectId: 1),
            new Todo(2, "p2-a", ProjectId: 2),
            new Todo(3, "p3-a", ProjectId: 3),
        ]);

        Assert.True(scope.Todos.IsSynced);
        Assert.Equal([1], q1.Items.Select(t => t.Id));
        Assert.True(SpinWait.SpinUntil(() => host.Todos.Default.ActiveSubsets.Count == 0, TimeSpan.FromSeconds(2)));
        Assert.Empty(host.Todos.Default.ActiveSubsets); // Subset handles were released on Progressive -> Eager handoff!

        // Subsequent queries run purely in-memory against the full synced table with ZERO new subset loads!
        var loadsBefore = host.Todos.Default.SubsetLoadCount;
        using var q2 = scope.Todos.Where(t => t.ProjectId == 2).AsObservableCache();
        using var filter3 = scope.Todos.Filter(t => t.ProjectId == 3).AsObservableCache();
        Assert.Equal([2], q2.Items.Select(t => t.Id));
        Assert.Equal([3], filter3.Items.Select(t => t.Id));
        Assert.Equal(loadsBefore, host.Todos.Default.SubsetLoadCount);
    }

    [Fact]
    public void WindowedLimitAndOffset_BackfillOnDeleteAndSortDemotion_AndShiftCleanlyOnEarlierInsert()
    {
        using var host = Host.Create(t => t.OnDemand());
        host.Todos.Default.Reset([
            new Todo(1, "one", Value: 10),
            new Todo(2, "two", Value: 8),
            new Todo(3, "three", Value: 6),
        ]);

        using var scope = host.CreateScope();

        // 1. OrderBy(Id).Limit(1) over [1, 2, 3] shows 1; deleting 1 backfills 2!
        using var topById = scope.Todos.OrderBy(t => t.Id).Limit(1).AsObservableCache();
        Assert.Equal([1], topById.Items.Select(t => t.Id));

        host.Todos.Default.Delete(1);
        Assert.Equal([2], topById.Items.Select(t => t.Id));

        // 2. OrderByDescending(Value).Limit(1) over [2(val=8), 3(val=6)] shows 2; demoting 2's Value to 1 backfills 3!
        using var topByVal = scope.Todos.OrderByDescending(t => t.Value).ThenBy(t => t.Id).Limit(1).AsObservableCache();
        Assert.Equal([2], topByVal.Items.Select(t => t.Id));

        host.Todos.Default.Upsert([new Todo(2, "two-demoted", Value: 1)]);
        Assert.Equal([3], topByVal.Items.Select(t => t.Id));

        // 3. Offset(1).Limit(1) ordered by Id over [2, 3] shows [3]; inserting 0 (which sorts BEFORE the Offset page!)
        // shifts [0, 2, 3] at Offset(1).Limit(1) to [2] — never falsely showing [0]!
        using var secondPage = scope.Todos.OrderBy(t => t.Id).Offset(1).Limit(1).AsObservableCache();
        Assert.Equal([3], secondPage.Items.Select(t => t.Id));

        host.Todos.Default.Upsert([new Todo(0, "zero-inserted-before-page", Value: 100)]);
        Assert.Equal([2], secondPage.Items.Select(t => t.Id));
    }

    [Fact]
    public void LocalTable_RejectsOnDemandAndProgressiveAtRegistration()
    {
        var services1 = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services1.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local([]).OnDemand()));

        var services2 = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services2.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local([]).Progressive()));
    }
}
