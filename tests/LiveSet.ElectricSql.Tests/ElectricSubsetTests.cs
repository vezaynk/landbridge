using System.Collections.Concurrent;
using System.Threading.Channels;
using DynamicData;
using ElectricSql;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.ElectricSql.Tests;

public sealed class ElectricSubsetTests
{
    private static readonly ShapeDefinition<FakeRunnerRow> Runners =
        ShapeDefinition.ForTable("runners", typeInfo: TestElectricJsonContext.Default.FakeRunnerRow);

    [Fact]
    public void Translator_RendersParameterizedSql_3VLNotEqual_AnyArrays_LikeEscaping_AndConservativeBroadening()
    {
        // 1. 3VL != on nullable vs non-nullable + IN (= ANY) + OrderBy + Limit + Offset
        var subset = new LiveSubset(
            where: LiveWhereNode.And(
                new LiveWhereComparison("active_count", LiveComparisonOperator.NotEqual, 0, ColumnCanBeNull: false),
                new LiveWhereComparison("label", LiveComparisonOperator.NotEqual, "skip", ColumnCanBeNull: true),
                LiveWhereNode.In("status", ["idle", "busy"])),
            orderBy: [new LiveOrderClause("active_count", LiveSortDirection.Descending)],
            limit: 10,
            offset: 5);

        var (empty, p) = ElectricSubsetTranslator.Translate(subset);
        Assert.False(empty);
        Assert.Equal(
            """(NOT ("active_count" = $1)) AND (("label" IS NULL) OR (NOT ("label" = $2))) AND ("status" = ANY($3))""",
            p.WhereExpr!.ToSql());
        Assert.Equal(["0", "skip", PgArray.Literal(["idle", "busy"])], p.Params);
        Assert.Equal("\"active_count\" DESC NULLS LAST", SubsetOrderBy.ToSql(p.OrderByExpr!));
        Assert.Equal(10, p.Limit);
        Assert.Equal(5, p.Offset);

        var (_, ascOrderParams) = ElectricSubsetTranslator.Translate(
            new LiveSubset(where: null, orderBy: [new LiveOrderClause("active_count", LiveSortDirection.Ascending)], limit: 2));
        Assert.Equal("\"active_count\" NULLS FIRST", SubsetOrderBy.ToSql(ascOrderParams.OrderByExpr!));

        // 2. LIKE / ILIKE escaping of %, _, \
        var likeSubset = new LiveSubset(
            where: LiveWhereNode.And(
                LiveWhereNode.StringMatch("label", LiveStringOperator.StartsWith, "100%_a\\b", StringComparison.Ordinal),
                LiveWhereNode.StringMatch("status", LiveStringOperator.Contains, "run", StringComparison.OrdinalIgnoreCase)));
        var (_, likeParams) = ElectricSubsetTranslator.Translate(likeSubset);
        Assert.Equal("""("label" LIKE $1) AND ("status" ILIKE $2)""", likeParams.WhereExpr!.ToSql());
        Assert.Equal(["100\\%\\_a\\\\b%", "%run%"], likeParams.Params);

        // 3. Conservative SQL broadening: CurrentCulture and non-ASCII OrdinalIgnoreCase broaden, AND drop Limit/Offset!
        var broadened = new LiveSubset(
            where: LiveWhereNode.And(
                new LiveWhereComparison("status", LiveComparisonOperator.Equal, "busy", ColumnCanBeNull: false),
                LiveWhereNode.StringMatch("label", LiveStringOperator.StartsWith, "straße", StringComparison.OrdinalIgnoreCase)),
            orderBy: [new LiveOrderClause("id")],
            limit: 3,
            offset: 1);
        var (_, broadenedParams) = ElectricSubsetTranslator.Translate(broadened);
        Assert.Equal("\"status\" = $1", broadenedParams.WhereExpr!.ToSql());
        Assert.Equal(["busy"], broadenedParams.Params);
        Assert.Null(broadenedParams.Limit);
        Assert.Null(broadenedParams.Offset);

        // 4. Electric protocol guard: Limit/Offset without OrderBy is omitted from SubsetParams.
        var unorderedSlice = new LiveSubset(where: null, orderBy: null, limit: 5, offset: 2);
        var (_, unorderedParams) = ElectricSubsetTranslator.Translate(unorderedSlice);
        Assert.Null(unorderedParams.Limit);
        Assert.Null(unorderedParams.Offset);

        // 5. Statically false subset short-circuits with IsAlwaysEmpty = true.
        var (alwaysEmpty, _) = ElectricSubsetTranslator.Translate(new LiveSubset(new LiveWhereConstant(false)));
        Assert.True(alwaysEmpty);
    }

