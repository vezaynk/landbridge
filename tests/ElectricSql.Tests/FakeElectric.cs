using System.Collections.Concurrent;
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

public sealed record CamelRunnerRow(Guid Id, string Label, int ActiveCount);

public sealed record TypedRow(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("seen_at")] DateTimeOffset SeenAt,
    [property: JsonPropertyName("meta")] Dictionary<string, int> Meta,
    [property: JsonPropertyName("scores")] int?[] Scores);

// Deliberately no NumberHandling.AllowReadingFromString: values must arrive typed from the parser.
[JsonSerializable(typeof(FakeRunnerRow))]
[JsonSerializable(typeof(FakeSessionRow))]
[JsonSerializable(typeof(TypedRow))]
internal partial class TestElectricJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(CamelRunnerRow))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class CamelJsonContext : JsonSerializerContext;

/// <summary>An in-memory Electric endpoint that records every request.</summary>
internal sealed class FakeElectric : IAsyncDisposable
{
    public const string RunnerSchema =
        """{"id":{"type":"uuid","not_null":true},"label":{"type":"text"},"status":{"type":"text"},"active_count":{"type":"int4"}}""";

    private readonly WebApplication _app;

    private FakeElectric(WebApplication app)
    {
        _app = app;
    }

    public ConcurrentQueue<HttpRequestSnapshot> Requests { get; } = new();

    public static async Task<FakeElectric> StartAsync(Func<HttpContext, int, Task> handler)
    {
        FakeElectric? fake = null;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        var count = 0;
        app.Map("/v1/shape", async ctx =>
        {
            var index = Interlocked.Increment(ref count) - 1;
            fake!.Requests.Enqueue(new HttpRequestSnapshot(
                ctx.Request.Method,
                ctx.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()),
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            await handler(ctx, index);
        });
        fake = new FakeElectric(app);
        await app.StartAsync();
        return fake;
    }

    public HttpClient CreateClient() => _app.GetTestClient();

    /// <summary>A handler that sends to this endpoint, for named HttpClients (IHttpClientFactory).</summary>
    public HttpMessageHandler CreateHandler() => _app.GetTestServer().CreateHandler();

    public ElectricClient CreateElectricClient(Action<ElectricClientOptions>? configure = null, TimeProvider? time = null)
    {
        var options = new ElectricClientOptions
        {
            BaseUri = new Uri("http://localhost"),
            Backoff = new BackoffOptions { InitialDelay = TimeSpan.FromMilliseconds(10), MaxDelay = TimeSpan.FromMilliseconds(50) },
        };
        configure?.Invoke(options);
        return new ElectricClient(CreateClient(), options, timeProvider: time);
    }

    public static async Task WriteJsonAsync(
        HttpContext ctx,
        string body,
        string handle = "h1",
        string offset = "0_0",
        string? cursor = null,
        string? schema = RunnerSchema)
    {
        ctx.Response.Headers["electric-handle"] = handle;
        ctx.Response.Headers["electric-offset"] = offset;
        if (cursor is not null)
        {
            ctx.Response.Headers["electric-cursor"] = cursor;
        }

        if (schema is not null)
        {
            ctx.Response.Headers["electric-schema"] = schema;
        }

        // Like Electric, flag responses that end with up-to-date; clients use it to stop prefetching.
        if (body.Contains("\"control\":\"up-to-date\"", StringComparison.Ordinal))
        {
            ctx.Response.Headers["electric-up-to-date"] = "";
        }

        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(body);
    }

    public static async Task HangAsync(HttpContext ctx)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public static string Insert(string key, Guid id, string label, string status = "idle", int active = 0) =>
        $$$"""{"key":"{{{key}}}","headers":{"operation":"insert"},"value":{"id":"{{{id}}}","label":"{{{label}}}","status":"{{{status}}}","active_count":"{{{active}}}"}}""";

    public const string UpToDate = """{"headers":{"control":"up-to-date"}}""";

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

internal sealed record HttpRequestSnapshot(string Method, Dictionary<string, string> Query, Dictionary<string, string> Headers)
{
    public string? this[string name] => Query.TryGetValue(name, out var v) ? v : null;
}

internal static class TestExtensions
{
    public static async Task<ShapeState<TRow>> NextStateAsync<TRow>(this Shape<TRow> shape, Func<ShapeState<TRow>, bool> predicate, int timeoutMs = 5000)
    {
        var tcs = new TaskCompletionSource<ShapeState<TRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = shape.Subscribe(s =>
        {
            if (predicate(s))
            {
                tcs.TrySetResult(s);
            }
        });
        return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    /// <summary>Advances a fake clock in one-second steps, as real time passes, so it never looks like a sleep/wake jump.</summary>
    public static void Step(this Microsoft.Extensions.Time.Testing.FakeTimeProvider time, TimeSpan total)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < total; elapsed += TimeSpan.FromSeconds(1))
        {
            time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(10);
        }
    }
}
