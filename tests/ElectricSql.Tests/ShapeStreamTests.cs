using System.Net;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace ElectricSql.Tests;

public sealed class ShapeStreamTests
{
    private static readonly ShapeStreamOptions Runners = new() { Table = "runners" };

    [Fact]
    public async Task LongPoll_InitialSyncAndLiveUpdates_MergePartialRows_AndSendCursor()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();

        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    // Page 1 is not up to date: nothing may be published yet.
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha", active: 1)}]", offset: "0_0");
                    break;
                case 1:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r2", r2, "beta")},{FakeElectric.UpToDate}]", offset: "0_1");
                    break;
                case 2:
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r1","headers":{"operation":"update"},"value":{"id":"{{{r1}}}","status":"busy","active_count":"3"}},{"key":"r2","headers":{"operation":"delete"},"value":{"id":"{{{r2}}}"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "1_0",
                        cursor: "c1",
                        schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);

        var first = await shape.NextStateAsync(s => s.IsUpToDate);
        Assert.Equal(2, first.Value.Count);
        Assert.Equal(1, first.Value["r1"].ActiveCount);

        var second = await shape.NextStateAsync(s => s.Value.Count == 1);
        var row = Assert.Single(second.Rows);
        Assert.Equal("alpha", row.Label); // kept from the insert
        Assert.Equal("busy", row.Status);
        Assert.Equal(3, row.ActiveCount);
        Assert.Contains(second.Changes, c => c.Operation == ChangeOperation.Delete && c.Key == "r2");

        await TestExtensions.WaitUntilAsync(() => server.Requests.Count >= 4);
        var requests = server.Requests.ToArray();
        Assert.Equal("-1", requests[0]["offset"]);
        Assert.Null(requests[0]["live"]);
        Assert.Equal("0_0", requests[1]["offset"]);
        Assert.Equal("h1", requests[1]["handle"]);
        Assert.Equal("true", requests[2]["live"]);
        Assert.Equal("", requests[2]["cursor"]);
        Assert.Equal("1_0", requests[3]["offset"]);
        Assert.Equal("c1", requests[3]["cursor"]);
        Assert.Equal("full", requests[0]["log"]);
    }

    [Fact]
    public async Task DroppedResponseBody_DoesNotAdvanceOffset()
    {
        var r1 = Guid.NewGuid();
        var initialAttempts = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["offset"] != "-1")
            {
                await FakeElectric.HangAsync(ctx);
                return;
            }

            if (Interlocked.Increment(ref initialAttempts) == 1)
            {
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "9_9";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                await ctx.Response.WriteAsync("[" + FakeElectric.Insert("r1", r1, "alpha"));
                await ctx.Response.Body.FlushAsync();
                ctx.Abort();
                return;
            }

            await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]", offset: "0_0");
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);

        var state = await shape.NextStateAsync(s => s.IsUpToDate);
        Assert.Equal("alpha", state.Value["r1"].Label);
        Assert.Equal(2, initialAttempts); // retried from -1, not from the 9_9 of the dropped response
    }

    [Fact]
    public async Task ClientError_StopsStream_AndSurfacesError()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"message":"Invalid where clause"}""");
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(new ShapeStreamOptions { Table = "runners", Where = "nope(" }, TestElectricJsonContext.Default.FakeRunnerRow);

        var errored = shape.IndexBy(r => r.Id).ToTask();
        var error = await Assert.ThrowsAsync<ElectricFetchException>(() => errored.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(HttpStatusCode.BadRequest, error.Status);
        Assert.Equal("Invalid where clause", error.Json?["message"]?.GetValue<string>());

        await shape.Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(error, shape.Error);
        Assert.True(shape.Current.IsError);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task OnError_CanRetryWithRefreshedHeaders()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Headers.Authorization != "Bearer fresh")
            {
                ctx.Response.StatusCode = 401;
                return;
            }

            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        var errors = 0;
        await using var client = server.CreateElectricClient();
        var options = new ShapeStreamOptions
        {
            Table = "runners",
            Headers = new Dictionary<string, RequestValue> { ["Authorization"] = "Bearer stale" },
            OnError = (error, _) =>
            {
                Interlocked.Increment(ref errors);
                return ValueTask.FromResult(error is ElectricFetchException { Status: HttpStatusCode.Unauthorized }
                    ? new RetryOptions { Headers = new Dictionary<string, RequestValue> { ["Authorization"] = RequestValue.From(() => "Bearer fresh") } }
                    : null);
            },
        };

        var rows = await client.GetShape(options, TestElectricJsonContext.Default.FakeRunnerRow).GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(rows);
        Assert.Equal(1, errors);
    }

    [Fact]
    public async Task Conflict_ResetsShape_AndRefetchesWithNewHandle()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("a", a, "old")},{FakeElectric.UpToDate}]", handle: "h1");
                    break;
                case 1:
                    ctx.Response.StatusCode = 409;
                    ctx.Response.Headers["electric-handle"] = "h2";
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""[{"headers":{"control":"must-refetch"}}]""");
                    break;
                case 2:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("b", b, "new")},{FakeElectric.UpToDate}]", handle: "h2");
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(new ShapeStreamOptions { Table = "runners", Where = "label <> 'x'" }, TestElectricJsonContext.Default.FakeRunnerRow);
        var states = new List<ShapeState<FakeRunnerRow>>();
        using var sub = shape.Subscribe(s => { lock (states) { states.Add(s); } });

        var final = await shape.NextStateAsync(s => s.Value.ContainsKey("b"));
        Assert.Equal("new", Assert.Single(final.Rows).Label);
        Assert.True(final.IsReset);

        var refetch = server.Requests.ElementAt(2);
        Assert.Equal("-1", refetch["offset"]);
        Assert.Equal("h2", refetch["handle"]);
        Assert.Equal("h1", refetch["expired_handle"]);
        Assert.NotNull(refetch["cache-buster"]);
    }

    [Fact]
    public async Task Sse_BuffersUntilUpToDate_AndResumesFromGlobalLastSeenLsn()
    {
        var r1 = Guid.NewGuid();
        var events = System.Threading.Channels.Channel.CreateUnbounded<string?>();

        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (ctx.Request.Query["live_sse"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]", offset: "0_0");
                return;
            }

            ctx.Response.Headers["electric-handle"] = "h1";
            ctx.Response.Headers["electric-offset"] = ctx.Request.Query["offset"].ToString();
            ctx.Response.Headers["electric-cursor"] = "c1";
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.FlushAsync();
            await foreach (var payload in events.Reader.ReadAllAsync(ctx.RequestAborted))
            {
                if (payload is null)
                {
                    return; // server closes the connection
                }

                await ctx.Response.WriteAsync($"data: {payload}\n\n");
                await ctx.Response.Body.FlushAsync();
            }
        });

        await using var client = server.CreateElectricClient();
        var sseShape = client.GetShape(new ShapeStreamOptions { Table = "runners", LiveSse = true }, TestElectricJsonContext.Default.FakeRunnerRow);
        await sseShape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live_sse"] == "true"));
        var versionBefore = sseShape.Current.Version;

        events.Writer.TryWrite($$$"""{"key":"r1","headers":{"operation":"update"},"value":{"id":"{{{r1}}}","status":"busy"}}""");
        await Task.Delay(200);
        Assert.Equal(versionBefore, sseShape.Current.Version); // not applied before up-to-date

        var updated = sseShape.NextStateAsync(s => s.Value["r1"].Status == "busy");
        events.Writer.TryWrite("""{"headers":{"control":"up-to-date","global_last_seen_lsn":"1234"}}""");
        await updated;
        Assert.Equal("1234_0", sseShape.LastOffset.Value);

        events.Writer.TryWrite(null);
        await TestExtensions.WaitUntilAsync(() => server.Requests.Count(r => r["live_sse"] == "true") >= 2);
        var reconnect = server.Requests.Last(r => r["live_sse"] == "true");
        Assert.Equal("1234_0", reconnect["offset"]);
        Assert.Equal("c1", reconnect["cursor"]);
    }

    [Fact]
    public async Task Sse_ThatClosesImmediatelyWithoutData_FallsBackToLongPolling()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            if (ctx.Request.Query["live_sse"] == "true")
            {
                // A misconfigured proxy: SSE responses end at once with nothing in them.
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "0_0";
                ctx.Response.Headers["electric-cursor"] = "c1";
                ctx.Response.ContentType = "text/event-stream";
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var stream = client.GetShapeStream(Runners with { LiveSse = true });
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);

        await TestExtensions.WaitUntilAsync(() => stream.FellBackToLongPolling, 10000);
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true" && r["live_sse"] is null));
        Assert.Equal(3, server.Requests.Count(r => r["live_sse"] == "true"));
    }

    [Fact]
    public async Task Secret_IsSentAsQueryParameter_OrHeaderWhenConfigured()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
            await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]"));

        await using (var client = server.CreateElectricClient(o => o.Secret = "s3cret"))
        {
            await client.GetShape(Runners with { Live = false }, TestElectricJsonContext.Default.FakeRunnerRow).GetValueAsync();
        }

        var viaQuery = server.Requests.Last();
        Assert.Equal("s3cret", viaQuery["secret"]);
        Assert.False(viaQuery.Headers.ContainsKey("x-electric-secret"));

        await using (var client = server.CreateElectricClient(o =>
        {
            o.Secret = "s3cret";
            o.SecretHeaderName = "x-electric-secret";
        }))
        {
            await client.GetShape(Runners with { Live = false }, TestElectricJsonContext.Default.FakeRunnerRow).GetValueAsync();
        }

        var viaHeader = server.Requests.Last();
        Assert.Null(viaHeader["secret"]);
        Assert.Equal("s3cret", viaHeader.Headers["x-electric-secret"]);
    }

    [Fact]
    public async Task IndexBy_DifferentKeySelectorsOverOneShape_DoNotCollide()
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

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);

        var byId = await shape.IndexBy(r => r.Id).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var byLabel = await shape.IndexBy(r => r.Label).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(byId.ContainsKey(r1));
        Assert.True(byLabel.ContainsKey("alpha"));
        Assert.Single(server.Requests, r => r["offset"] == "-1");
    }

    [Fact]
    public async Task ColumnMapper_EncodesWhereAndColumns_AndDecodesRows()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
            await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha", active: 2)},{FakeElectric.UpToDate}]"));

        await using var client = server.CreateElectricClient();
        var options = new ShapeStreamOptions
        {
            Table = "runners",
            Where = "activeCount > $1 AND label <> 'activeCount'",
            WhereParams = ["1"],
            Columns = ["id", "label", "activeCount"],
            ColumnMapper = ColumnMapper.SnakeCamel,
            Live = false,
        };

        var row = Assert.Single(await client.GetShape(options, CamelJsonContext.Default.CamelRunnerRow).GetRowsAsync());
        Assert.Equal(2, row.ActiveCount);

        var request = server.Requests.Single();
        Assert.Equal("active_count > $1 AND label <> 'activeCount'", request["where"]);
        Assert.Equal("1", request["params[1]"]);
        Assert.Equal("\"id\",\"label\",\"active_count\"", request["columns"]);
    }

    [Fact]
    public async Task SubscriberException_DoesNotBreakStream()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]");
                    break;
                case 1:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r2", r2, "beta")},{FakeElectric.UpToDate}]", offset: "1_0", cursor: "c1", schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        using var throwing = shape.Subscribe(_ => throw new InvalidOperationException("consumer bug"));

        var state = await shape.NextStateAsync(s => s.Value.Count == 2);
        Assert.Null(state.Error);
    }

    [Fact]
    public async Task LiveRequestTimeout_ReconnectsHungRequest()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners with { LiveRequestTimeout = TimeSpan.FromMilliseconds(150) }, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync();

        await TestExtensions.WaitUntilAsync(() => server.Requests.Count(r => r["live"] == "true") >= 3);
        Assert.Null(shape.Error);
    }

    [Fact]
    public async Task ForceDisconnectAndRefresh_SendsCatchUpRequestWithoutLongPolling()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync();
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true"));

        await shape.Stream.ForceDisconnectAndRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var refresh = server.Requests.ElementAt(2);
        Assert.Null(refresh["live"]);
        Assert.Equal("c1", refresh["cursor"]);
    }

    [Fact]
    public async Task Dispose_DoesNotHoldTheStreamsLock_WhileCompletionCallbacksRun()
    {
        var snapshotRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__limit"))
            {
                snapshotRequested.TrySetResult();
            }
            else if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });
        await using var client = server.CreateElectricClient();
        var stream = client.CreateShapeStream(Runners with { Log = LogMode.ChangesOnly });
        var subscriberLock = new object();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = stream.Subscribe(
            (_, _) => ValueTask.CompletedTask,
            null,
            () =>
            {
                lock (subscriberLock)
                {
                    completed.TrySetResult();
                }
            });
        await TestExtensions.WaitUntilAsync(() => stream.IsUpToDate);

        // A snapshot in flight pauses the stream's loop, and cancelling a paused loop finishes it on the disposing thread.
        var snapshot = stream.RequestSnapshotAsync(new SubsetParams { Limit = 1, OrderBy = "id" });
        await snapshotRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        // A subscriber that reads the stream's state while holding its own lock, as LiveSet's coordinator does.
        Task dispose;
        lock (subscriberLock)
        {
            dispose = Task.Run(stream.Dispose);
            Thread.Sleep(200);
            var readable = new Thread(() => _ = stream.LastOffset) { IsBackground = true };
            readable.Start();
            Assert.True(readable.Join(TimeSpan.FromSeconds(5)), "Dispose holds the stream's lock while a callback waits.");
        }

        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => snapshot.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RequestSnapshot_InjectsRows_AndSkipsLiveChangesAlreadyInSnapshot()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var liveSent = 0;
        var snapshotServed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "5_0";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$"""
                    {"metadata":{"snapshot_mark":7,"database_lsn":"100","xmin":"50","xmax":"60","xip_list":["55"]},
                     "data":[{{FakeElectric.Insert("r1", r1, "from-snapshot")}}]}
                    """);
                snapshotServed.TrySetResult();
                return;
            }

            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            // The stream reads on from where it was, not from the snapshot's offset (5_0): changes in between may belong to
            // rows this snapshot doesn't cover.
            if (ctx.Request.Query["offset"] == "0_0" && snapshotServed.Task.IsCompleted && Interlocked.Exchange(ref liveSent, 1) == 0)
            {
                // txid 40 < xmin: already visible in the snapshot, so it must be dropped. txid 70 is new.
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $$$"""
                    [{"key":"r1","headers":{"operation":"update","txids":[40]},"value":{"id":"{{{r1}}}","label":"stale"}},
                     {"key":"r2","headers":{"operation":"insert","txids":[70]},"value":{"id":"{{{r2}}}","label":"live","status":"idle","active_count":"0"}},
                     {{{FakeElectric.UpToDate}}}]
                    """,
                    offset: "6_0",
                    cursor: "c2");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners with { Log = LogMode.ChangesOnly }, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync();

        await shape.RequestSnapshotAsync(new SubsetParams { Where = "label = $1", Params = ["from-snapshot"], Limit = 10, OrderBy = "label" });

        var state = await shape.NextStateAsync(s => s.Value.ContainsKey("r2"));

        Assert.Equal("from-snapshot", state.Value["r1"].Label);

        var subsetRequest = server.Requests.Single(r => r["subset__where"] is not null);
        Assert.Equal("label = $1", subsetRequest["subset__where"]);
        Assert.Equal("""{"1":"from-snapshot"}""", subsetRequest["subset__params"]);
        Assert.Equal("10", subsetRequest["subset__limit"]);
        Assert.Equal("changes_only", subsetRequest["log"]);
    }

    [Fact]
    public async Task ClientCache_SharesStreamsForEqualOptions_AndEvicts()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) => await FakeElectric.HangAsync(ctx));
        await using var client = server.CreateElectricClient();

        var a = client.GetShapeStream(new ShapeStreamOptions { Table = "runners", WhereParams = ["1"] });
        var b = client.GetShapeStream(new ShapeStreamOptions { Table = "runners", WhereParams = ["1"] });
        var c = client.GetShapeStream(new ShapeStreamOptions { Table = "runners", WhereParams = ["2"] });
        Assert.Same(a, b);
        Assert.NotSame(a, c);

        Assert.True(await client.EvictAsync(new ShapeStreamOptions { Table = "runners", WhereParams = ["1"] }));
        Assert.NotSame(a, client.GetShapeStream(new ShapeStreamOptions { Table = "runners", WhereParams = ["1"] }));

        await a.DisposeAsync();
    }

    [Fact]
    public void BaseUri_IsRequired()
    {
        using var http = new HttpClient();
        var direct = Assert.Throws<ArgumentException>(() => new ElectricClient(http, new ElectricClientOptions()));
        Assert.Contains("BaseUri is required", direct.Message);
        Assert.Throws<ArgumentException>(() => new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("/electric", UriKind.Relative) }));

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddElectricSql();
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var viaDi = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IElectricClient>(provider));
        Assert.Contains("BaseUri is required", viaDi.Message);
    }

    [Fact]
    public void Options_RejectReservedParams_AndOffsetWithoutHandle()
    {
        using var http = new HttpClient();
        var url = new Uri("http://localhost/v1/shape");
        Assert.Throws<ArgumentException>(() => new ShapeStream(http, new ShapeStreamOptions
        {
            Url = url,
            Params = new Dictionary<string, RequestValue> { ["cursor"] = "x" },
        }));
        Assert.Throws<ArgumentException>(() => new ShapeStream(http, new ShapeStreamOptions { Url = url, Offset = "5_0" }));
        using var ok = new ShapeStream(http, new ShapeStreamOptions { Url = url, Offset = "5_0", Handle = "h1" });
        Assert.Equal("5_0", ok.LastOffset.Value);
    }
}
