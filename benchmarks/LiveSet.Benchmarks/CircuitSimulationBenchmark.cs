using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using LiveSet.Blazor;
using LiveSet.Fetch;
using LiveSet.Testing;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Benchmarks;

public sealed record CircuitMemoryAndJoinResult(
    int CircuitCount,
    int PublicRowCount,
    int UserRowsPerCircuit,
    double SharedRowPayloadBytes,
    double SharedFetchSyncOverheadBytes,
    double SharedUpstreamTotalBytes,
    double PerCircuitLiveTableBytes,
    double PerCircuitSelectiveStaticQueryBytes,
    double PerCircuitSelectiveReactiveQueryBytes,
    double PerCircuitUnselectiveStaticQueryBytes,
    double PerCircuitUnselectiveLimited50QueryBytes,
    double PerCircuitPartitionedUserTableAndQueryBytes,
    double FullCircuitSelectivePlusUserBytes,
    double FullCircuitUnselectivePlusUserBytes,
    double LateJoinSelectiveMedianMs,
    double LateJoinSelectiveP95Ms,
    double LateJoinSelectiveAllocBytes,
    double LateJoinUnselectiveMedianMs,
    double LateJoinUnselectiveP95Ms,
    double LateJoinUnselectiveAllocBytes,
    double FetchResetPoll1ChangeMedianMs,
    double FetchResetPoll1ChangeAllocBytes);

public sealed record BatchFanOutCaseResult(
    string Mode,
    int BatchSize,
    double MedianMs,
    double P95Ms,
    double TotalAllocBytes,
    double PerCircuitAllocBytes);

public sealed record BatchFanOutResult(
    int CircuitCount,
    int PublicRowCount,
    IReadOnlyList<BatchFanOutCaseResult> Cases);

