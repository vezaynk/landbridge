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
        Assert.Equal("\"active_count\" DESC", SubsetOrderBy.ToSql(p.OrderByExpr!));
        Assert.Equal(10, p.Limit);
        Assert.Equal(5, p.Offset);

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
    public async Task OnDemand_PushesSubsetSnapshot_CollapsesAcrossScopes_MergesPartialLiveUpdates_AndFencesMutations()
    {
        var busy1 = Guid.NewGuid();
        var busy2 = Guid.NewGuid();
        var idle1 = Guid.NewGuid();
        var liveChannel = Channel.CreateUnbounded<string>();
        var snapshotRequests = new ConcurrentQueue<HttpRequestSnapshot>();
        var offsetSeq = 0;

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
                var rowJson = $$$"""{"key":"r/{{{busy1}}}","headers":{"operation":"insert"},"value":{"id":"{{{busy1}}}","label":"worker-1","status":"busy","active_count":"4"}}""";
                await ctx.Response.WriteAsync(
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"10","xip_list":[]},"data":[{{{rowJson}}}]}""");
                return;
            }

            var nextOffset = $"0_{Interlocked.Increment(ref offsetSeq)}";
            if (ctx.Request.Query["offset"] == "-1")
            {
                Assert.Equal("changes_only", ctx.Request.Query["log"].ToString());
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h-ondemand", offset: nextOffset, cursor: nextOffset);
                return;
            }

            try
            {
                var msg = await liveChannel.Reader.ReadAsync(ctx.RequestAborted);
                await FakeElectric.WriteJsonAsync(ctx, $"[{msg},{FakeElectric.UpToDate}]", handle: "h-ondemand", offset: nextOffset, cursor: nextOffset);
            }
            catch (OperationCanceledException)
            {
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var services = new ServiceCollection();
        services.AddSingleton<IElectricClient>(client);
        services.AddLiveSet().AddElectricTable<FakeRunnerRow, Guid>(r => r.Id, t => t
            .Shape(Runners)
            .OnDemand()
            .OnUpdate(ctx => ctx.WaitForTxAsync(777UL)));

        await using var sp = services.BuildServiceProvider();
        await using var scope1 = sp.CreateAsyncScope();
        await using var scope2 = sp.CreateAsyncScope();
        var t1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        var t2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        var q1Stream = t1.Where(r => r.Status == "busy" && r.ActiveCount >= 2).OrderByDescending(r => r.ActiveCount).Limit(5);
        var q1Status = Assert.Single(q1Stream.Sources);
        using var c1 = q1Stream.AsObservableCache();

        await TestExtensions.WaitUntilAsync(() => q1Status.IsSynced && c1.Count == 1);
        Assert.Equal("worker-1", c1.Lookup(busy1).Value.Label);

        // Verify exact pushed-down SQL parameters using [JsonPropertyName("active_count")]
        var snapReq = Assert.Single(snapshotRequests);
        Assert.Equal("""("status" = $1) AND ("active_count" >= $2)""", snapReq["subset__where"]);
        Assert.Equal("\"active_count\" DESC", snapReq["subset__order_by"]);
        Assert.Equal("5", snapReq["subset__limit"]);

        // Scope 2 subscribes to the identical subset -> collapses onto the shared coordinator with ZERO new snapshot HTTP calls!
        using var c2 = t2.Where(r => r.Status == "busy" && r.ActiveCount >= 2).OrderByDescending(r => r.ActiveCount).Limit(5).AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c2.Count == 1);
        Assert.Single(snapshotRequests);

        // Live non-matching insert (status = "idle") is filtered out; live matching insert enters both scopes!
        liveChannel.Writer.TryWrite(FakeElectric.Insert($"r/{idle1}", idle1, "idle-worker", status: "idle", active: 0));
        liveChannel.Writer.TryWrite(FakeElectric.Insert($"r/{busy2}", busy2, "worker-2", status: "busy", active: 3));
        await TestExtensions.WaitUntilAsync(() => c1.Count == 2 && c2.Count == 2);
        Assert.False(c1.Lookup(idle1).HasValue);

        // Optimistic update + Replica.Default partial update (Msg.UpdateLabel sends ONLY id + label, preserving status="busy" & active_count=4!)
        var tx = t1.Update(busy1, r => r with { Label = "worker-1-renamed" });
        Assert.Equal("worker-1-renamed", c1.Lookup(busy1).Value.Label);
        liveChannel.Writer.TryWrite(Msg.UpdateLabel($"r/{busy1}", busy1, "worker-1-renamed", 777UL));
        await tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal("worker-1-renamed", c1.Lookup(busy1).Value.Label);
        Assert.Equal(4, c1.Lookup(busy1).Value.ActiveCount);
        await TestExtensions.WaitUntilAsync(() => c2.Lookup(busy1).Value.Label == "worker-1-renamed");

        // Live delete removes busy2 from both scopes!
        liveChannel.Writer.TryWrite(Msg.Delete($"r/{busy2}", busy2, 778UL));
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

            if (ctx.Request.Query["offset"] == "-1")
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
        services.AddLiveSet().AddElectricTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Shape(Runners).OnDemand());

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
                if (ctx.Request.Query["offset"] == "-1")
                {
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h-changes", offset: "0_1", cursor: "0_1");
                    return;
                }

                await FakeElectric.HangAsync(ctx);
                return;
            }

            // Full log stream: hold initial sync until the test verifies Phase-1 fast subset paint!
            if (ctx.Request.Query["offset"] == "-1")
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
        services.AddLiveSet().AddElectricTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Shape(Runners).Progressive());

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
}