    [Fact]
    public async Task OnDemand_DirectSubsetWithClientFilter_WithholdsLimitAndFiltersIncrementalInsertsLocally()
    {
        var busySkipTop = Guid.NewGuid();
        var busyWorker1 = Guid.NewGuid();
        var busyWorker2 = Guid.NewGuid();
        var liveSkipHuge = Guid.NewGuid();
        var liveTopWorker = Guid.NewGuid();
        var liveLog = new FakeElectricLiveLog("h-custom");
        var snapshotRequests = new ConcurrentQueue<HttpRequestSnapshot>();
        var db = new ConcurrentDictionary<Guid, FakeRunnerRow>
        {
            // Higher active_count than worker-1, but rejected by localPredicate (`worker-` prefix):
            // Electric MUST withhold subset__limit so this row cannot truncate worker-1 on the server!
            [busySkipTop] = new(busySkipTop, "skip-top", "busy", 99),
            [busyWorker1] = new(busyWorker1, "worker-1", "busy", 10),
            [busyWorker2] = new(busyWorker2, "worker-2", "busy", 5),
        };

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where") || ctx.Request.Query.ContainsKey("subset__order_by") || ctx.Request.Query.ContainsKey("subset__limit"))
            {
                snapshotRequests.Enqueue(new HttpRequestSnapshot(
                    ctx.Request.Method,
                    ctx.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()),
                    []));
                ctx.Response.Headers["electric-handle"] = "h-custom";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";

                IEnumerable<FakeRunnerRow> rows = db.Values
                    .Where(r => r.Status == "busy")
                    .OrderByDescending(r => r.ActiveCount)
                    .ThenBy(r => r.Id);
                if (int.TryParse(ctx.Request.Query["subset__limit"], out var parsedLim))
                {
                    rows = rows.Take(parsedLim);
                }

                var dataJson = string.Join(',', rows.Select(r => FakeElectric.Insert($"r/{r.Id}", r.Id, r.Label, r.Status, r.ActiveCount)));
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{dataJson}}}]}""");
                return;
            }

            await liveLog.ServePollAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t
            .Electric(Runners)
            .OnDemand());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        // 1. With table.Query(subset, filter: ...), Electric pushes `"status" = $1`, withholds `subset__limit` so
        //    `skip-top` cannot starve `worker-1` on the server, and filters snapshots + incremental inserts locally.
        var query = table.Query(
            new LiveSubset(
                where: LiveWhereNode.Compare("status", LiveComparisonOperator.Equal, "busy", columnCanBeNull: false),
                orderBy: [new LiveOrderClause("active_count", LiveSortDirection.Descending)],
                limit: 1),
            filter: static r => r.Label.StartsWith("worker-", StringComparison.Ordinal));
        var queryStatus = Assert.Single(query.Sources);
        using var cache = query.AsObservableCache();

        await TestExtensions.WaitUntilAsync(() => queryStatus.IsSynced && cache.Count == 1);
        Assert.Equal(busyWorker1, cache.Items.Single().Id);

        // The query's Limit(1) is withheld: the request is a key-ordered page (bounded for proxies) over every busy row,
        // not the top row by active_count, so `skip-top` can't push `worker-1` out on the server.
        var initialReq = Assert.Single(snapshotRequests);
        Assert.Equal("\"status\" = $1", initialReq["subset__where"]);
        Assert.Equal("\"id\" NULLS FIRST", initialReq["subset__order_by"]);
        Assert.Equal("1000", initialReq["subset__limit"]);
        Assert.False(initialReq.Query.ContainsKey("subset__offset"));

        // 3. Incremental live insert failing client filter (`skip-huge`, active_count=999) is ignored;
        //    incremental live insert passing client filter (`worker-top`, active_count=50) displaces `worker-1` in Limit(1)!
        db[liveSkipHuge] = new(liveSkipHuge, "skip-huge", "busy", 999);
        liveLog.Append(FakeElectric.Insert($"r/{liveSkipHuge}", liveSkipHuge, "skip-huge", status: "busy", active: 999));
        db[liveTopWorker] = new(liveTopWorker, "worker-top", "busy", 50);
        liveLog.Append(FakeElectric.Insert($"r/{liveTopWorker}", liveTopWorker, "worker-top", status: "busy", active: 50));

        await TestExtensions.WaitUntilAsync(() => cache.Count == 1 && cache.Lookup(liveTopWorker).HasValue);
        Assert.False(cache.Lookup(liveSkipHuge).HasValue);
        Assert.Equal("worker-top", cache.Lookup(liveTopWorker).Value.Label);
    }

    [Fact]
    public async Task OnDemand_PushesSubsetSnapshot_CollapsesAcrossScopes_MergesPartialLiveUpdates_AndFencesMutations()
    {
        var busy1 = Guid.NewGuid();
        var busy2 = Guid.NewGuid();
        var idle1 = Guid.NewGuid();
        var liveLog = new FakeElectricLiveLog("h-ondemand");
        var snapshotRequests = new ConcurrentQueue<HttpRequestSnapshot>();
        var db = new ConcurrentDictionary<Guid, FakeRunnerRow>
        {
            [busy1] = new(busy1, "worker-1", "busy", 4),
        };

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where") || ctx.Request.Query.ContainsKey("subset__order_by") || ctx.Request.Query.ContainsKey("subset__limit"))
            {
                snapshotRequests.Enqueue(new HttpRequestSnapshot(
                    ctx.Request.Method,
                    ctx.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()),
                    []));
                ctx.Response.Headers["electric-handle"] = "h-ondemand";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                var limit = int.TryParse(ctx.Request.Query["subset__limit"], out var parsedLim) ? parsedLim : 5;
                var matchingRows = db.Values
                    .Where(r => r.Status == "busy" && r.ActiveCount >= 2)
                    .OrderByDescending(r => r.ActiveCount)
                    .ThenBy(r => r.Id)
                    .Take(limit)
                    .Select(r => FakeElectric.Insert($"r/{r.Id}", r.Id, r.Label, r.Status, r.ActiveCount));
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{string.Join(',', matchingRows)}}}]}""");
                return;
            }

            if (ctx.Request.Query["offset"].ToString() is "-1" or "now")
            {
                Assert.Equal("changes_only", ctx.Request.Query["log"].ToString());
            }

            await liveLog.ServePollAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t
            .Electric(Runners)
            .OnDemand()
            .OnUpdate(ctx => ctx.WaitForTxAsync(777UL)));

        await using var sp = services.BuildServiceProvider();
        await using var scope1 = sp.CreateAsyncScope();
        await using var scope2 = sp.CreateAsyncScope();
        var t1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        var t2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        var q1Stream = t1.Where(r => r.Status == "busy" && r.ActiveCount >= 2).OrderByDescending(r => r.ActiveCount).Take(5);
        var q1Status = Assert.Single(q1Stream.Sources);
        using var c1 = q1Stream.AsObservableCache();

        await TestExtensions.WaitUntilAsync(() => q1Status.IsSynced && c1.Count == 1);
        Assert.Equal("worker-1", c1.Lookup(busy1).Value.Label);

        // Verify exact pushed-down SQL parameters using [JsonPropertyName("active_count")], primary-key tie-break, and NULLS FIRST/LAST matching Comparer<T>.Default
        var snapReq = Assert.Single(snapshotRequests);
        Assert.Equal("""("status" = $1) AND ("active_count" >= $2)""", snapReq["subset__where"]);
        Assert.Equal("\"active_count\" DESC NULLS LAST, \"id\" NULLS FIRST", snapReq["subset__order_by"]);
        Assert.Equal("5", snapReq["subset__limit"]);

        // Scope 2 subscribes to the identical subset -> collapses onto the shared coordinator with ZERO new snapshot HTTP calls!
        using var c2 = t2.Where(r => r.Status == "busy" && r.ActiveCount >= 2).OrderByDescending(r => r.ActiveCount).Take(5).AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c2.Count == 1);
        Assert.Single(snapshotRequests);

        // Live non-matching insert (status = "idle") is filtered out; live matching insert enters both scopes!
        db[idle1] = new(idle1, "idle-worker", "idle", 0);
        liveLog.Append(FakeElectric.Insert($"r/{idle1}", idle1, "idle-worker", status: "idle", active: 0));
        db[busy2] = new(busy2, "worker-2", "busy", 3);
        liveLog.Append(FakeElectric.Insert($"r/{busy2}", busy2, "worker-2", status: "busy", active: 3));
        await TestExtensions.WaitUntilAsync(() => c1.Count == 2 && c2.Count == 2);
        Assert.False(c1.Lookup(idle1).HasValue);

        // Optimistic update + Replica.Default partial update (Msg.UpdateLabel sends ONLY id + label, preserving status="busy" & active_count=4!)
        db[busy1] = db[busy1] with { Label = "worker-1-renamed" };
        var tx = t1.Update(busy1, r => r with { Label = "worker-1-renamed" });
        Assert.Equal("worker-1-renamed", c1.Lookup(busy1).Value.Label);
        liveLog.Append(Msg.UpdateLabel($"r/{busy1}", busy1, "worker-1-renamed", 777UL));
        await tx.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal("worker-1-renamed", c1.Lookup(busy1).Value.Label);
        Assert.Equal(4, c1.Lookup(busy1).Value.ActiveCount);
        await TestExtensions.WaitUntilAsync(() => c2.Lookup(busy1).Value.Label == "worker-1-renamed");

        // Live delete removes busy2 from both scopes!
        db.TryRemove(busy2, out _);
        liveLog.Append(Msg.Delete($"r/{busy2}", busy2, 778UL));
        await TestExtensions.WaitUntilAsync(() => c1.Count == 1 && c2.Count == 1);
    }

    [Fact]
    public async Task OnDemand_409MustRefetch_AutomaticallyReexecutesActiveSubsets()
    {
        var rowGen1 = Guid.NewGuid();
        var rowGen2 = Guid.NewGuid();
        var generation = 1;
        var liveGate = Channel.CreateUnbounded<bool>();
        var snapshotCalls = 0;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var curGen = Volatile.Read(ref generation);
            var handle = $"h-gen{curGen}";

            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                Interlocked.Increment(ref snapshotCalls);
                ctx.Response.Headers["electric-handle"] = handle;
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                var activeId = curGen == 1 ? rowGen1 : rowGen2;
                var activeLabel = curGen == 1 ? "before-409" : "after-409";
                var rowJson = FakeElectric.Insert($"r/{activeId}", activeId, activeLabel, status: "busy", active: 1);
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{rowJson}}}]}""");
                return;
            }

            if (ctx.Request.Query["offset"].ToString() is "-1" or "now")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: handle, offset: "0_1", cursor: "0_1");
                return;
            }

            try
            {
                await liveGate.Reader.ReadAsync(ctx.RequestAborted);
                Volatile.Write(ref generation, 2);
                ctx.Response.StatusCode = 409;
                ctx.Response.Headers["electric-handle"] = "h-gen2";
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""[{"headers":{"control":"must-refetch"}}]""");
            }
            catch (OperationCanceledException)
            {
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Electric(Runners).OnDemand());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        using var cache = table.Where(r => r.Status == "busy").AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => cache.Count == 1 && cache.Lookup(rowGen1).HasValue);

        // Trigger 409 rotation on the live poll: coordinator must refetch changes_only stream AND re-execute active subset!
        liveGate.Writer.TryWrite(true);
        await TestExtensions.WaitUntilAsync(() => cache.Lookup(rowGen2).HasValue && !cache.Lookup(rowGen1).HasValue);
        Assert.Equal("after-409", cache.Lookup(rowGen2).Value.Label);
        Assert.Equal(2, Volatile.Read(ref snapshotCalls));
    }

    [Fact]
    public async Task Progressive_ServesFastSubsetOverChangesOnly_WhileFullShapeSyncs_ThenTransitionsToFull()
    {
        var busyId = Guid.NewGuid();
        var idleId = Guid.NewGuid();
        var releaseFullSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshotCalls = 0;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var logMode = ctx.Request.Query["log"].ToString();
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                Interlocked.Increment(ref snapshotCalls);
                ctx.Response.Headers["electric-handle"] = "h-changes";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                var rowJson = FakeElectric.Insert($"r/{busyId}", busyId, "fast-busy", status: "busy", active: 2);
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{rowJson}}}]}""");
                return;
            }

            if (logMode == "changes_only")
            {
                if (ctx.Request.Query["offset"].ToString() is "-1" or "now")
                {
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h-changes", offset: "0_1", cursor: "0_1");
                    return;
                }

                await FakeElectric.HangAsync(ctx);
                return;
            }

            // Full log stream: hold initial sync until the test verifies Phase-1 fast subset paint!
            if (ctx.Request.Query["offset"].ToString() is "-1" or "now")
            {
                await releaseFullSync.Task.WaitAsync(ctx.RequestAborted);
                var r1 = FakeElectric.Insert($"r/{busyId}", busyId, "fast-busy", status: "busy", active: 2);
                var r2 = FakeElectric.Insert($"r/{idleId}", idleId, "background-idle", status: "idle", active: 0);
                await FakeElectric.WriteJsonAsync(ctx, $"[{r1},{r2},{FakeElectric.UpToDate}]", handle: "h-full", offset: "0_2", cursor: "0_2");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Electric(Runners).Progressive());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        var qBusyStream = table.Where(r => r.Status == "busy");
        var qBusyStatus = Assert.Single(qBusyStream.Sources);
        using var qBusy = qBusyStream.AsObservableCache();

        // Phase 1: fast subset lands while full log is still held!
        await TestExtensions.WaitUntilAsync(() => qBusyStatus.IsSynced && qBusy.Count == 1);
        Assert.False(table.IsSynced);
        Assert.Equal("fast-busy", qBusy.Lookup(busyId).Value.Label);
        Assert.Equal(1, Volatile.Read(ref snapshotCalls));

        // Phase 2: release full log sync -> table becomes IsSynced=true and subsequent queries need 0 subset requests!
        releaseFullSync.TrySetResult();
        await TestExtensions.WaitUntilAsync(() => table.IsSynced);
        Assert.Equal("fast-busy", qBusy.Lookup(busyId).Value.Label);

        using var qIdle = table.Where(r => r.Status == "idle").AsObservableCache();
        Assert.Equal(["background-idle"], qIdle.Items.Select(r => r.Label));
        Assert.Equal(1, Volatile.Read(ref snapshotCalls));
    }

    [Fact]
    public async Task OnDemand_ReplicaDefaultUpdateMovingUnknownRowIntoWhere_AndWindowedLimitDelete_RefreshWithout409()
    {
        var idlePromoted = Guid.NewGuid();
        var busyTop = Guid.NewGuid();
        var busyNext = Guid.NewGuid();
        var liveLog = new FakeElectricLiveLog("h-refresh");
        var db = new ConcurrentDictionary<Guid, FakeRunnerRow>
        {
            [idlePromoted] = new(idlePromoted, "was-idle", "idle", 1),
            [busyTop] = new(busyTop, "top-busy", "busy", 10),
            [busyNext] = new(busyNext, "next-busy", "busy", 5),
        };

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                ctx.Response.Headers["electric-handle"] = "h-refresh";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";

                IEnumerable<FakeRunnerRow> rows = db.Values.Where(r => r.Status == "busy");
                if (ctx.Request.Query.ContainsKey("subset__order_by"))
                {
                    rows = rows.OrderByDescending(r => r.ActiveCount).ThenBy(r => r.Id);
                }

                if (int.TryParse(ctx.Request.Query["subset__offset"], out var off) && off > 0)
                {
                    rows = rows.Skip(off);
                }

                if (int.TryParse(ctx.Request.Query["subset__limit"], out var lim))
                {
                    rows = rows.Take(lim);
                }

                var dataJson = string.Join(',', rows.Select(r => FakeElectric.Insert($"r/{r.Id}", r.Id, r.Label, r.Status, r.ActiveCount)));
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{dataJson}}}]}""");
                return;
            }

            await liveLog.ServePollAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Electric(Runners).OnDemand());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        // 1. Where(Status == "busy") initially sees [busyTop, busyNext]; idlePromoted is outside the snapshot.
        using var allBusy = table.Where(r => r.Status == "busy").AsObservableCache();
        // 2. Windowed OrderByDescending(ActiveCount).Take(1) initially sees only [busyTop].
        using var topBusy = table.Where(r => r.Status == "busy").OrderByDescending(r => r.ActiveCount).Take(1).AsObservableCache();

        await TestExtensions.WaitUntilAsync(() => allBusy.Count == 2 && topBusy.Count == 1);
        Assert.Equal(busyTop, topBusy.Items.Single().Id);

        // Replica.Default partial update changes idlePromoted's status from "idle" to "busy" (only id + status in JSON!):
        // Coordinator refreshes active subsets and brings idlePromoted in WITHOUT a 409!
        db[idlePromoted] = db[idlePromoted] with { Status = "busy" };
        liveLog.Append(Msg.UpdateStatus($"r/{idlePromoted}", idlePromoted, "busy", 901UL));
        await TestExtensions.WaitUntilAsync(() => allBusy.Count == 3 && allBusy.Lookup(idlePromoted).HasValue);
        Assert.Equal("was-idle", allBusy.Lookup(idlePromoted).Value.Label);

        // 3. Mount an Offset(1).Take(1) page over [busyTop(10), busyNext(5), idlePromoted(1)]:
        // its snapshot contains ONLY [busyNext], so busyTop is before the Offset page and NOT in its slot.ElectricKeys!
        using var secondBusyPage = table.Where(r => r.Status == "busy").OrderByDescending(r => r.ActiveCount).Skip(1).Take(1).AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => secondBusyPage.Count == 1 && secondBusyPage.Items.Single().Id == busyNext);

        // Deleting busyTop (before the Offset page) refreshes BOTH topBusy -> [busyNext] AND secondBusyPage -> [idlePromoted]!
        db.TryRemove(busyTop, out _);
        liveLog.Append(Msg.Delete($"r/{busyTop}", busyTop, 902UL));
        await TestExtensions.WaitUntilAsync(() =>
            topBusy.Count == 1 && topBusy.Items.Single().Id == busyNext
            && secondBusyPage.Count == 1 && secondBusyPage.Items.Single().Id == idlePromoted);
    }

    [Fact]
    public async Task OnDemand_LateSubscriberDoesNotReceiveUnrelatedLiveInserts_AndMidFlightCancelLeaksZeroRows()
    {
        var busyId = Guid.NewGuid();
        var unrelatedIdleId = Guid.NewGuid();
        var cancelledId1 = Guid.NewGuid();
        var cancelledId2 = Guid.NewGuid();
        var liveLog = new FakeElectricLiveLog("h-iso");
        var inFlightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                var p1 = ctx.Request.Query["subset__params"].ToString();
                ctx.Response.Headers["electric-handle"] = "h-iso";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";

                if (p1.Contains("slow", StringComparison.Ordinal))
                {
                    inFlightEntered.TrySetResult();
                    await releaseInFlight.Task.WaitAsync(ctx.RequestAborted);
                    var rA = FakeElectric.Insert($"r/{cancelledId1}", cancelledId1, "leak-1", status: "slow", active: 1);
                    var rB = FakeElectric.Insert($"r/{cancelledId2}", cancelledId2, "leak-2", status: "slow", active: 1);
                    await ctx.Response.WriteAsync(
                        $$$"""{"metadata":{"snapshot_mark":2,"database_lsn":"2","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{rA}}},{{{rB}}}]}""");
                    return;
                }

                var rowJson = FakeElectric.Insert($"r/{busyId}", busyId, "only-busy", status: "busy", active: 1);
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{rowJson}}}]}""");
                return;
            }

            await liveLog.ServePollAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Electric(Runners).OnDemand());

        await using var sp = services.BuildServiceProvider();
        await using var scope1 = sp.CreateAsyncScope();
        await using var scope2 = sp.CreateAsyncScope();
        var t1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        var t2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        // Scope 1 loads Status == "busy" (1 row: busyId).
        using var c1 = t1.Where(r => r.Status == "busy").AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c1.Count == 1);

        // Push an UNRELATED live insert (status = "idle") while Scope 1's subset is active.
        liveLog.Append(FakeElectric.Insert($"r/{unrelatedIdleId}", unrelatedIdleId, "unrelated-idle", status: "idle", active: 0));
        await Task.Delay(40);

        // Late-joining Scope 2 subscribes to Status == "busy": its raw table MUST hold ONLY busyId, never unrelatedIdleId!
        using var raw2 = t2.Connect().AsObservableCache();
        using var c2 = t2.Where(r => r.Status == "busy").AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c2.Count == 1);
        Assert.Equal([busyId], raw2.Items.Select(r => r.Id));

        // Now start a second subset (Status == "slow") and dispose it WHILE its snapshot HTTP request is in flight
        // (and also let a non-cancelled race finish) -> coordinator._materializedRows must retain ONLY the 1 busyId row!
        var slowSub = t1.Where(r => r.Status == "slow").Subscribe();
        await inFlightEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        slowSub.Dispose();
        releaseInFlight.TrySetResult();
        await Task.Delay(50);

        var coordinator = ElectricSubsetCoordinator<FakeRunnerRow, Guid>.GetOrCreate(
            client, Runners.Options, TestElectricJsonContext.Default.FakeRunnerRow, r => r.Id, TimeProvider.System);
        Assert.Equal(1, coordinator.MaterializedRowCount);
    }

    /// <summary>A shape that depends on the user has a coordinator for each user, on a client that lives as long as the server.</summary>
    [Fact]
    public async Task OnDemand_ACoordinatorNobodyUsesIsForgotten()
    {
        await using var server = await FakeElectric.StartAsync((ctx, _) => FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]"));
        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        ElectricSubsetCoordinator<FakeRunnerRow, Guid> For(string user) => ElectricSubsetCoordinator<FakeRunnerRow, Guid>.GetOrCreate(
            client, new ShapeStreamOptions { Table = "runners", Where = "owner = $1", Params = new Dictionary<string, RequestValue> { ["1"] = user } },
            TestElectricJsonContext.Default.FakeRunnerRow, static r => r.Id, TimeProvider.System);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void Visit()
        {
            for (var i = 0; i < 100; i++)
            {
                For("visitor " + i);
            }
        }

        var kept = For("me");
        Visit();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        For("next");
        Assert.InRange(ElectricSubsetCoordinator<FakeRunnerRow, Guid>.CountFor(client), 2, 5);
        Assert.Same(kept, For("me"));
    }

    [Fact]
    public async Task OnDemand_WindowedTieBreakAndPendingOptimisticDelete_BackfillImmediatelyViaWidenedSnapshot()
    {
        var idLow = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var idHigh = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var liveLog = new FakeElectricLiveLog("h-tie-pending");
        var observedLimits = new ConcurrentQueue<(string OrderBy, int Limit)>();

        // List ordered with idHigh FIRST and idLow SECOND while both tie on ActiveCount = 5:
        // only the pushed "id" NULLS FIRST tie-break picks idLow for Limit(1)!
        var dbRows = new List<FakeRunnerRow>
        {
            new(idHigh, "runner-high", "busy", 5),
            new(idLow, "runner-low", "busy", 5),
        };
        var dbGate = new Lock();

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where") || ctx.Request.Query.ContainsKey("subset__limit"))
            {
                var orderBy = ctx.Request.Query["subset__order_by"].ToString();
                var limit = int.TryParse(ctx.Request.Query["subset__limit"], out var lim) ? lim : int.MaxValue;
                observedLimits.Enqueue((orderBy, limit));

                List<FakeRunnerRow> snapshotSource;
                lock (dbGate)
                {
                    snapshotSource = [.. dbRows];
                }

                IEnumerable<FakeRunnerRow> query = snapshotSource.Where(r => r.Status == "busy");
                query = orderBy.Contains("\"id\"", StringComparison.Ordinal)
                    ? query.OrderByDescending(r => r.ActiveCount).ThenBy(r => r.Id)
                    : query.OrderByDescending(r => r.ActiveCount);
                var data = query
                    .Take(limit)
                    .Select(r => FakeElectric.Insert($"r/{r.Id}", r.Id, r.Label, r.Status, r.ActiveCount));

                ctx.Response.Headers["electric-handle"] = "h-tie-pending";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{string.Join(',', data)}}}]}""");
                return;
            }

            await liveLog.ServePollAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t
            .Electric(Runners)
            .OnDemand()
            .OnDelete(ctx => ctx.WaitForTxAsync(950UL)));

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        using var top1 = table.Where(r => r.Status == "busy").OrderByDescending(r => r.ActiveCount).Take(1).AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => top1.Count == 1);

        // 1. Primary-key tie-break picked idLow (not idHigh)!
        Assert.Equal(idLow, top1.Items.Single().Id);
        Assert.Contains(observedLimits, x => x.OrderBy == "\"active_count\" DESC NULLS LAST, \"id\" NULLS FIRST" && x.Limit == 1);

        // 2. Start an optimistic delete of idLow that stays PENDING (server still has idLow in dbRows and no delete sent on stream yet!).
        var pendingDelete = table.Delete(idLow);
        Assert.Equal(LiveTransactionState.Persisting, pendingDelete.State);

        // Widened snapshot (Limit = 2) fetches [idLow, idHigh] from Postgres while pendingDelete is still in flight,
        // immediately backfilling idHigh into the Limit(1) view!
        await TestExtensions.WaitUntilAsync(() => top1.Count == 1 && top1.Items.Single().Id == idHigh);
        Assert.Equal(LiveTransactionState.Persisting, pendingDelete.State);
        Assert.Contains(observedLimits, x => x.Limit == 2);

        // 3. Deliver the committed delete + txid 950UL on the live stream -> transaction completes and idHigh remains.
        lock (dbGate)
        {
            dbRows.RemoveAll(r => r.Id == idLow);
        }

        liveLog.Append(Msg.Delete($"r/{idLow}", idLow, 950UL));
        await pendingDelete.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiveTransactionState.Completed, pendingDelete.State);
        Assert.Equal([idHigh], top1.Items.Select(r => r.Id));
    }

    [Theory]
    [InlineData("deleted", false)]
    [InlineData("deleted", true)]
    [InlineData("no longer matches", false)]
    [InlineData("no longer matches", true)]
    [InlineData("moves down", false)]
    [InlineData("moves down", true)]
    [InlineData("deleted before the page", false)]
    [InlineData("deleted before the page", true)]
    [InlineData("must-refetch", false)]
    [InlineData("must-refetch", true)]
    public async Task OnDemand_AQueryOpenedWhileASharedSubsetRefills_WaitsForTheRefill(string change, bool sameTable)
    {
        var mustRefetch = change == "must-refetch";
        var first = new FakeRunnerRow(Guid.NewGuid(), "first", "busy", 9);
        var second = new FakeRunnerRow(Guid.NewGuid(), "second", "busy", 5);
        var beforePage = new FakeRunnerRow(Guid.NewGuid(), "before the page", "busy", 20);
        var offset = change == "deleted before the page" ? 1 : 0;
        List<FakeRunnerRow> rows = offset == 0 ? [first, second] : [beforePage, first, second];
        var liveLog = new FakeElectricLiveLog("h-refill");
        var refetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refilling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = false;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var handle = refetch.Task.IsCompleted ? "h-refill-2" : "h-refill";
            if (ctx.Request.Query.ContainsKey("subset__limit"))
            {
                if (Volatile.Read(ref loaded))
                {
                    refilling.TrySetResult();
                    await refill.Task;
                }

                var top = rows.OrderByDescending(r => r.ActiveCount).Skip(offset).First();
                ctx.Response.Headers["electric-handle"] = handle;
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                var json = FakeElectric.Insert($"r/{top.Id}", top.Id, top.Label, top.Status, top.ActiveCount);
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{json}}}]}""");
                return;
            }

            if (!mustRefetch)
            {
                await liveLog.ServePollAsync(ctx);
                return;
            }

            if (ctx.Request.Query["offset"].ToString() is "-1" or "now")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: handle, offset: "0_1", cursor: "0_1");
                return;
            }

            try
            {
                // Whoever still polls the old shape is told to refetch, however late the poll comes.
                await (ctx.Request.Query["handle"] == "h-refill-2" ? Task.Delay(Timeout.Infinite, ctx.RequestAborted) : refetch.Task.WaitAsync(ctx.RequestAborted));
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ctx.Response.StatusCode = 409;
            ctx.Response.Headers["electric-handle"] = "h-refill-2";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""[{"headers":{"control":"must-refetch"}}]""");
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Electric(Runners).OnDemand());
        await using var sp = services.BuildServiceProvider();
        await using var scopeA = sp.CreateAsyncScope();
        await using var scopeB = sp.CreateAsyncScope();
        using var a = Top(scopeA, offset).AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => a.Count == 1);

        // The second row is the result now, and the snapshot that brings it in is on its way.
        rows = change switch
        {
            "moves down" => [first with { ActiveCount = 1 }, second],
            "deleted before the page" => [first, second],
            _ => [second],
        };
        Volatile.Write(ref loaded, true);
        if (mustRefetch)
        {
            refetch.SetResult();
        }
        else if (change == "no longer matches")
        {
            liveLog.Append(Msg.UpdateStatus($"r/{first.Id}", first.Id, "idle", 950UL));
        }
        else if (change == "moves down")
        {
            liveLog.Append($$$"""{"key":"r/{{{first.Id}}}","headers":{"operation":"update","txids":[950]},"value":{"id":"{{{first.Id}}}","active_count":"1"}}""");
        }
        else
        {
            var deleted = offset == 0 ? first : beforePage;
            liveLog.Append(Msg.Delete($"r/{deleted.Id}", deleted.Id, 950UL));
        }

        await refilling.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var query = Top(sameTable ? scopeA : scopeB, offset);
        var status = Assert.Single(query.Sources);
        using var b = query.AsObservableCache();
        Assert.False(status.IsSynced, "A window with a row missing was reported as loaded.");

        refill.SetResult();
        await TestExtensions.WaitUntilAsync(() => status.IsSynced && a.Lookup(second.Id).HasValue && b.Lookup(second.Id).HasValue);
        Assert.Equal(second.Id, a.Items.Single().Id);
        Assert.Equal(second.Id, b.Items.Single().Id);

        static LiveTableQuery<FakeRunnerRow, Guid> Top(AsyncServiceScope scope, int offset) => scope.ServiceProvider
            .GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>()
            .Where(r => r.Status == "busy").OrderByDescending(r => r.ActiveCount).Skip(offset).Take(1);
    }

    [Fact]
    public async Task OnStreamError_ClearsMaterializedRows_AndCancelsInFlightSubsetLoads()
    {
        var rowId = Guid.NewGuid();
        var failLivePoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failInitialSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var table = ctx.Request.Query["table"].ToString();
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                ctx.Response.Headers["electric-handle"] = $"h-{table}";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                var rowJson = FakeElectric.Insert($"r/{rowId}", rowId, "zombie-check", "busy", 1);
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{rowJson}}}]}""");
                return;
            }

            var offset = ctx.Request.Query["offset"].ToString();
            if (table == "runners_inflight")
            {
                await failInitialSync.Task.WaitAsync(ctx.RequestAborted);
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsync("unauthorized");
                return;
            }

            if (offset is "-1" or "now")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h-err", offset: "0_0", cursor: "0_0");
                return;
            }

            try
            {
                await failLivePoll.Task.WaitAsync(ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsync("unauthorized");
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var subset = new LiveSubset(where: LiveWhereNode.Compare("status", LiveComparisonOperator.Equal, "busy", columnCanBeNull: false));

        // 1. Loaded subset materializes rows, then unrecoverable stream error clears all materialized state.
        var coordinator1 = ElectricSubsetCoordinator<FakeRunnerRow, Guid>.GetOrCreate(
            client,
            new ShapeStreamOptions { Table = "runners_loaded" },
            TestElectricJsonContext.Default.FakeRunnerRow,
            static r => r.Id,
            TimeProvider.System);

        var loadedSnapshot = new TaskCompletionSource<IReadOnlyList<FakeRunnerRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamFaulted1 = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var batchSub1 = coordinator1.SubscribeBatches(System.Reactive.Observer.Create<SyncBatch<FakeRunnerRow, Guid>>(
            _ => { },
            ex => streamFaulted1.TrySetResult(ex)));
        using var lease1 = coordinator1.SubscribeSubset(
            subset,
            rows => loadedSnapshot.TrySetResult(rows),
            _ => { });

        var initialRows = await loadedSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(initialRows);
        Assert.Equal(1, coordinator1.MaterializedRowCount);

        failLivePoll.TrySetResult();
        await streamFaulted1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, coordinator1.MaterializedRowCount);

        // 2. In-flight Loading subset slot is cancelled and faulted when stream errors during catch-up, leaving 0 materialized rows.
        var coordinator2 = ElectricSubsetCoordinator<FakeRunnerRow, Guid>.GetOrCreate(
            client,
            new ShapeStreamOptions { Table = "runners_inflight" },
            TestElectricJsonContext.Default.FakeRunnerRow,
            static r => r.Id,
            TimeProvider.System);

        var streamFaulted2 = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subsetFaulted2 = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var batchSub2 = coordinator2.SubscribeBatches(System.Reactive.Observer.Create<SyncBatch<FakeRunnerRow, Guid>>(
            _ => { },
            ex => streamFaulted2.TrySetResult(ex)));
        using var lease2 = coordinator2.SubscribeSubset(
            subset,
            _ => { },
            ex => subsetFaulted2.TrySetResult(ex));

        failInitialSync.TrySetResult();
        await streamFaulted2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await subsetFaulted2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, coordinator2.MaterializedRowCount);
    }

    /// <summary>
    /// Offset-indexed fake Electric change log so a long-poll aborted by <see cref="ShapeStream.RequestSnapshotAsync"/>'s
    /// snapshot pause (<c>_requestCts.Cancel()</c>) re-serves any entries committed at or after the client's offset upon
    /// resume instead of destructively dropping a <see cref="Channel{T}"/> item on the cancelled HTTP connection.
    /// </summary>
    private sealed class FakeElectricLiveLog(string handle)
    {
        private readonly Lock _gate = new();
        private readonly List<string> _entries = [];
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Append(string messageJson)
        {
            TaskCompletionSource signal;
            lock (_gate)
            {
                _entries.Add(messageJson);
                signal = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            signal.TrySetResult();
        }

        public async Task ServePollAsync(HttpContext ctx)
        {
            var reqOffset = ctx.Request.Query["offset"].ToString();
            if (reqOffset is "-1" or "now")
            {
                int cur;
                lock (_gate)
                {
                    cur = _entries.Count;
                }

                var initOffset = $"0_{cur}";
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: handle, offset: initOffset, cursor: initOffset);
                return;
            }

            var clientIndex = reqOffset.StartsWith("0_", StringComparison.Ordinal)
                && int.TryParse(reqOffset.AsSpan(2), out var parsed)
                ? parsed
                : 0;

            while (true)
            {
                List<string>? slice = null;
                int nextIndex;
                Task wait;
                lock (_gate)
                {
                    if (clientIndex < _entries.Count)
                    {
                        slice = _entries.GetRange(clientIndex, _entries.Count - clientIndex);
                        nextIndex = _entries.Count;
                        wait = Task.CompletedTask;
                    }
                    else
                    {
                        nextIndex = clientIndex;
                        wait = _changed.Task;
                    }
                }

                if (slice is not null)
                {
                    var nextOffset = $"0_{nextIndex}";
                    var body = $"[{string.Join(',', slice)},{FakeElectric.UpToDate}]";
                    await FakeElectric.WriteJsonAsync(ctx, body, handle: handle, offset: nextOffset, cursor: nextOffset);
                    return;
                }

                try
                {
                    await wait.WaitAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