public static class CircuitSimulationBenchmark
{
    public static async Task<CircuitMemoryAndJoinResult> RunMemoryAndLateJoinAsync(
        int circuitCount,
        int publicRowCount,
        int userRowsPerCircuit = 200,
        bool measureLimitedUnselective = true,
        bool measureFullTableDownstreamAcrossAllCircuits = true)
    {
        await WarmupFetchPipelineAsync().ConfigureAwait(false);

        var beforeDatasetBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
        var publicRows = DatasetGenerator.CreatePublicRows(publicRowCount);
        var bucketCount = DatasetGenerator.GetBucketCount(publicRowCount);
        var afterDatasetBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
        var sharedRowPayloadBytes = Math.Max(0, afterDatasetBytes - beforeDatasetBytes);

        // Pre-index user IDs -> deterministic user index for partitioned per-user Fetch table.
        var userIndexById = new Dictionary<string, int>(circuitCount + 16, StringComparer.Ordinal);
        for (var i = 0; i < circuitCount + 16; i++)
        {
            userIndexById[$"user-{i}"] = i;
        }

        var services = new ServiceCollection();
        services.AddScoped<CircuitAuthenticationStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(sp => sp.GetRequiredService<CircuitAuthenticationStateProvider>());
        services.AddLiveSet()
            .AddBlazor()
            .AddTable<PublicWorkItem, Guid>(
                static r => r.Id,
                t => t.Fetch(
                        (_, _) => Task.FromResult<IEnumerable<PublicWorkItem>>(publicRows),
                        refetchAfterMutations: false)
                    .Public()
                    .FenceTimeout(TimeSpan.FromMinutes(2)))
            .AddTable<UserNotification, Guid>(
                static n => n.Id,
                t => t.Fetch(
                    (req, _) =>
                    {
                        var userId = req.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";
                        var idx = userIndexById.GetValueOrDefault(userId, 0);
                        IEnumerable<UserNotification> rows = DatasetGenerator.CreateUserNotifications(userId, idx, userRowsPerCircuit);
                        return Task.FromResult(rows);
                    },
                    refetchAfterMutations: false));

        await using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        // Stage 0: ServiceProvider + dataset baseline before any circuit or source attaches.
        var stage0Bytes = BenchmarkHelpers.MeasureLiveHeapBytes();

        var scopes = new AsyncServiceScope[circuitCount];
        var publicTables = new ILiveTable<PublicWorkItem, Guid>[circuitCount];
        var userTables = new ILiveTable<UserNotification, Guid>[circuitCount];
        var statusHolds = new IDisposable[circuitCount];

        // Stage 1: Attach circuit 0 so the shared FetchLiveSync + LiveSourceSharing.ByKey initializes and caches its 1x snapshot.
        scopes[0] = scopeFactory.CreateAsyncScope();
        scopes[0].ServiceProvider.GetRequiredService<CircuitAuthenticationStateProvider>().SetAuthenticatedUser("user-0");
        publicTables[0] = scopes[0].ServiceProvider.GetRequiredService<ILiveTable<PublicWorkItem, Guid>>();
        userTables[0] = scopes[0].ServiceProvider.GetRequiredService<ILiveTable<UserNotification, Guid>>();
        statusHolds[0] = publicTables[0].IsSyncedChanged.Subscribe(NoOpObserver<bool>.Instance);
        await BenchmarkHelpers.WaitUntilSyncedAsync(publicTables[0]).ConfigureAwait(false);

        var stage1Bytes = BenchmarkHelpers.MeasureLiveHeapBytes();

        var sweepInterval = publicRowCount >= 100_000 ? 10 : 50;

        // Stage 2: Attach remaining N - 1 circuits (minimal status observer holding LiveTable attachment; 0 query pipelines).
        for (var i = 1; i < circuitCount; i++)
        {
            scopes[i] = scopeFactory.CreateAsyncScope();
            scopes[i].ServiceProvider.GetRequiredService<CircuitAuthenticationStateProvider>().SetAuthenticatedUser($"user-{i}");
            publicTables[i] = scopes[i].ServiceProvider.GetRequiredService<ILiveTable<PublicWorkItem, Guid>>();
            userTables[i] = scopes[i].ServiceProvider.GetRequiredService<ILiveTable<UserNotification, Guid>>();
            statusHolds[i] = publicTables[i].IsSyncedChanged.Subscribe(NoOpObserver<bool>.Instance);
            await BenchmarkHelpers.WaitUntilSyncedAsync(publicTables[i]).ConfigureAwait(false);

            if ((i + 1) % sweepInterval == 0)
            {
                BenchmarkHelpers.SweepTransientGarbage();
            }
        }

        var stage2Bytes = BenchmarkHelpers.MeasureLiveHeapBytes();
        var perCircuitLiveTableBytes = (double)(stage2Bytes - stage1Bytes) / Math.Max(1, circuitCount - 1);
        var sharedFetchSyncOverheadBytes = Math.Max(0, (stage1Bytes - stage0Bytes) - perCircuitLiveTableBytes);
        var sharedUpstreamTotalBytes = sharedRowPayloadBytes + sharedFetchSyncOverheadBytes;

        // Stage 3a: Downstream selective static query (~50 rows, ordered LiveBinder + materialized .Items).
        var binders = new LiveBinder[circuitCount];
        var queries = new LiveQuery<PublicWorkItem>[circuitCount];
        var dirtyFlags = new bool[circuitCount];
        for (var i = 0; i < circuitCount; i++)
        {
            var circuitIdx = i;
            var bucket = i % bucketCount;
            var table = publicTables[i];
            var binder = new LiveBinder(
                static action =>
                {
                    action();
                    return Task.CompletedTask;
                },
                () => dirtyFlags[circuitIdx] = true);
            var query = binder.UseLiveQuery(
                () => table.Where(r => r.BucketId == bucket),
                order: PublicWorkItem.Order,
                key: "public-selective");
            if (query.Items.Count != DatasetGenerator.TargetSelectiveRows)
            {
                throw new InvalidOperationException($"Expected {DatasetGenerator.TargetSelectiveRows} rows, got {query.Items.Count}.");
            }

            binders[i] = binder;
            queries[i] = query;
        }

        var stage3aBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
        var perCircuitSelectiveStaticQueryBytes = Math.Max(0, (double)(stage3aBytes - stage2Bytes) / circuitCount);

        // Suite D (Selective): Late-circuit (N + 1) join latency & allocations while all N circuits are active.
        var (lateSelMedianMs, lateSelP95Ms, lateSelAllocBytes) = await MeasureLateCircuitJoinAsync(
            scopeFactory,
            circuitCount,
            selective: true,
            bucketCount).ConfigureAwait(false);

        // Full-reset poll fan-out on .Fetch().Public() (RefreshAsync with 1 mutated row across all N circuits).
        var (fetchResetMedianMs, fetchResetAllocBytes) = await MeasureFetchResetPollAsync(
            publicRows,
            publicTables,
            queries,
            dirtyFlags).ConfigureAwait(false);

        // Dispose Stage 3a binders (statusHolds keep LiveTables attached).
        for (var i = 0; i < circuitCount; i++)
        {
            binders[i].Dispose();
            binders[i] = null!;
            queries[i] = null!;
        }

        var baseAfter3aDispose = BenchmarkHelpers.MeasureLiveHeapBytes();

        double perCircuitSelectiveReactiveQueryBytes = 0;
        double perCircuitUnselectiveLimited50Bytes = 0;
        double perCircuitUnselectiveStaticQueryBytes = 0;

        if (measureFullTableDownstreamAcrossAllCircuits)
        {
            // Stage 3b: Downstream selective reactive query using Where(ReactiveVar) (~50 rows, ordered LiveBinder + .Items).
            var reactiveVars = new ReactiveVar<int>[circuitCount];
            for (var i = 0; i < circuitCount; i++)
            {
                var bucketVar = new ReactiveVar<int>(i % bucketCount);
                var table = publicTables[i];
                var binder = new LiveBinder(
                    static action =>
                    {
                        action();
                        return Task.CompletedTask;
                    },
                    static () => { });
                var query = binder.UseLiveQuery(
                    () => table.Where(bucketVar, static (r, b) => r.BucketId == b),
                    order: PublicWorkItem.Order,
                    key: "public-reactive");
                _ = query.Items;
                reactiveVars[i] = bucketVar;
                binders[i] = binder;
                queries[i] = query;

                if ((i + 1) % sweepInterval == 0)
                {
                    BenchmarkHelpers.SweepTransientGarbage();
                }
            }

            var stage3bBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
            perCircuitSelectiveReactiveQueryBytes = Math.Max(0, (double)(stage3bBytes - baseAfter3aDispose) / circuitCount);

            for (var i = 0; i < circuitCount; i++)
            {
                binders[i].Dispose();
                reactiveVars[i].Dispose();
                binders[i] = null!;
                reactiveVars[i] = null!;
                queries[i] = null!;
            }

            var baseAfter3bDispose = BenchmarkHelpers.MeasureLiveHeapBytes();

            // Stage 3d (optional): Unselective filter (~90% matching upstream) WITH limit: 50.
            if (measureLimitedUnselective)
            {
                for (var i = 0; i < circuitCount; i++)
                {
                    var table = publicTables[i];
                    var binder = new LiveBinder(
                        static action =>
                        {
                            action();
                            return Task.CompletedTask;
                        },
                        static () => { });
                    var query = binder.UseLiveQuery(
                        () => table.Where(static r => r.Status != WorkItemStatus.Archived),
                        order: PublicWorkItem.Order,
                        limit: 50,
                        key: "public-unselective-limit50");
                    _ = query.Items;
                    binders[i] = binder;
                    queries[i] = query;

                    if ((i + 1) % sweepInterval == 0)
                    {
                        BenchmarkHelpers.SweepTransientGarbage();
                    }
                }

                var stage3dBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
                perCircuitUnselectiveLimited50Bytes = Math.Max(0, (double)(stage3dBytes - baseAfter3bDispose) / circuitCount);

                for (var i = 0; i < circuitCount; i++)
                {
                    binders[i].Dispose();
                    binders[i] = null!;
                    queries[i] = null!;
                }
            }

            var baseBefore3c = BenchmarkHelpers.MeasureLiveHeapBytes();

            // Stage 3c: Downstream unselective static query (~90% of rows, ordered LiveBinder + materialized .Items).
            for (var i = 0; i < circuitCount; i++)
            {
                var table = publicTables[i];
                var binder = new LiveBinder(
                    static action =>
                    {
                        action();
                        return Task.CompletedTask;
                    },
                    static () => { });
                var query = binder.UseLiveQuery(
                    () => table.Where(static r => r.Status != WorkItemStatus.Archived),
                    order: PublicWorkItem.Order,
                    key: "public-unselective");
                _ = query.Items;
                binders[i] = binder;
                queries[i] = query;

                if ((i + 1) % sweepInterval == 0)
                {
                    BenchmarkHelpers.SweepTransientGarbage();
                }
            }

            var stage3cBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
            perCircuitUnselectiveStaticQueryBytes = Math.Max(0, (double)(stage3cBytes - baseBefore3c) / circuitCount);

            for (var i = 0; i < circuitCount; i++)
            {
                binders[i].Dispose();
                binders[i] = null!;
                queries[i] = null!;
            }
        }

        // Suite D (Unselective): Late-circuit (N + 1) join latency & allocations for unselective query (1 extra circuit = ~30 MiB).
        var (lateUnselMedianMs, lateUnselP95Ms, lateUnselAllocBytes) = await MeasureLateCircuitJoinAsync(
            scopeFactory,
            circuitCount,
            selective: false,
            bucketCount).ConfigureAwait(false);

        // Stage 4: Full Blazor Server circuit = Selective Public Query (~50 rows) + Per-User Partitioned Fetch Table (200 rows/user).
        for (var i = 0; i < circuitCount; i++)
        {
            var bucket = i % bucketCount;
            var pubTable = publicTables[i];
            var binder = new LiveBinder(
                static action =>
                {
                    action();
                    return Task.CompletedTask;
                },
                static () => { });
            var pubQuery = binder.UseLiveQuery(
                () => pubTable.Where(r => r.BucketId == bucket),
                order: PublicWorkItem.Order,
                key: "public-selective-final");
            _ = pubQuery.Items;
            binders[i] = binder;
            queries[i] = pubQuery;
        }

        var baseBeforeUserTableBytes = BenchmarkHelpers.MeasureLiveHeapBytes();
        var userQueries = new LiveQuery<UserNotification>[circuitCount];
        for (var i = 0; i < circuitCount; i++)
        {
            var uQuery = binders[i].UseLiveQuery(
                userTables[i],
                order: UserNotification.Order,
                key: "user-notifications");
            await BenchmarkHelpers.WaitUntilSyncedAsync(userTables[i]).ConfigureAwait(false);
            if (uQuery.Items.Count != userRowsPerCircuit)
            {
                throw new InvalidOperationException($"Expected {userRowsPerCircuit} user notifications, got {uQuery.Items.Count}.");
            }

            userQueries[i] = uQuery;
            if ((i + 1) % sweepInterval == 0)
            {
                BenchmarkHelpers.SweepTransientGarbage();
            }
        }

        var stage4Bytes = BenchmarkHelpers.MeasureLiveHeapBytes();
        var perCircuitUserTableAndQueryBytes = Math.Max(0, (double)(stage4Bytes - baseBeforeUserTableBytes) / circuitCount);
        var fullCircuitSelectivePlusUserBytes = perCircuitLiveTableBytes + perCircuitSelectiveStaticQueryBytes + perCircuitUserTableAndQueryBytes;
        var fullCircuitUnselectivePlusUserBytes = perCircuitLiveTableBytes + perCircuitUnselectiveStaticQueryBytes + perCircuitUserTableAndQueryBytes;

        GC.KeepAlive(publicRows);
        GC.KeepAlive(scopes);
        GC.KeepAlive(publicTables);
        GC.KeepAlive(userTables);
        GC.KeepAlive(statusHolds);
        GC.KeepAlive(binders);
        GC.KeepAlive(queries);
        GC.KeepAlive(userQueries);

        for (var i = 0; i < circuitCount; i++)
        {
            binders[i].Dispose();
            statusHolds[i].Dispose();
            await scopes[i].DisposeAsync().ConfigureAwait(false);
        }

        return new CircuitMemoryAndJoinResult(
            CircuitCount: circuitCount,
            PublicRowCount: publicRowCount,
            UserRowsPerCircuit: userRowsPerCircuit,
            SharedRowPayloadBytes: sharedRowPayloadBytes,
            SharedFetchSyncOverheadBytes: sharedFetchSyncOverheadBytes,
            SharedUpstreamTotalBytes: sharedUpstreamTotalBytes,
            PerCircuitLiveTableBytes: perCircuitLiveTableBytes,
            PerCircuitSelectiveStaticQueryBytes: perCircuitSelectiveStaticQueryBytes,
            PerCircuitSelectiveReactiveQueryBytes: perCircuitSelectiveReactiveQueryBytes,
            PerCircuitUnselectiveStaticQueryBytes: perCircuitUnselectiveStaticQueryBytes,
            PerCircuitUnselectiveLimited50QueryBytes: perCircuitUnselectiveLimited50Bytes,
            PerCircuitPartitionedUserTableAndQueryBytes: perCircuitUserTableAndQueryBytes,
            FullCircuitSelectivePlusUserBytes: fullCircuitSelectivePlusUserBytes,
            FullCircuitUnselectivePlusUserBytes: fullCircuitUnselectivePlusUserBytes,
            LateJoinSelectiveMedianMs: lateSelMedianMs,
            LateJoinSelectiveP95Ms: lateSelP95Ms,
            LateJoinSelectiveAllocBytes: lateSelAllocBytes,
            LateJoinUnselectiveMedianMs: lateUnselMedianMs,
            LateJoinUnselectiveP95Ms: lateUnselP95Ms,
            LateJoinUnselectiveAllocBytes: lateUnselAllocBytes,
            FetchResetPoll1ChangeMedianMs: fetchResetMedianMs,
            FetchResetPoll1ChangeAllocBytes: fetchResetAllocBytes);
    }

