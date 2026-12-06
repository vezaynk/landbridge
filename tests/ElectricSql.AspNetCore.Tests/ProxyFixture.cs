using System.Collections.Concurrent;
using System.Security.Claims;
using ElectricSql.Internal;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ElectricSql.AspNetCore.Tests;

/// <summary>A proxy app (TestServer) in front of a <see cref="FakeElectric"/>. The browser's user comes from an <c>X-User</c> header.</summary>
internal sealed class ProxyFixture : IAsyncDisposable
{
    public const string Secret = "s3cret-value";
    public const string Path = "/electric/v1/shape";

    private readonly WebApplication _app;

    private ProxyFixture(WebApplication app, FakeElectric electric, CapturingLoggerProvider logs)
    {
        _app = app;
        Electric = electric;
        Logs = logs;
    }

    public FakeElectric Electric { get; }

    public CapturingLoggerProvider Logs { get; }

    public static async Task<ProxyFixture> StartAsync(
        Action<ElectricShapeAllowList> shapes,
        Func<HttpContext, int, Task>? electric = null,
        Action<ElectricShapeProxyOptions>? proxy = null,
        Action<ElectricClientOptions>? upstream = null,
        Func<HttpMessageHandler>? upstreamHandler = null)
    {
        var fake = await FakeElectric.StartAsync(electric ?? DefaultElectricAsync);
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddElectricSql(o =>
            {
                o.BaseUri = new Uri("http://localhost");
                o.Secret = Secret;
                upstream?.Invoke(o);
            })
            .ConfigurePrimaryHttpMessageHandler(upstreamHandler ?? fake.CreateHandler);
        builder.Services.AddElectricShapeProxy(proxy);
        var app = builder.Build();
        app.Use((context, next) =>
        {
            if (context.Request.Headers["X-User"] is { Count: > 0 } user)
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test"));
            }

            return next(context);
        });
        app.MapElectricShapes(Path, shapes);
        await app.StartAsync();
        return new ProxyFixture(app, fake, logs);
    }

    /// <summary>Electric: an empty up-to-date snapshot with CDN-style caching; live requests hang.</summary>
    public static async Task DefaultElectricAsync(HttpContext context, int index)
    {
        if (context.Request.Query["live"] == "true")
        {
            await FakeElectric.HangAsync(context);
            return;
        }

        context.Response.Headers.CacheControl = "public, max-age=60, s-maxage=60, stale-while-revalidate=300";
        context.Response.Headers.ETag = "\"h1:-1:0_0\"";
        context.Response.Headers.AccessControlAllowOrigin = "*";
        context.Response.Headers.SetCookie = "upstream=1";
        context.Response.Headers.Vary = "Accept-Encoding";
        await FakeElectric.WriteJsonAsync(context, $"[{FakeElectric.UpToDate}]");
    }

    public HttpClient Browser(string? user = "alice")
    {
        var client = _app.GetTestClient();
        if (user is not null)
        {
            client.DefaultRequestHeaders.Add("X-User", user);
        }

        return client;
    }

    /// <summary>Sends a GET with <paramref name="rawQuery"/> exactly as given (HttpClient would re-escape a stray <c>%</c>).</summary>
    public Task<HttpContext> SendRawAsync(string path, string rawQuery, string user = "alice") =>
        _app.GetTestServer().SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(rawQuery);
            context.Request.Headers["X-User"] = user;
        });

    /// <summary>A .NET client pointed at the proxy, like a WebAssembly app (no secret).</summary>
    public ElectricClient BrowserClient(string? user = "alice") => new(Browser(user), new ElectricClientOptions
    {
        BaseUri = new Uri("http://localhost"),
        ShapePath = "electric/v1/shape",
        Backoff = new BackoffOptions { InitialDelay = TimeSpan.FromMilliseconds(10), MaxDelay = TimeSpan.FromMilliseconds(50), MaxRetries = 0 },
    });

    /// <summary>A server-side client talking to Electric directly with the secret, like prerendering.</summary>
    public ElectricClient ServerClient(Action<ElectricClientOptions>? configure = null) =>
        Electric.CreateElectricClient(o =>
        {
            o.Secret = Secret;
            configure?.Invoke(o);
        });

    /// <summary>The query the .NET client sends for <paramref name="definition"/>, plus <paramref name="extra"/>.</summary>
    public static string Query(ShapeStreamOptions definition, params (string Key, string Value)[] extra)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal);
        ShapeRequestBuilder.AddDefinition(query, definition);
        ShapeRequestBuilder.AddLog(query, definition);
        query["offset"] = "-1";
        foreach (var (key, value) in extra)
        {
            query[key] = value;
        }

        return $"{Path}?{ElectricSql.Internal.QueryString.Build(query)}";
    }

    /// <summary>Upstream requests that weren't live polls, oldest first.</summary>
    public List<HttpRequestSnapshot> UpstreamInitialRequests() =>
        [.. Electric.Requests.Where(r => r["live"] != "true")];

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await Electric.DisposeAsync();
    }
}

internal sealed record LogEntry(LogLevel Level, string Category, string Message, Exception? Exception);

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Entries.Enqueue(new LogEntry(logLevel, category, formatter(state, exception), exception));
    }
}
