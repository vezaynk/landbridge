using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace LiveSet.Tests;

/// <summary>Captures LiveSet's log entries, which are written from the thread pool.</summary>
internal sealed class LogCapture : ILoggerProvider, ILogger
{
    private readonly Channel<(LogLevel Level, string Message, Exception? Error)> _entries =
        Channel.CreateUnbounded<(LogLevel, string, Exception?)>();

    public bool Throw { get; set; }

    public async Task<(LogLevel Level, string Message, Exception? Error)> NextAsync() =>
        await _entries.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

    public async Task AssertNoMoreAsync()
    {
        await Task.Delay(150);
        Assert.False(_entries.Reader.TryRead(out var entry), entry.Message);
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        _entries.Writer.TryWrite((logLevel, formatter(state, exception), exception));
        if (Throw)
        {
            throw new InvalidOperationException("This provider is broken.");
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>A request that a real <see cref="HttpClient.Timeout"/> ends: its exception carries a cancelled token.</summary>
internal static class TimedOutRequest
{
    public static async Task SendAsync()
    {
        using var http = new HttpClient(new Hangs()) { Timeout = TimeSpan.FromMilliseconds(20) };
        using var response = await http.GetAsync(new Uri("http://localhost/"));
    }

    private sealed class Hangs : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("not reached");
        }
    }
}
