using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ElectricSql.Tests;

/// <summary>ElectricSql changes required by LiveSet (spec §9.5).</summary>
public sealed class LiveSetPrepTests
{
    private const string SnapshotEnd747 = """{"headers":{"control":"snapshot-end","xmin":"747","xmax":"750","xip_list":["748"]}}""";

    [Fact]
    public async Task WaitForTxId_ResolvesFromSnapshotVisibility_WhenSnapshotRowsCarryNoTxIds()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{SnapshotEnd747},{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
        await shape.GetRowsAsync();

        // Committed before the snapshot (< xmin, or < xmax and not in progress): resolves without a change message.
        await shape.WaitForTxIdAsync(700).WaitAsync(TimeSpan.FromSeconds(5));
        await shape.WaitForTxIdAsync(749).WaitAsync(TimeSpan.FromSeconds(5));

        // In progress at snapshot time, or not yet started: must keep waiting.
        var inProgress = shape.WaitForTxIdAsync(748);
        var future = shape.WaitForTxIdAsync(750);
        await Task.Delay(100);
        Assert.False(inProgress.IsCompleted);
        Assert.False(future.IsCompleted);
    }

    [Fact]
    public async Task ShapeStreamWaitForTxId_ResolvesFromSnapshotVisibility_WhenSnapshotRowsCarryNoTxIds()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{SnapshotEnd747},{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var stream = client.GetShapeStream(new ShapeStreamOptions { Table = "runners" });
        var upToDate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = stream.Subscribe((messages, _) =>
        {
            if (messages.Any(m => m is ControlMessage { Control: ControlMessage.UpToDate }))
            {
                upToDate.TrySetResult();
            }

            return ValueTask.CompletedTask;
        });
        await upToDate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await stream.WaitForTxIdAsync(700).WaitAsync(TimeSpan.FromSeconds(5));
        await stream.WaitForTxIdAsync(749).WaitAsync(TimeSpan.FromSeconds(5));

        var inProgress = stream.WaitForTxIdAsync(748);
        var future = stream.WaitForTxIdAsync(750);
        await Task.Delay(100);
        Assert.False(inProgress.IsCompleted);
        Assert.False(future.IsCompleted);
    }

