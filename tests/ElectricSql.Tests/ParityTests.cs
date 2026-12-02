using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace ElectricSql.Tests;

public sealed class ParityTests
{
    private static readonly ShapeStreamOptions Runners = new() { Table = "runners" };

    [Fact]
    public async Task InitialSync_PrefetchesNextChunk_WhileCurrentOneIsInFlight()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var prefetchSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            switch (ctx.Request.Query["offset"].ToString())
            {
                case "-1":
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("a", a, "first")}]", offset: "0_0");
                    break;
                case "0_0":
                    // Hold this chunk until the client asks for the one after it, which only a prefetch can do.
                    await Task.WhenAny(prefetchSeen.Task, Task.Delay(3000));
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.Insert("b", b, "second")}]", offset: "0_1");
                    break;
                case "0_1" when ctx.Request.Query["live"] != "true":
                    prefetchSeen.TrySetResult();
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", offset: "0_2");
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient();
        var rows = await client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow).GetRowsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(prefetchSeen.Task.IsCompleted);
        Assert.Equal(2, rows.Count);
        Assert.Single(server.Requests, r => r["offset"] == "0_1" && r["live"] is null);
    }

    [Fact]
    public async Task RuntimeVisibility_PausesWhileHidden_AndCatchesUpWhenVisible()
    {
        var liveAborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query["live"] != "true")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]", cursor: "c1");
                return;
            }

            await FakeElectric.HangAsync(ctx);
            liveAborted.TrySetResult();
        });

        var visibility = new FakeVisibility();
        await using var client = server.CreateElectricClient(o => o.RuntimeVisibility = visibility);
        var shape = client.GetShape(Runners, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync();
        await TestExtensions.WaitUntilAsync(() => server.Requests.Any(r => r["live"] == "true"));

        visibility.Set(RuntimeVisibilityState.Hidden);
        await liveAborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(shape.Stream.IsPaused);
        var countWhileHidden = server.Requests.Count;
        await Task.Delay(300);
        Assert.Equal(countWhileHidden, server.Requests.Count);

        visibility.Set(RuntimeVisibilityState.Visible);
        await TestExtensions.WaitUntilAsync(() => server.Requests.Count > countWhileHidden);
        var catchUp = server.Requests.ElementAt(countWhileHidden);
        Assert.Null(catchUp["live"]); // resumes with a non-live catch-up request
        Assert.Equal("c1", catchUp["cursor"]);
    }

    [Fact]
    public async Task MissingHeaders_ReachOnError_ButAreNeverRetried()
    {
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($"[{FakeElectric.UpToDate}]"); // no electric-* headers, like a misconfigured proxy
        });

        var calls = 0;
        await using var client = server.CreateElectricClient();
        var stream = client.GetShapeStream(Runners with
        {
            OnError = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<RetryOptions?>(RetryOptions.Same);
            },
        });
        using var sub = stream.Subscribe((_, _) => ValueTask.CompletedTask);

        await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<ElectricMissingHeadersException>(stream.Error);
        Assert.Equal(1, calls);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task RequestSnapshot_LeavesShapeUpToDate_WithoutWaitingForLiveData()
    {
        var r1 = Guid.NewGuid();
        await using var server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            if (ctx.Request.Query.ContainsKey("subset__where"))
            {
                ctx.Response.Headers["electric-handle"] = "h1";
                ctx.Response.Headers["electric-schema"] = FakeElectric.RunnerSchema;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$"""{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"2","xip_list":[]},"data":[{{{FakeElectric.Insert("r1", r1, "snap")}}}]}""");
                return;
            }

            if (ctx.Request.Query["offset"] == "-1")
            {
                await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                return;
            }

            await FakeElectric.HangAsync(ctx);
        });

        await using var client = server.CreateElectricClient();
        var shape = client.GetShape(Runners with { Log = LogMode.ChangesOnly }, TestElectricJsonContext.Default.FakeRunnerRow);
        await shape.GetValueAsync();

        await shape.RequestSnapshotAsync(new SubsetParams
        {
            WhereExpr = SubsetExpression.Eq(SubsetExpression.Column("label"), SubsetExpression.Param(1)),
            Params = ["snap"],
        });

        var state = shape.Current;
        Assert.True(state.IsUpToDate);
        Assert.False(state.IsLoading);
        Assert.Equal("snap", Assert.Single(state.Rows).Label);

        var request = server.Requests.Single(r => r["subset__where"] is not null);
        Assert.Equal("\"label\" = $1", request["subset__where"]);
        Assert.Equal("""{"type":"func","name":"eq","args":[{"type":"ref","column":"label"},{"type":"val","paramIndex":1}]}""", request["subset__where_expr"]);
    }

    [Fact]
    public void StructuredExpressions_CompileLikeTheTypeScriptClient()
    {
        var expr = SubsetExpression.And(
            SubsetExpression.Function("gte", SubsetExpression.Column("createdAt"), SubsetExpression.Param(1)),
            SubsetExpression.Function("not", SubsetExpression.Function("isNull", SubsetExpression.Column("ownerId"))));
        Assert.Equal("(\"created_at\" >= $1) AND (NOT (\"owner_id\" IS NULL))", expr.ToSql(ColumnMapper.SnakeCamel));

        Assert.Equal(
            "\"created_at\" DESC NULLS LAST, \"id\"",
            SubsetOrderBy.ToSql([new("createdAt", SortDirection.Descending, NullsOrder.Last), new("id")], ColumnMapper.SnakeCamel));
    }

    [Fact]
    public void Options_HashElements_AndCompareHeaderNamesIgnoringCase()
    {
        var a = new ShapeStreamOptions { Table = "t", WhereParams = ["1"], Headers = new Dictionary<string, RequestValue> { ["Authorization"] = "x" } };
        var b = new ShapeStreamOptions { Table = "t", WhereParams = ["1"], Headers = new Dictionary<string, RequestValue> { ["authorization"] = "x" } };
        var c = a with { WhereParams = ["2"] };

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.NotEqual(a.GetHashCode(), c.GetHashCode());
    }

    [Fact]
    public void LiveRequestTimeout_MustBePositive()
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentException>(() =>
            new ShapeStream(http, new ShapeStreamOptions { Url = new Uri("http://localhost/v1/shape"), LiveRequestTimeout = TimeSpan.Zero }));
    }

    [Fact]
    public void SnapshotMetadata_IsVisible()
    {
        var snapshot = new SnapshotMetadata(1, "0", Xmin: 10, Xmax: 20, XipList: [15]);
        Assert.True(snapshot.IsVisible(5));
        Assert.True(snapshot.IsVisible(12));
        Assert.False(snapshot.IsVisible(15));
        Assert.False(snapshot.IsVisible(25));
    }

    [Theory]
    [InlineData("1e400", true)] // beyond double's range but valid numeric: stays a number
    [InlineData("123456789012345678901234567890.123456789", true)]
    [InlineData("NaN", false)]
    [InlineData("Infinity", false)]
    public void Numeric_KeepsExactDigits(string value, bool isNumber)
    {
        var node = PgParsers.Number(value, new ColumnInfo { Type = "numeric" })!;
        Assert.Equal(isNumber ? JsonValueKind.Number : JsonValueKind.String, node.GetValueKind());
        Assert.Equal(isNumber ? value : $"\"{value}\"", node.ToJsonString());
    }

    [Fact]
    public void Bytea_DeserializesToBytes()
    {
        var node = PgParsers.Bytea("\\xdeadbeef", new ColumnInfo { Type = "bytea" });
        Assert.Equal(new byte[] { 0xde, 0xad, 0xbe, 0xef }, node.Deserialize<byte[]>());
    }

    [Theory]
    [InlineData("createdAt::text > $1", "created_at::text > $1")]
    [InlineData("myFunc(ownerId) = 1", "myFunc(owner_id) = 1")]
    [InlineData("note = E'it\\'s ownerId' AND ownerId = 1", "note = E'it\\'s ownerId' AND owner_id = 1")]
    public void EncodeWhereClause_SkipsCastsFunctionsAndEscapeStrings(string input, string expected) =>
        Assert.Equal(expected, ColumnMapper.EncodeWhereClause(input, ColumnMapper.SnakeCamel));

    [Fact]
    public void SnakeCamelFor_EncodesNamesThatDoNotRoundTrip()
    {
        var mapper = ColumnMapper.SnakeCamelFor(["html_parser", "id"]);
        Assert.Equal("htmlParser", mapper.Decode("html_parser"));
        Assert.Equal("html_parser", mapper.Encode("htmlParser"));
    }

    private sealed class FakeVisibility : IRuntimeVisibility
    {
        private Action<RuntimeVisibilityState>? _onChange;

        public RuntimeVisibilityState CurrentState { get; private set; }

        public void Set(RuntimeVisibilityState state)
        {
            CurrentState = state;
            _onChange?.Invoke(state);
        }

        public IDisposable Subscribe(Action<RuntimeVisibilityState> onChange)
        {
            _onChange += onChange;
            return new Unsubscribe(() => _onChange -= onChange);
        }

        private sealed class Unsubscribe(Action action) : IDisposable
        {
            public void Dispose() => action();
        }
    }
}