    /// <summary>
    /// Measures CPU time and managed allocations for applying 1 incremental <see cref="SyncBatch{TRow, TKey}"/>
    /// (<c>IsReset: false</c>, 1 upserted row and 50 upserted rows) fanned out through <see cref="LiveSourceSharing.ByKey{TRow, TKey}"/>
    /// across all <paramref name="circuitCount"/> circuits.
    /// </summary>
    public static async Task<BatchFanOutResult> RunIncrementalBatchFanOutAsync(
        int circuitCount,
        int publicRowCount,
        bool includeUnselectiveAllCircuits = true)
    {
        WarmupPushPipeline();

        var sweepInterval = publicRowCount >= 100_000 ? 10 : 50;

        var dataset = DatasetGenerator.CreatePublicRows(publicRowCount);
        var bucketCount = DatasetGenerator.GetBucketCount(publicRowCount);
        var innerPush = new InMemoryLiveSource<PublicWorkItem, Guid>(static r => r.Id);
        innerPush.Default.Reset(dataset, isSynced: true);
        var sharing = LiveSourceSharing.ByKey<PublicWorkItem, Guid>();
        var sharedFactory = sharing.Share(innerPush);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddBlazor()
            .AddTable<PublicWorkItem, Guid>(static r => r.Id, t => t.Source(_ => sharedFactory));

        await using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var scopes = new AsyncServiceScope[circuitCount];
        var tables = new ILiveTable<PublicWorkItem, Guid>[circuitCount];
        var holds = new IDisposable[circuitCount];
        for (var i = 0; i < circuitCount; i++)
        {
            scopes[i] = scopeFactory.CreateAsyncScope();
            tables[i] = scopes[i].ServiceProvider.GetRequiredService<ILiveTable<PublicWorkItem, Guid>>();
            holds[i] = tables[i].IsSyncedChanged.Subscribe(NoOpObserver<bool>.Instance);
            if (!tables[i].IsSynced)
            {
                await BenchmarkHelpers.WaitUntilSyncedAsync(tables[i]).ConfigureAwait(false);
            }

            if ((i + 1) % sweepInterval == 0)
            {
                BenchmarkHelpers.SweepTransientGarbage();
            }
        }

        _ = BenchmarkHelpers.MeasureLiveHeapBytes();
        var results = new List<BatchFanOutCaseResult>(8);
        var versionCounter = 10_000_000;

        // Mode 1: LiveTable attached only (no downstream query).
        results.Add(MeasureIncrementalFanOutCase(
            "LiveTable only",
            batchSize: 1,
            trials: 15,
            dataset,
            innerPush,
            tables,
            queries: null,
            dirtyCircuits: null,
            materializeDirtyItems: false,
            ref versionCounter));

        results.Add(MeasureIncrementalFanOutCase(
            "LiveTable only",
            batchSize: 50,
            trials: 15,
            dataset,
            innerPush,
            tables,
            queries: null,
            dirtyCircuits: null,
            materializeDirtyItems: false,
            ref versionCounter));

        // Mode 2: LiveTable + Selective Static LiveBinder Query (~50 rows, materializing .Items on dirty circuits).
        var binders = new LiveBinder[circuitCount];
        var queries = new LiveQuery<PublicWorkItem>[circuitCount];
        var dirtyList = new List<int>(circuitCount);
        var dirtySet = new bool[circuitCount];
        for (var i = 0; i < circuitCount; i++)
        {
            var circuitIdx = i;
            var bucket = i % bucketCount;
            var table = tables[i];
            var binder = new LiveBinder(
                static action =>
                {
                    action();
                    return Task.CompletedTask;
                },
                () =>
                {
                    if (!dirtySet[circuitIdx])
                    {
                        dirtySet[circuitIdx] = true;
                        dirtyList.Add(circuitIdx);
                    }
                });
            var q = binder.UseLiveQuery(
                () => table.Where(r => r.BucketId == bucket),
                order: PublicWorkItem.Order,
                key: "fanout-selective");
            _ = q.Items;
            binders[i] = binder;
            queries[i] = q;
        }

        dirtyList.Clear();
        Array.Clear(dirtySet);

        results.Add(MeasureIncrementalFanOutCase(
            "Selective query (~50 rows, render .Items)",
            batchSize: 1,
            trials: 15,
            dataset,
            innerPush,
            tables,
            queries,
            (dirtyList, dirtySet),
            materializeDirtyItems: true,
            ref versionCounter));

        results.Add(MeasureIncrementalFanOutCase(
            "Selective query (~50 rows, render .Items)",
            batchSize: 50,
            trials: 15,
            dataset,
            innerPush,
            tables,
            queries,
            (dirtyList, dirtySet),
            materializeDirtyItems: true,
            ref versionCounter));

        for (var i = 0; i < circuitCount; i++)
        {
            binders[i].Dispose();
            binders[i] = null!;
            queries[i] = null!;
        }

        if (includeUnselectiveAllCircuits)
        {
            _ = BenchmarkHelpers.MeasureLiveHeapBytes();

            // Mode 3: LiveTable + Unselective Static LiveBinder Query (~90% rows).
            for (var i = 0; i < circuitCount; i++)
            {
                var circuitIdx = i;
                var table = tables[i];
                var binder = new LiveBinder(
                    static action =>
                    {
                        action();
                        return Task.CompletedTask;
                    },
                    () =>
                    {
                        if (!dirtySet[circuitIdx])
                        {
                            dirtySet[circuitIdx] = true;
                            dirtyList.Add(circuitIdx);
                        }
                    });
                var q = binder.UseLiveQuery(
                    () => table.Where(static r => r.Status != WorkItemStatus.Archived),
                    order: PublicWorkItem.Order,
                    key: "fanout-unselective");
                _ = q.Items;
                binders[i] = binder;
                queries[i] = q;

                if ((i + 1) % sweepInterval == 0)
                {
                    BenchmarkHelpers.SweepTransientGarbage();
                }
            }

            dirtyList.Clear();
            Array.Clear(dirtySet);
            _ = BenchmarkHelpers.MeasureLiveHeapBytes();

            results.Add(MeasureIncrementalFanOutCase(
                "Unselective query (~90% rows, coalesced invalidate)",
                batchSize: 1,
                trials: 11,
                dataset,
                innerPush,
                tables,
                queries,
                (dirtyList, dirtySet),
                materializeDirtyItems: false,
                ref versionCounter));

            results.Add(MeasureIncrementalFanOutCase(
                "Unselective query (~90% rows, coalesced invalidate)",
                batchSize: 50,
                trials: 11,
                dataset,
                innerPush,
                tables,
                queries,
                (dirtyList, dirtySet),
                materializeDirtyItems: false,
                ref versionCounter));

            var eagerTrials = (circuitCount >= 500 && publicRowCount >= 100_000) ? 5 : 9;
            results.Add(MeasureIncrementalFanOutCase(
                "Unselective query (~90% rows, eager render .Items)",
                batchSize: 1,
                trials: eagerTrials,
                dataset,
                innerPush,
                tables,
                queries,
                (dirtyList, dirtySet),
                materializeDirtyItems: true,
                ref versionCounter));

            results.Add(MeasureIncrementalFanOutCase(
                "Unselective query (~90% rows, eager render .Items)",
                batchSize: 50,
                trials: eagerTrials,
                dataset,
                innerPush,
                tables,
                queries,
                (dirtyList, dirtySet),
                materializeDirtyItems: true,
                ref versionCounter));

            for (var i = 0; i < circuitCount; i++)
            {
                binders[i].Dispose();
            }
        }

        for (var i = 0; i < circuitCount; i++)
        {
            holds[i].Dispose();
            await scopes[i].DisposeAsync().ConfigureAwait(false);
        }

        return new BatchFanOutResult(circuitCount, publicRowCount, results);
    }