    [Fact]
    public async Task WaitForTxId_ResolvesFromTheNewSnapshot_AfterAMustRefetch()
    {
        var r1 = Guid.NewGuid();
        var rotate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{{{FakeElectric.Insert("r1", r1, "alpha")}}},{"headers":{"control":"snapshot-end","xmin":"100","xmax":"100","xip_list":[]}},{{{FakeElectric.UpToDate}}}]""");
                    break;
                case 1:
                    await rotate.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(ctx, """[{"headers":{"control":"must-refetch"}}]""", offset: "0_1", cursor: "c1", schema: null);
                    break;
                case 2:
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $"[{FakeElectric.Insert("r1", r1, "alpha")},{SnapshotEnd747},{FakeElectric.UpToDate}]",
                        handle: "h2");
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
        await shape.GetRowsAsync();

        // The write committed (txid 720) after the first snapshot, but the next thing the client sees is a rotation.
        var wait = shape.WaitForTxIdAsync(720);
        Assert.False(wait.IsCompleted);
        rotate.SetResult();
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("h2", shape.Current.Handle);
    }

    [Fact]
    public async Task ShapeStream_SendsTheHttpClientsDefaultRequestVersion()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        await using var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("http://localhost") });
        var shape = client.GetShape(new ShapeStreamOptions { Table = "runners" }, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEmpty(handler.Versions);
        Assert.All(handler.Versions, v => Assert.Equal((HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact), v));
    }

    [Fact]
    public async Task SeededShape_ResolvesTxIdsVisibleOnlyThroughThePrerenderSnapshot()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{SnapshotEnd747},{FakeElectric.UpToDate}]");
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                // The resume's catch-up: nothing new, no snapshot replayed.
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        ShapeSeed<FakeRunnerRow> seed;
        await using (var prerender = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default))
        {
            var shape = prerender.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
            await shape.GetRowsAsync();
            seed = shape.CreateSeed()!;
        }

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var resumed = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"), seed);
        await resumed.NextStateAsync(s => s.IsUpToDate).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("0_0", server.Requests.Last(r => r["live"] is null)["offset"]);

        await resumed.WaitForTxIdAsync(749).WaitAsync(TimeSpan.FromSeconds(5));
        await resumed.Stream.WaitForTxIdAsync(749).WaitAsync(TimeSpan.FromSeconds(5));
        var inProgress = resumed.WaitForTxIdAsync(748);
        await Task.Delay(100);
        Assert.False(inProgress.IsCompleted);
    }

    // Cursor (PR #397, Shape.cs:109): a seed taken inside the first up-to-date notification carried no evidence,
    // because the batch's txids were committed only after observers ran.
    [Fact]
    public async Task SeedTakenInsideTheFirstUpToDateNotification_CarriesTheSnapshotEvidence()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r1", r1, "alpha")},{SnapshotEnd747},{FakeElectric.UpToDate}]");
                return;
            }

            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        var seeded = new TaskCompletionSource<ShapeSeed<FakeRunnerRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var prerender = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default))
        {
            var shape = prerender.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"));
            using var sub = shape.Subscribe(state =>
            {
                if (state.IsUpToDate && shape.CreateSeed() is { } seed)
                {
                    seeded.TrySetResult(seed);
                }
            });
            await seeded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var captured = await seeded.Task;
        Assert.NotEmpty(captured.Snapshots);
        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var resumed = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"), captured);
        await resumed.NextStateAsync(s => s.IsUpToDate).WaitAsync(TimeSpan.FromSeconds(5));

        await resumed.WaitForTxIdAsync(749).WaitAsync(TimeSpan.FromSeconds(5));
        var inProgress = resumed.WaitForTxIdAsync(748);
        await Task.Delay(100);
        Assert.False(inProgress.IsCompleted);
    }

    [Fact]
    public async Task SeededShape_ResumesFromTheSeed_WithoutRefetchingTheSnapshot()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r2", r2, "beta")},{FakeElectric.UpToDate}]", handle: "h7", offset: "5_1", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        // The server side (prerender) captured these.
        var seededRow = new FakeRunnerRow(r1, "alpha", "idle", 0);
        var seed = new ShapeSeed<FakeRunnerRow>("h7", new Offset("5_0"), new Dictionary<string, FakeRunnerRow> { ["r1"] = seededRow });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var definition = new ShapeDefinition<FakeRunnerRow>("runners");
        var shape = client.GetShape(definition, seed);
        var state = await shape.NextStateAsync(s => s.IsUpToDate);

        Assert.Equal(["alpha", "beta"], state.Rows.Select(r => r.Label).Order());
        var first = server.Requests.First();
        Assert.Equal("h7", first["handle"]);
        Assert.Equal("5_0", first["offset"]);

        // A later seed for the same options doesn't replace the running shape.
        Assert.Same(shape, client.GetShape(definition, seed with { Rows = new Dictionary<string, FakeRunnerRow>() }));

        // And the shape can produce a seed for the next hop.
        var next = shape.CreateSeed();
        Assert.NotNull(next);
        Assert.Equal("h7", next.Handle);
        Assert.Equal(new Offset("5_1"), next.Offset);
        Assert.Equal(2, next.Rows.Count);
    }

    [Fact]
    public async Task SeededShape_WithAnExpiredHandle_RefetchesAndDropsTheSeedRows()
    {
        var r2 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    ctx.Response.StatusCode = 409;
                    ctx.Response.Headers["electric-handle"] = "h8";
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""[{"headers":{"control":"must-refetch"}}]""");
                    break;
                case 1:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("r2", r2, "beta")},{FakeElectric.UpToDate}]", handle: "h8");
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        var seed = new ShapeSeed<FakeRunnerRow>(
            "h7",
            new Offset("5_0"),
            new Dictionary<string, FakeRunnerRow> { ["r1"] = new FakeRunnerRow(Guid.NewGuid(), "stale", "idle", 0) });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        var shape = client.GetShape(new ShapeDefinition<FakeRunnerRow>("runners"), seed);
        var state = await shape.NextStateAsync(s => s.IsUpToDate);

        Assert.Equal(["beta"], state.Rows.Select(r => r.Label));
        Assert.True(state.IsReset);
    }

    [Fact]
    public void SeededShape_RejectsOptionsThatAlreadyCarryAnOffset()
    {
        using var http = new HttpClient(new RecordingHandler());
        var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("http://localhost") });
        var seed = new ShapeSeed<FakeRunnerRow>("h", new Offset("1_0"), new Dictionary<string, FakeRunnerRow>());
        Assert.Throws<ArgumentException>(() => client.GetShape(
            new ShapeStreamOptions { Table = "runners", Offset = new Offset("1_0"), Handle = "h" },
            TestElectricJsonContext.Default.FakeRunnerRow,
            seed));
    }

    [Theory]
    [InlineData(new string[0], "{}")]
    [InlineData(new[] { "a", "b" }, "{\"a\",\"b\"}")]
    [InlineData(new[] { "NULL", "null", "" }, "{\"NULL\",\"null\",\"\"}")]
    [InlineData(new[] { " x ", "a,b", "{c}" }, "{\" x \",\"a,b\",\"{c}\"}")]
    [InlineData(new[] { "q\"uote", "back\\slash" }, "{\"q\\\"uote\",\"back\\\\slash\"}")]
    public void PgArrayLiteral_QuotesEveryElement(string[] values, string expected) =>
        Assert.Equal(expected, PgArray.Literal(values));

    [Fact]
    public void PgArrayLiteral_WritesNullElementsAsSqlNull_AndFormatsNumbersInvariantly()
    {
        Assert.Equal("{\"a\",NULL}", PgArray.Literal(new[] { "a", null }));
        Assert.Equal("{\"1\",\"2.5\"}", PgArray.Literal(new[] { 1m, 2.5m }));
    }

    [Fact]
    public async Task AddElectricSql_DoesNotLogTheQueryStringSecret()
    {
        const string secret = "s3cr3t-query-value";
        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            if (i == 0)
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(logs);
        });
        services.AddElectricSql(o =>
        {
            o.BaseUri = new Uri("http://localhost");
            o.Secret = secret;
        }).ConfigurePrimaryHttpMessageHandler(server.CreateHandler);

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IElectricClient>();
        var stream = client.GetShapeStream(new ShapeStreamOptions { Table = "runners" });
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);

        await TestExtensions.WaitUntilAsync(() => server.Requests.Count >= 2);
        Assert.Equal(secret, server.Requests.First()["secret"]);
        Assert.NotEmpty(logs.Lines);
        Assert.DoesNotContain(logs.Lines, line => line.Contains(secret, StringComparison.Ordinal));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var structured = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
                    : string.Empty;
                owner.Lines.Enqueue($"{category} {formatter(state, exception)} {structured} {exception}");
            }
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(Version, HttpVersionPolicy)> Versions { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Versions.Enqueue((request.Version, request.VersionPolicy));
            if (Versions.Count > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"[{FakeElectric.UpToDate}]", Encoding.UTF8, "application/json"),
            };
            response.Headers.Add("electric-handle", "h1");
            response.Headers.Add("electric-offset", "0_0");
            response.Headers.Add("electric-schema", FakeElectric.RunnerSchema);
            return response;
        }
    }
}
