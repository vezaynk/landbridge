namespace ElectricSql.Tests;

public sealed class AffordanceTests
{
    [Fact]
    public async Task TypeInfoResolver_And_ShapeDefinition_ShareCachedShape()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var runners = ShapeDefinition.ForTable<FakeRunnerRow>("runners");

        var fromDefinition = client.GetShape(runners);
        var fromExplicit = client.GetShape(new ShapeStreamOptions { Table = "runners" }, TestElectricJsonContext.Default.FakeRunnerRow);

        Assert.Same(fromExplicit, fromDefinition);

        var rows = await fromDefinition.GetRowsAsync();
        Assert.Single(rows);
        Assert.Equal("alpha", rows[0].Label);
    }

    [Fact]
    public async Task GetShape_WithoutTypeInfoOrResolver_ThrowsHelpfulMessage()
    {
        await using var server = await FakeElectric.StartAsync((ctx, _) => FakeElectric.HangAsync(ctx));
        await using var client = server.CreateElectricClient();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            client.GetShape<FakeRunnerRow>(new ShapeStreamOptions { Table = "runners" }));
        Assert.Contains("TypeInfoResolver", ex.Message);
    }

    [Fact]
    public async Task Select_EmitsOnlyWhenProjectedValueChanges()
    {
        var r1 = Guid.NewGuid();
        var liveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha", active: 1)},{FakeElectric.UpToDate}]");
                    break;
                case 1:
                    // Mutates status, leavingRows.Count == 1 unchanged.
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r1","headers":{"operation":"update"},"value":{"id":"{{{r1}}}","status":"busy"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_1",
                        cursor: "c1",
                        schema: null);
                    break;
                case 2:
                    await liveGate.Task.WaitAsync(ctx.RequestAborted);
                    var r2 = Guid.NewGuid();
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $"[{FakeElectric.Insert("r2", r2, "beta")},{FakeElectric.UpToDate}]",
                        offset: "0_2",
                        cursor: "c2",
                        schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));

        var counts = new List<int>();
        using var sub = shape.Select(s => s.Rows.Count).Subscribe(new RecordingObserver<int>(counts));

        await shape.NextStateAsync(s => s.Rows.Any(r => r.Status == "busy"));
        Assert.Equal([1], counts); // status update did not re-emit unchanged count

        liveGate.SetResult();
        await shape.NextStateAsync(s => s.Rows.Count == 2);
        Assert.Equal([1, 2], counts);
    }

    [Fact]
    public async Task WaitForTxIdAsync_ResolvesAfterBatchMaterializes_AndHandlesAlreadySeenTxId()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var secondBatchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]");
                    break;
                case 1:
                    // Out-of-order higher txid 901 arrives BEFORE txid 900!
                    var other = Guid.NewGuid();
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r_other","headers":{"operation":"insert","txids":[901]},"value":{"id":"{{{other}}}","label":"other","status":"idle","active_count":"0"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_1",
                        cursor: "c1",
                        schema: null);
                    break;
                case 2:
                    await secondBatchGate.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r2","headers":{"operation":"insert","txids":[900]},"value":{"id":"{{{r2}}}","label":"committed","status":"idle","active_count":"0"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_2",
                        cursor: "c2",
                        schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
        await shape.GetRowsAsync();

        var waitTask = shape.WaitForTxIdAsync(900);
        await shape.NextStateAsync(s => s.Rows.Any(r => r.Label == "other"));
        Assert.False(waitTask.IsCompleted); // txid 901 must NOT prematurely satisfy WaitForTxIdAsync(900)

        secondBatchGate.SetResult();
        await waitTask.WaitAsync(TimeSpan.FromSeconds(5));

        // CurrentRows must already contain the row written in txid 900 as soon as WaitForTxIdAsync resumes.
        Assert.Contains(shape.CurrentRows, r => r.Id == r2 && r.Label == "committed");

        // A late call for an already-processed txid returns synchronously without hanging.
        var immediate = shape.WaitForTxIdAsync(900);
        Assert.True(immediate.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task MustRefetch_TransitionsIsUpToDateToFalse_ClearsSeenTxIds_WithoutEmptyFlashToExistingSubscribers()
    {
        var rOld = Guid.NewGuid();
        var rNew = Guid.NewGuid();
        var triggerRotate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRefetchComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredRefetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r_old","headers":{"operation":"insert","txids":[500]},"value":{"id":"{{{rOld}}}","label":"before-rotate","status":"idle","active_count":"0"}},{{{FakeElectric.UpToDate}}}]""",
                        handle: "h1");
                    break;
                case 1:
                    await triggerRotate.Task.WaitAsync(ctx.RequestAborted);
                    ctx.Response.StatusCode = 409;
                    ctx.Response.Headers["electric-handle"] = "h2";
                    break;
                case 2:
                    enteredRefetch.TrySetResult();
                    await allowRefetchComplete.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r_new","headers":{"operation":"insert","txids":[600]},"value":{"id":"{{{rNew}}}","label":"after-rotate","status":"idle","active_count":"0"}},{{{FakeElectric.UpToDate}}}]""",
                        handle: "h2",
                        offset: "0_1");
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));

        var observedStates = new List<ShapeState<FakeRunnerRow>>();
        using var existingSub = shape.Subscribe(new RecordingObserver<ShapeState<FakeRunnerRow>>(observedStates));
        await TestExtensions.WaitUntilAsync(() => observedStates.Count == 1);
        Assert.True(shape.WaitForTxIdAsync(500).IsCompletedSuccessfully);

        // Trigger the 409 rotation and wait until MustRefetch has been processed and the stream is paused mid-refetch on h2.
        triggerRotate.SetResult();
        await enteredRefetch.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(shape.IsUpToDate);
        Assert.Empty(shape.CurrentRows);
        Assert.Single(observedStates); // existing subscriber was NOT flashed with an intermediate empty state (N1)

        // Pre-rotation txid 500 was wiped from TxIdTracker, so awaiting 500 does not complete against stale history.
        using var cts = new CancellationTokenSource();
        var wipedTxWait = shape.WaitForTxIdAsync(500, cts.Token);
        Assert.False(wipedTxWait.IsCompleted);
        cts.Cancel();

        // GetRowsAsync() and a new subscriber mid-refetch both wait for the fresh h2 snapshot instead of getting stale h1 rows.
        var midRefetchRowsTask = shape.GetRowsAsync();
        var lateSubscriberStates = new List<ShapeState<FakeRunnerRow>>();
        using var lateSub = shape.Subscribe(new RecordingObserver<ShapeState<FakeRunnerRow>>(lateSubscriberStates));
        Assert.False(midRefetchRowsTask.IsCompleted);
        Assert.Empty(lateSubscriberStates);

        allowRefetchComplete.SetResult();
        var freshRows = await midRefetchRowsTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("after-rotate", Assert.Single(freshRows).Label);
        Assert.Equal(2, observedStates.Count);
        Assert.True(observedStates[1].IsReset);
        Assert.Single(lateSubscriberStates);
        Assert.Equal("after-rotate", Assert.Single(lateSubscriberStates[0].Rows).Label);
    }

    [Fact]
    public async Task SubsetSnapshotXmax_DoesNotPrematurelySatisfy_WaitForTxIdAsync()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var liveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(
                    ctx.Response,
                    $$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"10","xmin":"100","xmax":"999","xip_list":[]},"data":[{{{FakeElectric.Insert("r1", r1, "subset-row")}}}]}""");
                return;
            }

            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h1");
                return;
            }

            if (ctx.Request.Query["offset"] == "0_2")
            {
                await FakeElectric.HangAsync(ctx);
                return;
            }

            await liveGate.Task.WaitAsync(ctx.RequestAborted);
            await FakeElectric.WriteJsonAsync(
                ctx,
                $$$"""[{"key":"r2","headers":{"operation":"insert","txids":[750]},"value":{"id":"{{{r2}}}","label":"outside-subset","status":"idle","active_count":"0"}},{{{FakeElectric.UpToDate}}}]""",
                handle: "h1",
                offset: "0_2",
                cursor: "c2",
                schema: ctx.Request.Query.ContainsKey("live") ? null : FakeElectric.RunnerSchema);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>(new ShapeStreamOptions { Table = "runners", Log = LogMode.ChangesOnly }));
        await shape.GetRowsAsync();

        // Subset snapshot has xmax=999 (> 750), yet txid 750 touched a row outside that subset and hasn't arrived yet!
        await shape.RequestSnapshotAsync(new SubsetParams { Where = "label = 'subset-row'" });
        var wait750 = shape.WaitForTxIdAsync(750);
        Assert.False(wait750.IsCompleted);

        liveGate.SetResult();
        await wait750.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(shape.CurrentRows, r => r.Id == r2);
    }

    [Fact]
    public async Task UserCallbackException_InOnFailedAttempt_OrOnError_SetsError_NotifiesOnError_AndDoesNotAbortClientDisposeAsync()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["table"] == "healthy")
            {
                if (ctx.Request.Query["live"] != "true")
                {
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
                    return;
                }

                await FakeElectric.HangAsync(ctx);
                return;
            }

            ctx.Response.StatusCode = ctx.Request.Query["table"] == "fail_attempt" ? 503 : 400;
        });

        var client = server.CreateElectricClient(o =>
        {
            o.TypeInfoResolver = TestElectricJsonContext.Default;
            o.Backoff = new BackoffOptions
            {
                InitialDelay = TimeSpan.FromMilliseconds(5),
                MaxDelay = TimeSpan.FromMilliseconds(10),
                OnFailedAttempt = _ => throw new InvalidOperationException("OnFailedAttempt boom"),
            };
        });

        var failAttemptStream = client.GetShapeStream(new ShapeStreamOptions { Table = "fail_attempt" });
        Exception? seenFailAttemptError = null;
        var failAttemptCompleted = false;
        using var sub1 = failAttemptStream.Subscribe(
            (_, _) => ValueTask.CompletedTask,
            err => seenFailAttemptError = err,
            () => failAttemptCompleted = true);

        // OnError throwing an internal OperationCanceledException (when stream ct was NOT cancelled) also stops with Error.
        var failOnErrorStream = client.GetShapeStream(new ShapeStreamOptions
        {
            Table = "fail_onerror",
            OnError = (_, _) => throw new OperationCanceledException("internal handler timeout"),
        });
        Exception? seenOnError = null;
        var onErrorCompleted = false;
        using var sub2 = failOnErrorStream.Subscribe(
            (_, _) => ValueTask.CompletedTask,
            err => seenOnError = err,
            () => onErrorCompleted = true);

        // Keep a healthy live stream in the same client to prove DisposeAsync disposes ALL streams without aborting partway.
        var healthyShape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("healthy"));
        using var sub3 = healthyShape.Subscribe(_ => { });
        await healthyShape.GetRowsAsync();

        await failAttemptStream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await failOnErrorStream.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(failAttemptCompleted);
        Assert.NotNull(failAttemptStream.Error);
        Assert.IsType<InvalidOperationException>(seenFailAttemptError);
        Assert.Equal("OnFailedAttempt boom", seenFailAttemptError!.Message);

        Assert.False(onErrorCompleted);
        Assert.NotNull(failOnErrorStream.Error);
        Assert.NotNull(seenOnError);

        await client.DisposeAsync();
        await healthyShape.Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(healthyShape.Stream.Completion.IsCompleted);
    }

    [Fact]
    public async Task SecondShapeContract_AndShapeAfterStartedRawStream_BothSeeFullInitialHistory()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r1", r1, "initial-row", active: 7)},{FakeElectric.UpToDate}]",
                    offset: "0_1",
                    cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var opts = new ShapeStreamOptions { Table = "runners" };

        // Case A: Raw stream starts and consumes -1 before GetShape is ever called on those options.
        var rawStream = client.GetShapeStream(opts);
        var sawRawUpToDate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rawSub = rawStream.Subscribe((msgs, _) =>
        {
            if (msgs.Any(m => m is ControlMessage { Control: ControlMessage.UpToDate }))
            {
                sawRawUpToDate.TrySetResult();
            }

            return ValueTask.CompletedTask;
        });
        await sawRawUpToDate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var firstShape = client.GetShape(opts, TestElectricJsonContext.Default.FakeRunnerRow);
        Assert.Same(rawStream, firstShape.Stream);
        var firstRows = await firstShape.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("initial-row", Assert.Single(firstRows).Label);

        // Case B: A second Shape on the exact same options with a different JsonTypeInfo contract shares the stream and gets all initial rows!
        var secondContext = new TestElectricJsonContext(new System.Text.Json.JsonSerializerOptions());
        var secondShape = client.GetShape(opts, secondContext.FakeRunnerRow);
        Assert.NotSame(firstShape, secondShape);
        Assert.Same(rawStream, secondShape.Stream);
        Assert.Same(client.GetShapeStream(opts), secondShape.Stream);
        var secondRows = await secondShape.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("initial-row", Assert.Single(secondRows).Label);

        // Case C: A completed non-live cached stream also shares the same ShapeStream and restarts cleanly for a new Shape contract!
        var nonLiveOpts = new ShapeStreamOptions { Table = "runners", Live = false };
        var firstNonLive = client.GetShape(nonLiveOpts, TestElectricJsonContext.Default.FakeRunnerRow);
        var firstNonLiveRows = await firstNonLive.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("initial-row", Assert.Single(firstNonLiveRows).Label);
        await firstNonLive.Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        var secondNonLive = client.GetShape(nonLiveOpts, secondContext.FakeRunnerRow);
        Assert.Same(firstNonLive.Stream, secondNonLive.Stream);
        Assert.Same(client.GetShapeStream(nonLiveOpts), secondNonLive.Stream);
        var secondNonLiveRows = await secondNonLive.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("initial-row", Assert.Single(secondNonLiveRows).Label);
    }

    [Fact]
    public async Task DisposingUserOwnedStream_CompletesSubscribers_AndUnblocksPendingShapeReads()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            gate.TrySetResult();
            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var userStream = client.CreateShapeStream(new ShapeStreamOptions { Table = "runners" });
        var completedCount = 0;
        using var rawSub = userStream.Subscribe((_, _) => ValueTask.CompletedTask, onCompleted: () => Interlocked.Increment(ref completedCount));
        using var shape = new Shape<FakeRunnerRow>(userStream, TestElectricJsonContext.Default.FakeRunnerRow);
        var pendingRows = shape.GetRowsAsync();

        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await userStream.DisposeAsync();

        Assert.Equal(1, Volatile.Read(ref completedCount));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pendingRows.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task IdleSuspendedShape_MarksIsUpToDateFalse_WhileKeepingCachedRows_SoPreloadAwaitsCatchUp()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var catchUpCount = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]", offset: "0_0", cursor: "c1");
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                Interlocked.Increment(ref catchUpCount);
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r2", r2, "written-while-idle")},{FakeElectric.UpToDate}]", offset: "1_0", cursor: "c2");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default, time: time);
        var def = new ShapeDefinition<FakeRunnerRow>("runners");

        var shape = client.GetShape(def);
        using (shape.Subscribe(_ => { }))
        {
            await shape.GetRowsAsync();
            await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true"));
        }

        // Advance past the 30s idle disconnect window.
        time.Step(TimeSpan.FromSeconds(35));
        Assert.True(shape.Stream.IsSuspendedForIdle);
        Assert.False(shape.IsConnected);
        Assert.False(shape.IsUpToDate);
        Assert.False(shape.Stream.IsUpToDate);
        Assert.Single(shape.CurrentRows); // cached rows remain available for synchronous stale-while-revalidate reads

        // PreloadShapeAsync / GetRowsAsync must NOT return the stale 1-row snapshot; it resumes and awaits the catch-up!
        var preloaded = await client.PreloadShapeAsync(def.Options, def.TypeInfo).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(preloaded.IsUpToDate);
        Assert.Equal(2, preloaded.CurrentRows.Count);
        Assert.Contains(preloaded.CurrentRows, r => r.Label == "written-while-idle");
        Assert.True(Volatile.Read(ref catchUpCount) >= 1);
    }

    [Fact]
    public async Task FastLoopReset_AndStaleSelfHealReset_EmitMustRefetch_RemovingDeletedRowsFromShape()
    {
        var rOld = Guid.NewGuid();
        var rFresh = Guid.NewGuid();
        var phase = 0;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var p = Volatile.Read(ref phase);
            if (p == 0)
            {
                if (ctx.Request.Query["live"] != "true")
                {
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $"[{FakeElectric.Insert("r_old", rOld, "will-be-deleted")},{FakeElectric.UpToDate}]",
                        handle: "h1",
                        offset: "0_1",
                        cursor: "c1");
                    return;
                }

                Interlocked.Exchange(ref phase, 1);
                ctx.Response.StatusCode = 409;
                ctx.Response.Headers["electric-handle"] = "h2";
                return;
            }

            // Simulate CDN serving stale h1 for the 3 cache-busted retries, then succeeding on the self-heal reset (no expired_handle) with h3!
            if (ctx.Request.Query.ContainsKey("expired_handle"))
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r_old", rOld, "will-be-deleted")},{FakeElectric.UpToDate}]",
                    handle: "h1",
                    offset: "0_1",
                    cursor: "c1");
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r_fresh", rFresh, "only-survivor")},{FakeElectric.UpToDate}]",
                    handle: "h3",
                    offset: "0_2",
                    cursor: "c3");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
        System.Collections.Immutable.ImmutableDictionary<Guid, FakeRunnerRow>? latestIndex = null;
        using var indexSub = shape.IndexBy(r => r.Id).Subscribe(idx => latestIndex = idx);

        // The index is published just after the rows it is built from, so wait for it, not for the rows.
        await TestExtensions.WaitUntilAsync(() => Volatile.Read(ref latestIndex)?.ContainsKey(rFresh) == true);
        Assert.Single(shape.CurrentRows);
        Assert.Equal(rFresh, shape.CurrentRows[0].Id);
        Assert.NotNull(latestIndex);
        Assert.False(latestIndex!.ContainsKey(rOld));
        Assert.True(latestIndex.ContainsKey(rFresh));
    }

    [Fact]
    public async Task StreamSubscriber_ReentrancyThrowsImmediatelyInsteadOfDeadlocking_AndRepeatedErrorReadsPreserveStackTrace()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["table"] == "failing")
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var stream = client.CreateShapeStream(new ShapeStreamOptions { Table = "runners", Log = LogMode.ChangesOnly });
        var checksDone = new TaskCompletionSource<(Exception? Snap, Exception? Refresh, Exception? Tx)>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub = stream.Subscribe(async (_, _) =>
        {
            var snapEx = await Record.ExceptionAsync(() => stream.RequestSnapshotAsync(new SubsetParams { Where = "1=1" }));
            var refreshEx = await Record.ExceptionAsync(() => stream.ForceDisconnectAndRefreshAsync());
            var txEx = await Record.ExceptionAsync(() => stream.WaitForTxIdAsync(1));
            checksDone.TrySetResult((snapEx, refreshEx, txEx));
        });

        var (snap, refresh, tx) = await checksDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<InvalidOperationException>(snap);
        Assert.IsType<InvalidOperationException>(refresh);
        Assert.IsType<InvalidOperationException>(tx);
        await stream.DisposeAsync();

        // Repeated calls to GetRowsAsync() on a failed shape preserve the original throw site via ExceptionDispatchInfo.
        var failingShape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("failing"));
        var ex1 = await Assert.ThrowsAsync<ElectricFetchException>(() => failingShape.GetRowsAsync());
        var ex2 = await Assert.ThrowsAsync<ElectricFetchException>(() => failingShape.GetRowsAsync());
        Assert.Contains("RequestLongPollAsync", ex1.StackTrace);
        Assert.Contains("RequestLongPollAsync", ex2.StackTrace);
    }

    [Fact]
    public async Task StateMachines_KeepSnapshotPausedAcrossIdleToggle_AndRejectSnapshotAfterFaultOrNonLiveCompletion()
    {
        var snapshotCalls = 0;
        var allowSnapshotComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshotEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                Interlocked.Increment(ref snapshotCalls);
                snapshotEntered.TrySetResult();
                await allowSnapshotComplete.Task.WaitAsync(ctx.RequestAborted);
                ctx.Response.ContentType = "application/json";
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "0_1";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(
                    ctx.Response,
                    """{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"2","xip_list":[]},"data":[]}""",
                    ctx.RequestAborted);
                return;
            }

            if (ctx.Request.Query["table"] == "forbidden")
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h1", offset: "0_1", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);

        // 1. Overlapping SuspendForIdle + ResumeFromIdle while a snapshot is in flight keeps IsPaused == true until the snapshot completes
        await using (var liveStream = client.CreateShapeStream(new ShapeStreamOptions { Table = "runners", Log = LogMode.ChangesOnly }))
        {
            using var sub = liveStream.Subscribe((_, _) => ValueTask.CompletedTask);
            await TestExtensions.WaitUntilAsync(() => liveStream.IsUpToDate);

            var snapTask = liveStream.RequestSnapshotAsync(new SubsetParams { Where = "1=1" });
            await snapshotEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(liveStream.IsPaused);

            liveStream.SuspendForIdle();
            liveStream.ResumeFromIdle();
            Assert.True(liveStream.IsPaused);

            allowSnapshotComplete.TrySetResult();
            await snapTask;
            Assert.False(liveStream.IsPaused);
        }

        var callsBeforeTerminalChecks = Volatile.Read(ref snapshotCalls);

        // 2. Faulted stream rethrows its stopping error on RequestSnapshotAsync without issuing an HTTP snapshot request
        await using (var faultedStream = client.CreateShapeStream(new ShapeStreamOptions { Table = "forbidden", Log = LogMode.ChangesOnly }))
        {
            using var sub = faultedStream.Subscribe((_, _) => ValueTask.CompletedTask);
            await faultedStream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(faultedStream.Error);

            await Assert.ThrowsAsync<ElectricFetchException>(() =>
                faultedStream.RequestSnapshotAsync(new SubsetParams { Where = "1=1" }));
            Assert.Equal(callsBeforeTerminalChecks, Volatile.Read(ref snapshotCalls));
        }

        // 3. Completed non-live stream rejects RequestSnapshotAsync without issuing an HTTP snapshot request
        await using (var nonLiveStream = client.CreateShapeStream(new ShapeStreamOptions { Table = "runners", Log = LogMode.ChangesOnly, Live = false }))
        {
            using var sub = nonLiveStream.Subscribe((_, _) => ValueTask.CompletedTask);
            await nonLiveStream.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                nonLiveStream.RequestSnapshotAsync(new SubsetParams { Where = "1=1" }));
            Assert.Equal(callsBeforeTerminalChecks, Volatile.Read(ref snapshotCalls));
        }
    }

    [Fact]
    public async Task StaleCacheBuster_SurvivesTransientFailureAfter409_UntilCleanResponseArrives()
    {
        var step = 0;
        var post409SuccessHadCacheBuster = false;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var currentStep = Interlocked.Increment(ref step);
            if (currentStep == 1)
            {
                ctx.Response.StatusCode = 409;
                ctx.Response.Headers["electric-handle"] = "h2";
                return;
            }

            if (currentStep == 2)
            {
                // Transient 503 after 409: BuildRequestAsync already ran, so the NEXT retry must still carry cache-buster!
                ctx.Response.StatusCode = 503;
                return;
            }

            if (currentStep == 3)
            {
                post409SuccessHadCacheBuster = ctx.Request.Query.ContainsKey("cache-buster");
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h2", offset: "0_1", cursor: "c2");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o =>
        {
            o.TypeInfoResolver = TestElectricJsonContext.Default;
            o.Backoff = new BackoffOptions { InitialDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(10) };
        });

        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
        await shape.GetRowsAsync();
        Assert.True(post409SuccessHadCacheBuster);
    }

    [Fact]
    public async Task SseOffset_CommitsOnlyAfterUpToDate_AndNeverRewindsSubTransactionOpOffset()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var r3 = Guid.NewGuid();
        var r4 = Guid.NewGuid();
        var step = 0;
        var reconnectOffsetAfterDrop = string.Empty;
        var reconnectOffsetAfterMultiOpLiveTx = string.Empty;
        var sawPostLiveTxReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondSseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var currentStep = Interlocked.Increment(ref step);
            if (currentStep == 1)
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r1", r1, "first")},{FakeElectric.UpToDate}]",
                    handle: "h1",
                    offset: "10_0",
                    cursor: "c1");
                return;
            }

            if (currentStep == 2)
            {
                // SSE #1: header says 11_2, sends partial insert without up-to-date, then drops!
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "11_2";
                ctx.Response.Headers["electric-cursor"] = "c2";
                ctx.Response.ContentType = "text/event-stream";
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(
                    ctx.Response,
                    $"data: {FakeElectric.Insert("r2", r2, "second")}\n\n");
                await ctx.Response.Body.FlushAsync();
                return;
            }

            if (currentStep == 3)
            {
                reconnectOffsetAfterDrop = ctx.Request.Query["offset"].ToString();
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "11_2";
                ctx.Response.Headers["electric-cursor"] = "c3";
                ctx.Response.ContentType = "text/event-stream";

                // Batch 1: multi-op transaction at LSN 11 whose header offset is 11_2; global_last_seen_lsn=11 must NOT rewind to 11_0!
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(
                    ctx.Response,
                    $"data: {FakeElectric.Insert("r2", r2, "second")}\n\n" +
                    "data: {\"headers\":{\"control\":\"up-to-date\",\"global_last_seen_lsn\":\"11\"}}\n\n");
                await ctx.Response.Body.FlushAsync();

                await allowSecondSseBatch.Task.WaitAsync(ctx.RequestAborted);

                // Batch 2 on the same open SSE connection: multi-op transaction at LSN 15 (ops 0 and 2) after header 11_2 is stale!
                // Closing the SSE stream afterwards must reconnect at 15_2, NOT 15_0!
                var op0 = $$$"""{"key":"r3","headers":{"operation":"insert","lsn":"15","op_position":0},"value":{"id":"{{{r3}}}","label":"third","status":"idle","active_count":"0"}}""";
                var op2 = $$$"""{"key":"r4","headers":{"operation":"insert","lsn":"15","op_position":2},"value":{"id":"{{{r4}}}","label":"fourth","status":"idle","active_count":"0"}}""";
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(
                    ctx.Response,
                    $"data: {op0}\n\ndata: {op2}\n\n" +
                    "data: {\"headers\":{\"control\":\"up-to-date\",\"global_last_seen_lsn\":\"15\"}}\n\n");
                await ctx.Response.Body.FlushAsync();
                return;
            }

            if (currentStep == 4)
            {
                reconnectOffsetAfterMultiOpLiveTx = ctx.Request.Query["offset"].ToString();
                sawPostLiveTxReconnect.TrySetResult();
                await FakeElectric.HangAsync(ctx);
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeStreamOptions { Table = "runners", LiveSse = true }, TestElectricJsonContext.Default.FakeRunnerRow);

        await shape.NextStateAsync(s => s.IsUpToDate && s.Rows.Any(r => r.Label == "second"));
        Assert.Equal("10_0", reconnectOffsetAfterDrop);
        Assert.Equal(new Offset("11_2"), shape.Stream.LastOffset);

        allowSecondSseBatch.TrySetResult();
        await shape.NextStateAsync(s => s.IsUpToDate && s.Rows.Any(r => r.Label == "fourth"));
        Assert.Equal(new Offset("15_2"), shape.Stream.LastOffset);

        await sawPostLiveTxReconnect.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("15_2", reconnectOffsetAfterMultiOpLiveTx);
    }

    [Fact]
    public async Task Initial204NoContent_DoesNotFreezeEmptySchema_BeforeFirstSchemaHeaderArrives()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                ctx.Response.StatusCode = 204;
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "0_0";
                ctx.Response.Headers["electric-up-to-date"] = "";
                return;
            }

            if (i == 1)
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r1", r1, "typed-after-204", active: 42)},{FakeElectric.UpToDate}]",
                    handle: "h1",
                    offset: "0_1",
                    cursor: "c1",
                    schema: FakeElectric.RunnerSchema);
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));

        var state = await shape.NextStateAsync(s => s.IsUpToDate && s.Rows.Count == 1);
        Assert.Equal(42, state.Rows[0].ActiveCount);
    }

    [Fact]
    public async Task IndexBy_PreservesSurvivingRow_WhenDuplicateDomainKeysUpdateOrDelete()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var id4 = Guid.NewGuid();
        var stepGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepGate3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepGate4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepGate5 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $"[{FakeElectric.Insert("e1", id1, "runner-one", status: "idle")},{FakeElectric.UpToDate}]",
                        offset: "0_1",
                        cursor: "c1");
                    break;
                case 1:
                    // Add e2 and e3 onto "idle" -> 3 rows share "idle", and "runner-three" (e3) is the displayed row!
                    await stepGate1.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $"[{FakeElectric.Insert("e2", id2, "runner-two", status: "idle")},{FakeElectric.Insert("e3", id3, "runner-three", status: "idle")},{FakeElectric.UpToDate}]",
                        offset: "0_2",
                        cursor: "c2",
                        schema: null);
                    break;
                case 2:
                    // Delete hidden duplicate e1 -> "idle" MUST keep showing "runner-three" (NOT replace it with "runner-two")!
                    await stepGate2.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"e1","headers":{"operation":"delete"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_3",
                        cursor: "c3",
                        schema: null);
                    break;
                case 3:
                    // Move hidden duplicate e2 from "idle" to "busy" -> "idle" STILL shows "runner-three", "busy" shows "runner-two"!
                    await stepGate3.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"e2","headers":{"operation":"update"},"value":{"id":"{{{id2}}}","status":"busy"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_4",
                        cursor: "c4",
                        schema: null);
                    break;
                case 4:
                    // Insert e4 onto "busy" (now "busy" shows "runner-four"), then delete visible e4 -> "busy" falls back to "runner-two"!
                    await stepGate4.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{{{FakeElectric.Insert("e4", id4, "runner-four", status: "busy")}}},{"key":"e4","headers":{"operation":"delete"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_5",
                        cursor: "c5",
                        schema: null);
                    break;
                case 5:
                    // Delete e3 (the last "idle" row) -> "idle" is removed cleanly!
                    await stepGate5.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"e3","headers":{"operation":"delete"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_6",
                        cursor: "c6",
                        schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
        var emissions = new List<System.Collections.Immutable.ImmutableDictionary<string, FakeRunnerRow>>();
        using var sub = shape.IndexBy(r => r.Status).Subscribe(new RecordingObserver<System.Collections.Immutable.ImmutableDictionary<string, FakeRunnerRow>>(emissions));

        Task WaitForEmissionCountAsync(int expectedCount) =>
            TestExtensions.WaitUntilAsync(() =>
            {
                lock (emissions)
                {
                    return emissions.Count >= expectedCount;
                }
            });

        await WaitForEmissionCountAsync(1);
        lock (emissions)
        {
            Assert.Single(emissions);
            Assert.Equal("runner-one", emissions[^1]["idle"].Label);
        }

        stepGate1.SetResult();
        await WaitForEmissionCountAsync(2);
        lock (emissions)
        {
            Assert.Equal(2, emissions.Count);
            Assert.Equal("runner-three", emissions[^1]["idle"].Label);
        }

        // Deleting hidden duplicate e1 among 3 duplicates must NOT replace the displayed "runner-three"!
        stepGate2.SetResult();
        await WaitForEmissionCountAsync(3);
        lock (emissions)
        {
            Assert.Equal(3, emissions.Count);
            Assert.Equal("runner-three", emissions[^1]["idle"].Label);
        }

        // Moving hidden duplicate e2 to "busy" keeps "runner-three" on "idle" and adds "runner-two" on "busy"!
        stepGate3.SetResult();
        await WaitForEmissionCountAsync(4);
        lock (emissions)
        {
            Assert.Equal(4, emissions.Count);
            var dict = emissions[^1];
            Assert.Equal("runner-three", dict["idle"].Label);
            Assert.Equal("runner-two", dict["busy"].Label);
        }

        // Deleting displayed e4 falls back to surviving e2 ("runner-two")!
        stepGate4.SetResult();
        await WaitForEmissionCountAsync(5);
        lock (emissions)
        {
            Assert.Equal(5, emissions.Count);
            var dict = emissions[^1];
            Assert.Equal("runner-three", dict["idle"].Label);
            Assert.Equal("runner-two", dict["busy"].Label);
        }

        // Deleting the last "idle" row (e3) removes "idle"!
        stepGate5.SetResult();
        await WaitForEmissionCountAsync(6);
        lock (emissions)
        {
            Assert.Equal(6, emissions.Count);
            var dict = emissions[^1];
            Assert.False(dict.ContainsKey("idle"));
            Assert.Equal("runner-two", dict["busy"].Label);
        }
    }

    [Fact]
    public async Task AttachingSecondShapeContract_DiscardsAlreadyReadInFlightResponse_AndReplaysFullLog()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var tailBodyReadTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTailParseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptedOnce = 0;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var reqOffset = ctx.Request.Query["offset"].ToString();
            if (reqOffset == "-1")
            {
                // Before r2 is live, initial log has r1; on replay (after interceptedOnce == 1), initial log has BOTH r1 and r2!
                var body = Volatile.Read(ref interceptedOnce) == 0
                    ? $"[{FakeElectric.Insert("r1", r1, "initial-row")},{FakeElectric.UpToDate}]"
                    : $"[{FakeElectric.Insert("r1", r1, "initial-row")},{FakeElectric.Insert("r2", r2, "tail-row")},{FakeElectric.UpToDate}]";
                var off = Volatile.Read(ref interceptedOnce) == 0 ? "0_1" : "0_2";
                await FakeElectric.WriteJsonAsync(ctx, body, handle: "h1", offset: off, cursor: "c1");
                return;
            }

            if (reqOffset == "0_1")
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r2", r2, "tail-row")},{FakeElectric.UpToDate}]",
                    handle: "h1",
                    offset: "0_2",
                    cursor: "c2",
                    schema: null);
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var opts = new ShapeStreamOptions
        {
            Table = "runners",
            Transformer = row =>
            {
                if (row["label"]?.GetValue<string>() == "tail-row" && Interlocked.Exchange(ref interceptedOnce, 1) == 0)
                {
                    tailBodyReadTcs.TrySetResult();
                    releaseTailParseGate.Task.GetAwaiter().GetResult();
                }

                return row;
            },
        };

        var firstShape = client.GetShape(opts, TestElectricJsonContext.Default.FakeRunnerRow);
        var initialFirstRows = await firstShape.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("initial-row", Assert.Single(initialFirstRows).Label);

        // Wait until the live request at offset=0_1 has ALREADY read its body and is inside ParseBatch!
        await tailBodyReadTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Attach a second row contract while that pre-reset 0_2 response is already read in memory!
        var secondContext = new TestElectricJsonContext(new System.Text.Json.JsonSerializerOptions());
        var secondShape = client.GetShape(opts, secondContext.FakeRunnerRow);
        releaseTailParseGate.TrySetResult();

        var secondState = await secondShape.NextStateAsync(s => s.IsUpToDate && s.Rows.Count == 2);
        var firstState = await firstShape.NextStateAsync(s => s.IsUpToDate && s.Rows.Count == 2);

        Assert.Equal(["initial-row", "tail-row"], secondState.Rows.Select(r => r.Label).OrderBy(x => x).ToArray());
        Assert.Equal(["initial-row", "tail-row"], firstState.Rows.Select(r => r.Label).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task FetchSnapshotAsync_UsesConsistentHandleAndOffsetSnapshot()
    {
        var r1 = Guid.NewGuid();
        string? snapshotHandle = null;
        string? snapshotOffset = null;

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                snapshotHandle = ctx.Request.Query["handle"];
                snapshotOffset = ctx.Request.Query["offset"];
                ctx.Response.Headers["electric-handle"] = "h-snap";
                ctx.Response.Headers["electric-offset"] = "0_5";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(
                    ctx.Response,
                    $$$"""{"metadata":{"xmin":"1","xmax":"2","xip_list":[]},"data":[{{{FakeElectric.Insert("r1", r1, "snap-row")}}}]}""");
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", handle: "h-snap", offset: "0_5", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeStreamOptions { Table = "runners", Log = LogMode.ChangesOnly }, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetRowsAsync();

        var snap = await shape.Stream.FetchSnapshotAsync(new SubsetParams { Where = "status = 'idle'" });
        Assert.Equal("h-snap", snapshotHandle);
        Assert.Equal("0_5", snapshotOffset);
        Assert.Single(snap.Data);
    }

    private sealed class RecordingObserver<T>(List<T> sink) : IObserver<T>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(T value)
        {
            lock (sink)
            {
                sink.Add(value);
            }
        }
    }
}