    private static BatchFanOutCaseResult MeasureIncrementalFanOutCase(
        string mode,
        int batchSize,
        int trials,
        PublicWorkItem[] dataset,
        InMemoryLiveSource<PublicWorkItem, Guid> innerPush,
        ILiveTable<PublicWorkItem, Guid>[] tables,
        LiveQuery<PublicWorkItem>[]? queries,
        (List<int> List, bool[] Flags)? dirtyCircuits,
        bool materializeDirtyItems,
        ref int versionCounter)
    {
        var warmupCount = Math.Min(4, trials);
        var batchBuffer = new PublicWorkItem[batchSize];
        var baseTime = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        void PrepareBatch(int seqSeed)
        {
            // Pick active (non-Archived) rows across distinct buckets so both selective and unselective queries see changes.
            for (var b = 0; b < batchSize; b++)
            {
                var candidateIdx = ((b * 53) + 1) % dataset.Length;
                if (dataset[candidateIdx].Status == WorkItemStatus.Archived)
                {
                    candidateIdx = (candidateIdx + 1) % dataset.Length;
                }

                var orig = dataset[candidateIdx];
                batchBuffer[b] = orig with
                {
                    SequenceNumber = seqSeed + b,
                    UpdatedAt = baseTime.AddSeconds(seqSeed + b),
                };
            }
        }

        for (var w = 0; w < warmupCount; w++)
        {
            versionCounter += 100;
            PrepareBatch(versionCounter);
            if (dirtyCircuits is { } dc)
            {
                dc.List.Clear();
                Array.Clear(dc.Flags);
            }

            innerPush.Default.Upsert(batchBuffer);
            VerifyAllScopesApplied(tables, batchBuffer[0].Id, batchBuffer[0].SequenceNumber);
            if (materializeDirtyItems && queries is not null && dirtyCircuits is { } dcAfter)
            {
                foreach (var c in dcAfter.List)
                {
                    _ = queries[c].Items;
                }
            }
        }

        var elapsedMs = new double[trials];
        var allocBytes = new double[trials];

        for (var t = 0; t < trials; t++)
        {
            versionCounter += 100;
            PrepareBatch(versionCounter);
            if (dirtyCircuits is { } dc)
            {
                dc.List.Clear();
                Array.Clear(dc.Flags);
            }

            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();

            innerPush.Default.Upsert(batchBuffer);
            VerifyAllScopesApplied(tables, batchBuffer[0].Id, batchBuffer[0].SequenceNumber);

            if (materializeDirtyItems && queries is not null && dirtyCircuits is { } dcAfter)
            {
                foreach (var c in dcAfter.List)
                {
                    _ = queries[c].Items;
                }
            }

            var elapsed = Stopwatch.GetElapsedTime(t0);
            var alloc1 = GC.GetTotalAllocatedBytes(precise: true);

            elapsedMs[t] = elapsed.TotalMilliseconds;
            allocBytes[t] = alloc1 - alloc0;
        }

        var medianAlloc = BenchmarkHelpers.Median(allocBytes);
        return new BatchFanOutCaseResult(
            Mode: mode,
            BatchSize: batchSize,
            MedianMs: BenchmarkHelpers.Median(elapsedMs),
            P95Ms: BenchmarkHelpers.Percentile(elapsedMs, 95),
            TotalAllocBytes: medianAlloc,
            PerCircuitAllocBytes: medianAlloc / tables.Length);
    }

