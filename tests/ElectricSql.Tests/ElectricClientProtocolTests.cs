using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace ElectricSql.Tests;

public sealed record FakeRunnerRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("active_count")] int ActiveCount);

public sealed record FakeSessionRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("title")] string Title);

[JsonSerializable(typeof(FakeRunnerRow))]
[JsonSerializable(typeof(FakeSessionRow))]
[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowReadingFromString)]
internal partial class TestElectricJsonContext : JsonSerializerContext;

public sealed class ElectricClientProtocolTests
{
    [Fact]
    public async Task InitialSync_BuffersUntilUpToDate_AndMergesPartialSseUpdates()
    {
        var r1 = Guid.CreateVersion7();
        var r2 = Guid.CreateVersion7();
        var sseEvents = new Subject<string>();
        int initialSyncCalls = 0;

        await using var server = await StartFakeElectricAsync(async ctx =>
        {
            var offset = ctx.Request.Query["offset"].ToString();
            var liveSse = ctx.Request.Query["live_sse"] == "true";

            if (!liveSse)
            {
                Interlocked.Increment(ref initialSyncCalls);
                if (offset == "-1")
                {
                    // Page 1: NOT yet up-to-date! Subscribers must not see r1 alone.
                    ctx.Response.Headers["electric-handle"] = "h-1";
                    ctx.Response.Headers["electric-offset"] = "0_0";
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync($$$"""
                        [
                          {"offset":"0_0","key":"r1","headers":{"operation":"insert"},"value":{"id":"{{{r1}}}","label":"alpha","status":"idle","active_count":"1"}}
                        ]
                        """);
                    return;
                }

                // Page 2: second row + up-to-date control message.
                ctx.Response.Headers["electric-handle"] = "h-1";
                ctx.Response.Headers["electric-offset"] = "0_1";
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$"""
                    [
                      {"offset":"0_1","key":"r2","headers":{"operation":"insert"},"value":{"id":"{{{r2}}}","label":"beta","status":"idle","active_count":"0"}},
                      {"headers":{"control":"up-to-date"}}
                    ]
                    """);
                return;
            }

            ctx.Response.Headers["electric-handle"] = "h-1";
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ctx.RequestAborted.Register(() => tcs.TrySetResult());
            using var sub = sseEvents.Subscribe(async payload =>
            {
                await ctx.Response.WriteAsync($"data: {payload}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            });

            await tcs.Task;
        });

        using var client = new ElectricClient(
            server.GetTestClient(),
            new ElectricOptions { BaseUri = new Uri("http://localhost"), IdleLinger = TimeSpan.Zero });

        var emissions = new ConcurrentQueue<ImmutableDictionary<Guid, FakeRunnerRow>>();
        var firstSnapshot = new TaskCompletionSource<ImmutableDictionary<Guid, FakeRunnerRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSnapshot = new TaskCompletionSource<ImmutableDictionary<Guid, FakeRunnerRow>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var shape = client.Shape(
            new ShapeDefinition("runners"),
            r => r.Id,
            TestElectricJsonContext.Default.FakeRunnerRow);

        using var sub1 = shape.Subscribe(dict =>
        {
            emissions.Enqueue(dict);
            if (!firstSnapshot.Task.IsCompleted)
            {
                firstSnapshot.TrySetResult(dict);
            }
            else if (!secondSnapshot.Task.IsCompleted)
            {
                secondSnapshot.TrySetResult(dict);
            }
        });

        var snap1 = await firstSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, snap1.Count);
        Assert.Equal("alpha", snap1[r1].Label);
        Assert.Equal(1, snap1[r1].ActiveCount);
        Assert.Equal("beta", snap1[r2].Label);
        Assert.Equal(2, initialSyncCalls);

        // Wait briefly to ensure live SSE connection is open, then send a partial update + delete in ONE transaction.
        await Task.Delay(100);
        sseEvents.OnNext("""{"offset":"1_0","key":"r1","headers":{"operation":"update"},"value":{"status":"busy","active_count":"3"}}""");
        // Still no emission before up-to-date!
        Assert.Single(emissions);

        sseEvents.OnNext("""{"offset":"1_1","key":"r2","headers":{"operation":"delete"}}""");
        sseEvents.OnNext("""{"headers":{"control":"up-to-date"}}""");

        var snap2 = await secondSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(snap2);
        Assert.Equal("alpha", snap2[r1].Label); // Preserved from initial insert via partial merge!
        Assert.Equal("busy", snap2[r1].Status);
        Assert.Equal(3, snap2[r1].ActiveCount);
    }

    [Fact]
    public async Task SharedRefCount_DeduplicatesStreams_AndMustRefetchRecoversTransparently()
    {
        var idA = Guid.CreateVersion7();
        var idB = Guid.CreateVersion7();
        int generation = 1;
        int liveConnectionsOpened = 0;
        var sseEvents = new Subject<string>();

        await using var server = await StartFakeElectricAsync(async ctx =>
        {
            var liveSse = ctx.Request.Query["live_sse"] == "true";
            if (!liveSse)
            {
                var currentId = generation == 1 ? idA : idB;
                var currentLabel = generation == 1 ? "gen-1" : "gen-2";
                ctx.Response.Headers["electric-handle"] = $"h-{generation}";
                ctx.Response.Headers["electric-offset"] = "0_0";
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$"""
                    [
                      {"offset":"0_0","key":"k","headers":{"operation":"insert"},"value":{"id":"{{{currentId}}}","label":"{{{currentLabel}}}","status":"idle","active_count":0}},
                      {"headers":{"control":"up-to-date"}}
                    ]
                    """);
                return;
            }

            Interlocked.Increment(ref liveConnectionsOpened);
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ctx.RequestAborted.Register(() => tcs.TrySetResult());
            using var sub = sseEvents.Subscribe(async payload =>
            {
                await ctx.Response.WriteAsync($"data: {payload}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            });

            await tcs.Task;
        });

        using var client = new ElectricClient(
            server.GetTestClient(),
            new ElectricOptions { BaseUri = new Uri("http://localhost"), IdleLinger = TimeSpan.Zero });

        var query = client.Shape(
            new ShapeDefinition("runners", Where: "status = 'idle'"),
            r => r.Id,
            TestElectricJsonContext.Default.FakeRunnerRow);

        var gen2Observed = new TaskCompletionSource<ImmutableDictionary<Guid, FakeRunnerRow>>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Two subscribers to the identical shape share one underlying HTTP SSE stream.
        using var subA = query.Subscribe(dict =>
        {
            if (dict.ContainsKey(idB))
            {
                gen2Observed.TrySetResult(dict);
            }
        });
        var initialB = await query.FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(initialB.ContainsKey(idA));

        await Task.Delay(100);
        Assert.Equal(1, liveConnectionsOpened);

        // Trigger must-refetch -> switches to generation 2 without breaking subA!
        generation = 2;
        sseEvents.OnNext("""{"headers":{"control":"must-refetch"}}""");

        var afterRefetch = await gen2Observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(afterRefetch.ContainsKey(idA));
        Assert.Equal("gen-2", afterRefetch[idB].Label);
    }

    [Fact]
    public async Task ReactiveCombineLatestJoin_ProjectsAcrossShapes()
    {
        var runnerId = Guid.CreateVersion7();
        var sessionId = Guid.CreateVersion7();

        await using var server = await StartFakeElectricAsync(async ctx =>
        {
            var table = ctx.Request.Query["table"].ToString();
            var liveSse = ctx.Request.Query["live_sse"] == "true";

            if (liveSse)
            {
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                return;
            }

            ctx.Response.Headers["electric-handle"] = $"h-{table}";
            ctx.Response.Headers["electric-offset"] = "0_0";
            ctx.Response.ContentType = "application/json";

            if (table == "runners")
            {
                await ctx.Response.WriteAsync($$$"""
                    [
                      {"offset":"0_0","key":"r1","headers":{"operation":"insert"},"value":{"id":"{{{runnerId}}}","label":"mac-mini","status":"busy","active_count":1}},
                      {"headers":{"control":"up-to-date"}}
                    ]
                    """);
            }
            else
            {
                await ctx.Response.WriteAsync($$$"""
                    [
                      {"offset":"0_0","key":"s1","headers":{"operation":"insert"},"value":{"id":"{{{sessionId}}}","runner_id":"{{{runnerId}}}","title":"Build v2"}},
                      {"headers":{"control":"up-to-date"}}
                    ]
                    """);
            }
        });

        using var client = new ElectricClient(
            server.GetTestClient(),
            new ElectricOptions { BaseUri = new Uri("http://localhost"), IdleLinger = TimeSpan.Zero });

        var joined = client.Shape(new ShapeDefinition("runners"), r => r.Id, TestElectricJsonContext.Default.FakeRunnerRow)
            .CombineLatest(
                client.Shape(new ShapeDefinition("sessions"), s => s.Id, TestElectricJsonContext.Default.FakeSessionRow),
                (runners, sessions) => runners.Values
                    .Select(r => (Runner: r, Sessions: sessions.Values.Where(s => s.RunnerId == r.Id).ToList()))
                    .ToList());

        var result = await joined.FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var item = Assert.Single(result);
        Assert.Equal("mac-mini", item.Runner.Label);
        Assert.Equal("Build v2", Assert.Single(item.Sessions).Title);
    }

    private static async Task<WebApplication> StartFakeElectricAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Map("/v1/shape", handler);
        await app.StartAsync();
        return app;
    }
}
