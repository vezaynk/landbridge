using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace ElectricSql.Tests;

public sealed class CacheEvictionTests
{
    private static readonly ShapeStreamOptions Runners = new() { Table = "runners" };

    [Fact]
    public async Task IdleStream_Disconnects_ThenResumesWithCatchUp_KeepingRows()
    {
        var r1 = Guid.NewGuid();
        var liveAborted = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]", offset: "0_0", cursor: "c1");
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", offset: "0_0", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
            Interlocked.Increment(ref liveAborted);
        });

        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(time: time);
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);

        var sub = shape.Subscribe(_ => { });
        await shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true"));
        sub.Dispose();

        time.Step(TimeSpan.FromSeconds(10));
        Assert.False(shape.Stream.IsSuspendedForIdle); // still within the grace period

        time.Step(TimeSpan.FromSeconds(25));
        Assert.True(shape.Stream.IsSuspendedForIdle);
        await TestExtensions.WaitUntilAsync(() => Volatile.Read(ref liveAborted) == 1);
        var requestsWhileSuspended = server.Requests.Count;

        // A new observer sees the kept rows at once and reconnects with a catch-up request from the same position.
        var same = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        Assert.Same(shape, same);
        ShapeState<FakeRunnerRow>? replayed = null;
        using var again = same.Subscribe(s => replayed ??= s);
        Assert.Equal("alpha", Assert.Single(replayed!.Rows).Label);
        Assert.False(shape.Stream.IsSuspendedForIdle);

        await TestExtensions.WaitUntilAsync(() => server.Requests.Count > requestsWhileSuspended);
        var catchUp = server.Requests.ElementAt(requestsWhileSuspended);
        Assert.Null(catchUp["live"]);
        Assert.Equal("0_0", catchUp["offset"]);
        Assert.Equal("h1", catchUp["handle"]);
    }

    [Fact]
    public async Task IdleStream_IsEvicted_AfterEvictAfter()
    {
        await using var server = await FakeElectric.StartAsync(LiveServer);
        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(time: time);

        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        using (shape.Subscribe(_ => { }))
        {
            await shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        time.Step(TimeSpan.FromMinutes(11));
        await shape.Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotSame(shape, client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow));
    }

    [Fact]
    public async Task ObservedStreams_AreNeverEvicted()
    {
        await using var server = await FakeElectric.StartAsync(LiveServer);
        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(time: time);

        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        using var keyed = shape.IndexBy(r => r.Id).Subscribe(new NoopObserver<System.Collections.Immutable.ImmutableDictionary<Guid, FakeRunnerRow>>());
        await shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));

        time.Step(TimeSpan.FromHours(1));
        Assert.False(shape.Stream.IsSuspendedForIdle);
        Assert.False(shape.Stream.Completion.IsCompleted);
        Assert.Same(shape, client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow));
    }

    [Fact]
    public async Task RawStreamSubscribers_CountAsUse()
    {
        await using var server = await FakeElectric.StartAsync(LiveServer);
        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(time: time);

        var stream = client.GetShapeStream(Runners);
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);

        time.Step(TimeSpan.FromHours(1));
        Assert.Same(stream, client.GetShapeStream(Runners));
        Assert.False(stream.IsSuspendedForIdle);
    }

    [Fact]
    public async Task MaxIdleStreams_EvictsLongestIdleFirst()
    {
        await using var server = await FakeElectric.StartAsync(LiveServer);
        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(o => o.Cache = new ShapeCacheOptions { MaxIdleStreams = 1 }, time);

        var older = client.GetShapeStream(Runners with { Where = "a" });
        time.Step(TimeSpan.FromSeconds(1));
        var newer = client.GetShapeStream(Runners with { Where = "b" });
        time.Step(TimeSpan.FromSeconds(8)); // one sweep

        Assert.True(older.Completion.IsCompleted);
        Assert.False(newer.Completion.IsCompleted);
    }

    [Fact]
    public async Task StreamThatStoppedWithError_IsEvictedOnceIdle_SoNextUseRetries()
    {
        var calls = 0;
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            await LiveServer(ctx, 0);
        });

        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(time: time);
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        await Assert.ThrowsAsync<ElectricFetchException>(() => shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        time.Step(TimeSpan.FromSeconds(8)); // one sweep, well before DisconnectAfter
        var retried = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        Assert.NotSame(shape, retried);
        await retried.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RetryFromTheErrorCallback_GetsANewStream()
    {
        await using var server = await FakeElectric.StartAsync((ctx, _) =>
        {
            ctx.Response.StatusCode = 400;
            return Task.CompletedTask;
        });
        await using var client = server.CreateElectricClient();
        var stream = client.GetShapeStream(Runners);
        var retried = new TaskCompletionSource<ShapeStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask, onError: _ => retried.SetResult(client.GetShapeStream(Runners)));

        Assert.NotSame(stream, await retried.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task NullCache_KeepsStreamsForever()
    {
        await using var server = await FakeElectric.StartAsync(LiveServer);
        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(o => o.Cache = null, time);

        var stream = client.GetShapeStream(Runners);
        time.Step(TimeSpan.FromHours(1));
        Assert.Same(stream, client.GetShapeStream(Runners));
    }

    private static async Task LiveServer(HttpContext ctx, int _)
    {
        if (ctx.Request.Query["live"] != "true")
        {
            await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
            return;
        }

        await FakeElectric.HangAsync(ctx);
    }

    private sealed class NoopObserver<T> : IObserver<T>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(T value)
        {
        }
    }
}

public sealed class ObserveShapeTests
{
    [Fact]
    public async Task ObserveShape_StaysValidAfterEviction()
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

        var time = new FakeTimeProvider();
        await using var client = server.CreateElectricClient(time: time);
        var handle = client.ObserveShape(new ShapeStreamOptions { Table = "runners" }, TestElectricJsonContext.Default.FakeRunnerRow);

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (handle.Subscribe(s => { if (s.IsUpToDate) first.TrySetResult(); }))
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        time.Step(TimeSpan.FromMinutes(11)); // evicted

        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (handle.Subscribe(s => { if (s.IsUpToDate) second.TrySetResult(); }))
        {
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(2, server.Requests.Count(r => r["offset"] == "-1")); // re-synced through a fresh cached shape
    }
}