    private static void VerifyAllScopesApplied(
        ILiveTable<PublicWorkItem, Guid>[] tables,
        Guid key,
        int expectedSequence)
    {
        for (var i = 0; i < tables.Length; i++)
        {
            var lookedUp = tables[i].Lookup(key);
            if (!lookedUp.HasValue || lookedUp.Value.SequenceNumber != expectedSequence)
            {
                SpinWaitForScope(tables[i], key, expectedSequence);
            }
        }
    }

    private static void SpinWaitForScope(ILiveTable<PublicWorkItem, Guid> table, Guid key, int expectedSequence)
    {
        var sw = Stopwatch.StartNew();
        var spinner = default(SpinWait);
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            var lookedUp = table.Lookup(key);
            if (lookedUp.HasValue && lookedUp.Value.SequenceNumber == expectedSequence)
            {
                return;
            }

            spinner.SpinOnce();
        }

        throw new TimeoutException("Timed out waiting for scope gate to apply incremental batch.");
    }

    private static async Task<(double MedianMs, double P95Ms, double AllocBytes)> MeasureLateCircuitJoinAsync(
        IServiceScopeFactory scopeFactory,
        int circuitIndexBase,
        bool selective,
        int bucketCount)
    {
        const int warmupTrials = 2;
        var measuredTrials = selective ? 9 : 7;

        for (var w = 0; w < warmupTrials; w++)
        {
            await ExecuteSingleLateJoinAsync(scopeFactory, circuitIndexBase + w + 1, selective, bucketCount).ConfigureAwait(false);
        }

        var ms = new double[measuredTrials];
        var allocs = new double[measuredTrials];
        for (var t = 0; t < measuredTrials; t++)
        {
            var (elapsed, allocated) = await ExecuteSingleLateJoinAsync(
                scopeFactory,
                circuitIndexBase + 100 + t,
                selective,
                bucketCount).ConfigureAwait(false);
            ms[t] = elapsed;
            allocs[t] = allocated;
        }

        return (BenchmarkHelpers.Median(ms), BenchmarkHelpers.Percentile(ms, 95), BenchmarkHelpers.Median(allocs));
    }

    private static async Task<(double ElapsedMs, long AllocatedBytes)> ExecuteSingleLateJoinAsync(
        IServiceScopeFactory scopeFactory,
        int joinerIndex,
        bool selective,
        int bucketCount)
    {
        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        var t0 = Stopwatch.GetTimestamp();

        var scope = scopeFactory.CreateAsyncScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<CircuitAuthenticationStateProvider>()
                .SetAuthenticatedUser($"late-user-{joinerIndex}");
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<PublicWorkItem, Guid>>();
            using var binder = new LiveBinder(
                static action =>
                {
                    action();
                    return Task.CompletedTask;
                },
                static () => { });

            var bucket = joinerIndex % bucketCount;
            var query = selective
                ? binder.UseLiveQuery(
                    () => table.Where(r => r.BucketId == bucket),
                    order: PublicWorkItem.Order,
                    key: "late-selective")
                : binder.UseLiveQuery(
                    () => table.Where(static r => r.Status != WorkItemStatus.Archived),
                    order: PublicWorkItem.Order,
                    key: "late-unselective");

            if (!table.IsSynced || query.IsLoading)
            {
                await query.WaitForLoadAsync().ConfigureAwait(false);
            }

            var items = query.Items;
            if (items.Count == 0)
            {
                throw new InvalidOperationException("Late-joining circuit materialized 0 items.");
            }

            var elapsed = Stopwatch.GetElapsedTime(t0);
            var alloc1 = GC.GetTotalAllocatedBytes(precise: true);
            return (elapsed.TotalMilliseconds, alloc1 - alloc0);
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<(double MedianMs, double AllocBytes)> MeasureFetchResetPollAsync(
        PublicWorkItem[] backingRows,
        ILiveTable<PublicWorkItem, Guid>[] tables,
        LiveQuery<PublicWorkItem>[] queries,
        bool[] dirtyFlags)
    {
        var orig0 = backingRows[1];
        var heavyReset = (long)tables.Length * backingRows.Length >= 10_000_000L;
        if (!heavyReset)
        {
            // Warmup 1 full-reset RefreshAsync poll on smaller cells (large cells already warmed Attachment.Apply N times).
            backingRows[1] = orig0 with { SequenceNumber = orig0.SequenceNumber + 50_000_000 };
            await tables[0].RefreshAsync().ConfigureAwait(false);
            VerifyAllScopesApplied(tables, backingRows[1].Id, backingRows[1].SequenceNumber);
            Array.Clear(dirtyFlags);
        }

        var trials = heavyReset ? 1 : 3;
        var ms = new double[trials];
        var alloc = new double[trials];

        for (var t = 0; t < trials; t++)
        {
            Array.Clear(dirtyFlags);
            var cur = backingRows[1];
            var nextSeq = cur.SequenceNumber + 1;
            backingRows[1] = cur with { SequenceNumber = nextSeq };

            var a0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();

            await tables[0].RefreshAsync().ConfigureAwait(false);
            VerifyAllScopesApplied(tables, backingRows[1].Id, nextSeq);
            for (var c = 0; c < dirtyFlags.Length; c++)
            {
                if (dirtyFlags[c])
                {
                    _ = queries[c].Items;
                }
            }

            var elapsed = Stopwatch.GetElapsedTime(t0);
            var a1 = GC.GetTotalAllocatedBytes(precise: true);
            ms[t] = elapsed.TotalMilliseconds;
            alloc[t] = a1 - a0;
        }

        backingRows[1] = orig0;
        return (BenchmarkHelpers.Median(ms), BenchmarkHelpers.Median(alloc));
    }

    private static async Task WarmupFetchPipelineAsync()
    {
        var rows = DatasetGenerator.CreatePublicRows(150);
        var services = new ServiceCollection();
        services.AddScoped<CircuitAuthenticationStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(sp => sp.GetRequiredService<CircuitAuthenticationStateProvider>());
        services.AddLiveSet()
            .AddBlazor()
            .AddTable<PublicWorkItem, Guid>(
                static r => r.Id,
                t => t.Fetch((_, _) => Task.FromResult<IEnumerable<PublicWorkItem>>(rows), refetchAfterMutations: false).Public())
            .AddTable<UserNotification, Guid>(
                static n => n.Id,
                t => t.Fetch((_, _) => Task.FromResult<IEnumerable<UserNotification>>(DatasetGenerator.CreateUserNotifications("u0", 0, 10)), refetchAfterMutations: false));

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CircuitAuthenticationStateProvider>().SetAuthenticatedUser("u0");
        var pub = scope.ServiceProvider.GetRequiredService<ILiveTable<PublicWorkItem, Guid>>();
        var usr = scope.ServiceProvider.GetRequiredService<ILiveTable<UserNotification, Guid>>();
        using var hold = pub.IsSyncedChanged.Subscribe(NoOpObserver<bool>.Instance);
        using var rv = new ReactiveVar<int>(0);
        using var binder = new LiveBinder(static a => { a(); return Task.CompletedTask; }, static () => { });
        var q1 = binder.UseLiveQuery(() => pub.Where(static r => r.BucketId == 0), order: PublicWorkItem.Order, key: "w1");
        var q2 = binder.UseLiveQuery(() => pub.Where(rv, static (r, b) => r.BucketId == b), order: PublicWorkItem.Order, key: "w2");
        var q3 = binder.UseLiveQuery(usr, order: UserNotification.Order, key: "w3");
        await BenchmarkHelpers.WaitUntilSyncedAsync(pub).ConfigureAwait(false);
        await BenchmarkHelpers.WaitUntilSyncedAsync(usr).ConfigureAwait(false);
        _ = q1.Items;
        _ = q2.Items;
        _ = q3.Items;
        await pub.RefreshAsync().ConfigureAwait(false);
    }

    private static void WarmupPushPipeline()
    {
        var rows = DatasetGenerator.CreatePublicRows(150);
        var inner = new InMemoryLiveSource<PublicWorkItem, Guid>(static r => r.Id);
        inner.Default.Reset(rows, isSynced: true);
        var shared = LiveSourceSharing.ByKey<PublicWorkItem, Guid>().Share(inner);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddBlazor()
            .AddTable<PublicWorkItem, Guid>(static r => r.Id, t => t.Source(_ => shared));
        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<PublicWorkItem, Guid>>();
        using var binder = new LiveBinder(static a => { a(); return Task.CompletedTask; }, static () => { });
        var q = binder.UseLiveQuery(() => table.Where(static r => r.BucketId == 0), order: PublicWorkItem.Order, key: "wp");
        _ = q.Items;
        inner.Default.Upsert(rows[0] with { SequenceNumber = 999 });
        _ = q.Items;
    }

    public static string SerializeMemoryJson(CircuitMemoryAndJoinResult result) =>
        JsonSerializer.Serialize(result);

    public static string SerializeFanOutJson(BatchFanOutResult result) =>
        JsonSerializer.Serialize(result);
}
