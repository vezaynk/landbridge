using Microsoft.AspNetCore.Http;

namespace ElectricSql.Tests;

/// <summary>Regression tests for the third review round.</summary>
public sealed class ThirdReviewTests
{
    private static readonly ShapeStreamOptions Runners = new() { Table = "runners" };
    private static readonly Guid RunnerId = Guid.NewGuid();

    /// <summary>A server that rotates the shape from h1 to h2 when a snapshot is requested, and never answers live requests.</summary>
    private static Task<FakeElectric> StartRotatingServerAsync() => FakeElectric.StartAsync(async (ctx, _) =>
    {
        var q = ctx.Request.Query;
        if (q.ContainsKey("subset__where"))
        {
            if (q["handle"] == "h1")
            {
                ctx.Response.StatusCode = 409;
                ctx.Response.Headers["electric-handle"] = "h2";
                return;
            }

            ctx.Response.Headers["electric-handle"] = "h2";
            ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"2","xip_list":[]},"data":[{{{FakeElectric.Insert("r1", RunnerId, "snap")}}}]}""");
            return;
        }

        if (q["offset"] == "-1")
        {
            var isH2 = q["handle"] == "h2";
            await FakeElectric.WriteJsonAsync(
                ctx,
                $"[{FakeElectric.UpToDate}]",
                handle: isH2 ? "h2" : "h1",
                offset: isH2 ? "2_0" : "1_0");
            return;
        }

        await FakeElectric.HangAsync(ctx);
    });

    [Fact]
    public async Task SnapshotConflict_RotatesTheStream_AndRefetchesInsteadOfMixingShapes()
    {
        await using var server = await StartRotatingServerAsync();
        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners with { Log = LogMode.ChangesOnly }, TestElectricJsonContext.Default.FakeRunnerRow);
        var sawMustRefetch = false;
        using var sub = shape.Stream.Subscribe((batch, _) =>
        {
            sawMustRefetch |= batch.Any(m => m is ControlMessage { Control: ControlMessage.MustRefetch });
            return ValueTask.CompletedTask;
        });
        await shape.GetValueAsync();

        await shape.RequestSnapshotAsync(new SubsetParams { Where = "label = 'snap'" });
        var state = await shape.NextStateAsync(s => s.IsUpToDate && s.Rows.Count == 1);

        Assert.True(sawMustRefetch);
        Assert.Equal("h2", shape.Stream.ShapeHandle);
        Assert.Equal("snap", Assert.Single(state.Rows).Label);
        // The main loop resumed on the new shape from the start, never with the old shape's offset.
        Assert.DoesNotContain(server.Requests, r => r["handle"] == "h2" && r["offset"] == "1_0");
    }

    [Fact]
    public async Task Rotation_WhileALiveRequestResolvesItsHeaders_DoesNotSendItForTheOldShape()
    {
        await using var server = await StartRotatingServerAsync();
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var auth = RequestValue.From(async ct =>
        {
            // The first request syncs the shape; the second is the live one.
            if (Interlocked.Increment(ref calls) == 2)
            {
                building.SetResult();
                await token.Task.WaitAsync(ct);
            }

            return "token";
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(
            Runners with { Log = LogMode.ChangesOnly, Headers = new Dictionary<string, RequestValue> { ["Authorization"] = auth } },
            TestElectricJsonContext.Default.FakeRunnerRow);
        using var sub = shape.Subscribe(_ => { });
        await building.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await shape.Stream.RequestSnapshotAsync(new SubsetParams { Where = "label = 'snap'" });
        token.SetResult();

        await shape.NextStateAsync(s => s.IsUpToDate);
        Assert.Equal("h2", shape.Stream.ShapeHandle);
        Assert.DoesNotContain(server.Requests, r => r["handle"] == "h1" && r["live"] == "true");
    }

    [Fact]
    public async Task PartialUpdate_ForASkippedInsert_IsIgnored()
    {
        var id = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                var badInsert = $$$"""{"key":"r1","headers":{"operation":"insert"},"value":{"id":"{{{id}}}","label":"x","status":"idle","active_count":"not-a-number"}}""";
                var partial = $$$"""{"key":"r1","headers":{"operation":"update"},"value":{"id":"{{{id}}}","status":"busy"}}""";
                await FakeElectric.WriteJsonAsync(ctx, $"[{badInsert},{partial},{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var rows = await client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow).GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(rows);
    }

    [Fact]
    public async Task LateObserver_OfAFinishedNonLiveShape_IsCompleted()
    {
        await using var server = await FakeElectric.StartAsync((ctx, _) => FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]"));
        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners with { Live = false }, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync();
        await shape.Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await TestExtensions.WaitUntilAsync(() => shape.Current.IsUpToDate);

        var observer = new CompletionObserver();
        using var sub = shape.Subscribe(observer);
        await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(observer.Values > 0);
    }

    [Fact]
    public async Task DisposedStream_IsReplacedInTheCache_EvenWhenNotLive()
    {
        await using var server = await FakeElectric.StartAsync((ctx, _) => FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]"));
        await using var client = server.CreateElectricClient();
        var options = Runners with { Live = false };
        var first = client.GetShapeStream(options);
        first.Dispose();
        Assert.NotSame(first, client.GetShapeStream(options));
    }

    private sealed class CompletionObserver : IObserver<ShapeState<FakeRunnerRow>>
    {
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Values { get; private set; }

        public void OnCompleted() => Completed.TrySetResult();

        public void OnError(Exception error) => Completed.TrySetException(error);

        public void OnNext(ShapeState<FakeRunnerRow> value) => Values++;
    }
}
