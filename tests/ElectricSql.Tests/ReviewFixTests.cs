using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace ElectricSql.Tests;

/// <summary>Regression tests for the second review round (Gemini and Grok).</summary>
public sealed class ReviewFixTests
{
    private static readonly ShapeStreamOptions Runners = new() { Table = "runners" };

    [Fact]
    public async Task Secret_IsRedacted_FromExceptionMessagesAndUrls()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsync("bad request");
        });

        await using var client = server.CreateElectricClient(o => o.Secret = "s3cret-value");
        var shape = client.GetShape(Runners with { Params = new Dictionary<string, RequestValue> { ["token"] = "tok-value" } }, TestElectricJsonContext.Default.FakeRunnerRow);
        var error = await Assert.ThrowsAsync<ElectricFetchException>(() => shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.DoesNotContain("s3cret-value", error.Message);
        Assert.DoesNotContain("s3cret-value", error.Url.ToString());
        Assert.DoesNotContain("tok-value", error.Message);
        Assert.Contains("secret=%5BREDACTED%5D", error.Url.AbsoluteUri);
        Assert.Equal("s3cret-value", server.Requests.Single()["secret"]); // still sent to the server
    }

    [Fact]
    public async Task ForceDisconnectAndRefresh_ReturnsImmediately_WhenNotRunning()
    {
        using var http = new HttpClient();
        var stream = new ShapeStream(http, new ShapeStreamOptions { Url = new Uri("http://localhost/v1/shape") });
        await stream.ForceDisconnectAndRefreshAsync().WaitAsync(TimeSpan.FromSeconds(1)); // not started

        await stream.DisposeAsync();
        Assert.True(stream.Completion.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ForceDisconnectAndRefreshAsync());
    }

    [Fact]
    public async Task Dispose_CompletesOnlyAfterLoopExits_AndDisposeAsyncStillWaits()
    {
        var delivering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
        var stream = client.CreateShapeStream(Runners);
        using var sub = stream.Subscribe(async (_, _) =>
        {
            delivering.TrySetResult();
            await release.Task; // a slow subscriber still delivering
        });

        await delivering.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stream.Dispose();
        await Task.Delay(100);
        Assert.False(stream.Completion.IsCompleted); // the loop is still inside the batch

        var disposeAsync = stream.DisposeAsync().AsTask();
        Assert.False(disposeAsync.IsCompleted); // waits even though Dispose() already ran
        release.SetResult();
        await disposeAsync.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(stream.Completion.IsCompleted);
    }

    [Fact]
    public async Task UndeserializableRow_IsSkipped_WithoutFailingTheShape()
    {
        var good = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $$$"""[{{{FakeElectric.Insert("good", good, "ok")}}},{"key":"bad","headers":{"operation":"insert"},"value":{"id":"not-a-guid","label":"x","status":"s","active_count":"1"}},{{{FakeElectric.UpToDate}}}]""");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        var rows = await shape.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("ok", Assert.Single(rows).Label);
        Assert.Null(shape.Current.Error);
        Assert.False(shape.Current.IsError);
    }

    [Fact]
    public async Task MultiChunkCatchUp_IsPublishedOnce_AtItsEnd()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var refreshes = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var offset = ctx.Request.Query["offset"].ToString();
            var live = ctx.Request.Query["live"] == "true";
            if (offset == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", offset: "0_0", cursor: "c1");
            }
            else if (!live && offset == "0_0" && Interlocked.Increment(ref refreshes) == 1)
            {
                // Catch-up chunk 1: a change but no up-to-date yet.
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("a", a, "first")}]", offset: "1_0", cursor: "c1");
            }
            else if (offset == "1_0") // live or not: Electric answers at once when data is pending
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("b", b, "second")},{FakeElectric.UpToDate}]", offset: "2_0", cursor: "c1");
            }
            else
            {
                await FakeElectric.HangAsync(ctx);
            }
        });

        await using var client = server.CreateElectricClient(o => o.Cache = null);
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true"));

        var published = new List<ShapeState<FakeRunnerRow>>();
        using var sub = shape.Subscribe(s => { lock (published) { published.Add(s); } });
        await shape.Stream.ForceDisconnectAndRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await TestExtensions.WaitUntilAsync(() => shape.Current.Value.Count == 2);

        lock (published)
        {
            // The replayed initial state, then exactly one state with both chunks: never one with only "a".
            Assert.DoesNotContain(published, s => s.Value.Count == 1);
            Assert.True(published[^1].IsUpToDate);
        }
    }

    [Fact]
    public async Task IndexBy_StopsAfterKeySelectorThrows()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("a", a, "boom")},{FakeElectric.UpToDate}]", cursor: "c1");
                    break;
                case 1:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("b", b, "fine")},{FakeElectric.UpToDate}]", offset: "1_0", cursor: "c1", schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        var observer = new RecordingObserver<ImmutableDictionary<string, FakeRunnerRow>>();
        using var sub = shape.IndexBy(r => r.Label == "boom" ? throw new InvalidOperationException("bad key") : r.Label).Subscribe(observer);

        await TestExtensions.WaitUntilAsync(() => observer.Errors == 1);
        await TestExtensions.WaitUntilAsync(() => shape.Current.Value.Count == 2);
        Assert.Equal(0, observer.Nexts);
        Assert.Equal(1, observer.Errors);
        Assert.Equal(0, shape.SubscriberCount); // detached from the shape
    }

    [Fact]
    public void SubsetKey_DistinguishesStructuredExpressions()
    {
        var a = new SubsetParams { WhereExpr = SubsetExpression.Eq(SubsetExpression.Column("x"), SubsetExpression.Param(1)) };
        var b = new SubsetParams { WhereExpr = SubsetExpression.Eq(SubsetExpression.Column("y"), SubsetExpression.Param(1)) };
        var key = typeof(Shape<FakeRunnerRow>).GetMethod("SubsetKey", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.NotEqual(key.Invoke(null, [a]), key.Invoke(null, [b]));
    }

    [Fact]
    public async Task Cache_ReplacesErroredIdleStream_AndCallerDisposedShape_Immediately()
    {
        var calls = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(time: new FakeTimeProvider()); // the sweeper never runs
        var failed = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        await Assert.ThrowsAsync<ElectricFetchException>(() => failed.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        var retried = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        Assert.NotSame(failed, retried);
        await retried.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Cached shapes are shared: a caller's Dispose() must not break them for everyone else.
        retried.Dispose();
        Assert.Same(retried, client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow));
        await retried.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var stillWorks = retried.Subscribe(_ => { });
    }

    [Fact]
    public async Task StaleResponses_AfterBudget_ResetAndFailWith502RatherThanApplyingStaleData()
    {
        var rOld = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            var offset = ctx.Request.Query["offset"].ToString();
            if (offset == "-1" && !ctx.Request.Query.ContainsKey("handle"))
            {
                // Even on a clean reset without expired_handle, the broken CDN keeps serving the expired handle + stale row!
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r_old", rOld, "stale-row")},{FakeElectric.UpToDate}]",
                    handle: "old",
                    cursor: "c1");
                return;
            }

            if (ctx.Request.Query["live"] == "true" && ctx.Request.Query["handle"] == "old")
            {
                ctx.Response.StatusCode = 409;
                ctx.Response.Headers["electric-handle"] = "new";
                return;
            }

            if (ctx.Request.Query["handle"] == "new" && ctx.Request.Query.ContainsKey("expired_handle"))
            {
                // A misconfigured CDN keeps serving the expired handle.
                await FakeElectric.WriteJsonAsync(
                    ctx,
                    $"[{FakeElectric.Insert("r_old", rOld, "stale-row")},{FakeElectric.UpToDate}]",
                    handle: "old",
                    cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.Cache = null);
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        using var sub = shape.Subscribe(_ => { });

        // Wait until the stream stops with 502 BadGateway after 3 cache-busted retries + 1 self-heal reset.
        await shape.Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var fetchErr = Assert.IsType<ElectricFetchException>(shape.Error);
        Assert.Equal(System.Net.HttpStatusCode.BadGateway, fetchErr.Status);
        Assert.False(fetchErr.IsTransient);

        static bool IsSelfHeal(HttpRequestSnapshot r) => r["offset"] == "-1" && r["handle"] is null && r["cache-buster"] is not null;
        var requests = server.Requests.ToList();
        var selfHeal = requests.FindIndex(IsSelfHeal);
        Assert.True(selfHeal >= 0);
        var stale = requests.Take(selfHeal).Where(r => r["expired_handle"] == "old").ToList();
        Assert.Equal(4, stale.Count); // first attempt + 3 cache-busted retries
        Assert.All(stale.Skip(1), r => Assert.NotNull(r["cache-buster"]));
        Assert.Null(requests[selfHeal]["expired_handle"]);

        // Stale post-409 body was NEVER adopted as the new shape state.
        Assert.NotEqual("old", shape.Stream.ShapeHandle);
    }

    [Fact]
    public async Task NoContent_CountsAsCaughtUp()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["live"] != "true")
            {
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-offset"] = "0_0";
                ctx.Response.StatusCode = 204;
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        Assert.Empty(await shape.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(shape.Stream.IsUpToDate);
        Assert.DoesNotContain(server.Requests, r => r["cache-buster"] is not null); // the stall detector never reset it
    }

    [Fact]
    public async Task PostSnapshot_KeepsContentHeaders_AndGetRequestsHaveNoBody()
    {
        string? contentLanguage = null;
        var getBodies = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method))
            {
                contentLanguage = ctx.Request.Headers.ContentLanguage;
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"2","xip_list":[]},"data":[]}""");
                return;
            }

            if (ctx.Request.ContentLength is > 0 || ctx.Request.Headers.ContainsKey("Content-Language"))
            {
                Interlocked.Increment(ref getBodies);
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var stream = client.GetShapeStream(Runners with
        {
            Log = LogMode.ChangesOnly,
            SubsetMethod = SubsetMethod.Post,
            Headers = new Dictionary<string, RequestValue> { ["Content-Language"] = "en" },
        });
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);
        await stream.FetchSnapshotAsync(new SubsetParams { Where = "true" }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("en", contentLanguage);
        Assert.Equal(0, getBodies);
    }

    [Fact]
    public void ShapePath_MustBeRelative()
    {
        using var http = new HttpClient();
        var error = Assert.Throws<ArgumentException>(() => new ElectricClient(http, new ElectricClientOptions
        {
            BaseUri = new Uri("https://electric.example"),
            ShapePath = "https://elsewhere.example/v1/shape",
        }));
        Assert.Contains("ShapePath", error.Message);
    }

    [Fact]
    public void Options_HashHeaderAndParamValues_AndToleratesCaseCollidingKeys()
    {
        ShapeStreamOptions ForUser(string token) => new()
        {
            Table = "t",
            Headers = new Dictionary<string, RequestValue> { ["Authorization"] = token },
        };

        Assert.NotEqual(ForUser("a").GetHashCode(), ForUser("b").GetHashCode());

        var colliding = new ShapeStreamOptions { Table = "t", Headers = new Dictionary<string, RequestValue> { ["X"] = "1", ["x"] = "2" } };
        var other = new ShapeStreamOptions { Table = "t", Headers = new Dictionary<string, RequestValue> { ["X"] = "1", ["Y"] = "2" } };
        Assert.NotEqual(colliding, other); // no ArgumentException from rebuilding the dictionary
    }

    [Theory]
    [InlineData("note = E'trailing\\", "note = E'trailing\\")]
    [InlineData("CAST(ownerId AS myType) = 1", "CAST(owner_id AS myType) = 1")]
    public void EncodeWhereClause_EdgeCases(string input, string expected) =>
        Assert.Equal(expected, ColumnMapper.EncodeWhereClause(input, ColumnMapper.SnakeCamel));

    [Theory]
    [InlineData("\\xdeadbeef", new byte[] { 0xde, 0xad, 0xbe, 0xef })]
    [InlineData("ab\\000\\\\c", new byte[] { (byte)'a', (byte)'b', 0, (byte)'\\', (byte)'c' })]
    public void Bytea_DecodesHexAndEscapeFormats(string input, byte[] expected) =>
        Assert.Equal(expected, PgParsers.Bytea(input, new ColumnInfo { Type = "bytea" }).Deserialize<byte[]>());

    [Fact]
    public async Task NonJsonOkResponse_IsAParseError()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            ctx.Response.Headers["electric-handle"] = "h1";
            ctx.Response.Headers["electric-offset"] = "0_0";
            ctx.Response.Headers["electric-schema"] = "{}";
            ctx.Response.ContentType = "text/html";
            await ctx.Response.WriteAsync("<html>proxy error</html>");
        });

        await using var client = server.CreateElectricClient();
        var stream = client.GetShapeStream(Runners);
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);
        await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<ElectricParseException>(stream.Error);
    }

    [Fact]
    public async Task WakeDetection_RefreshesAfterClockJump()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        // Real timers, but a wall clock we can jump, which is what a machine waking from sleep looks like.
        var time = new SkewedTimeProvider();
        await using var client = server.CreateElectricClient(o => o.Cache = null, time);
        var stream = client.GetShapeStream(Runners);
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true"));
        var before = server.Requests.Count(r => r["live"] is null);

        time.Skew = TimeSpan.FromMinutes(5);
        await TestExtensions.WaitUntilAsync(() => server.Requests.Count(r => r["live"] is null) > before, 6000);
    }

    private sealed class SkewedTimeProvider : TimeProvider
    {
        public TimeSpan Skew { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Skew;
    }

    private sealed class RecordingObserver<T> : IObserver<T>
    {
        private int _nexts;
        private int _errors;

        public int Nexts => Volatile.Read(ref _nexts);

        public int Errors => Volatile.Read(ref _errors);

        public void OnCompleted()
        {
        }

        public void OnError(Exception error) => Interlocked.Increment(ref _errors);

        public void OnNext(T value) => Interlocked.Increment(ref _nexts);
    }
}
