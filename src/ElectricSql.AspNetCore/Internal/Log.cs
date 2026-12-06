using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace ElectricSql.AspNetCore.Internal;

/// <summary>Proxy logs. Values of <c>where</c> parameters and user identifiers are never logged above Debug; URLs are redacted.</summary>
internal static partial class Log
{
    public const string Category = "ElectricSql.AspNetCore.ShapeProxy";

    [LoggerMessage(1, LogLevel.Debug, "Shape '{Shape}' (live: {Live}) finished with {Status} in {ElapsedMs:0.0} ms.")]
    public static partial void RequestCompleted(ILogger logger, string shape, bool live, int status, double elapsedMs);

    [LoggerMessage(2, LogLevel.Information, "Shape request denied ({Reason}); shape: '{Shape}'.")]
    public static partial void Denied(ILogger logger, string reason, string? shape);

    [LoggerMessage(3, LogLevel.Warning, "The browser's definition of shape '{Shape}' differs from the server's in: {Keys}. Rejected (403).")]
    public static partial void DefinitionMismatch(ILogger logger, string shape, string keys);

    [LoggerMessage(4, LogLevel.Error, "The shape factory for '{Shape}' threw.")]
    public static partial void FactoryFailed(ILogger logger, string shape, Exception exception);

    [LoggerMessage(5, LogLevel.Error, "Shape '{Shape}' can't be served: {Reason}")]
    public static partial void InvalidDefinition(ILogger logger, string shape, string reason);

    // Warning and Error messages name the shape and the upstream path only: the query carries where and params values
    // (often user identifiers). The full (redacted) URL is logged at Debug by UpstreamRequest.
    [LoggerMessage(6, LogLevel.Error, "Electric rejected the proxy's credentials with {Status} for shape '{Shape}' ({Path}). Check ElectricClientOptions.Secret.")]
    public static partial void UpstreamRejected(ILogger logger, int status, string shape, string path);

    [LoggerMessage(7, LogLevel.Error, "Electric request for shape '{Shape}' ({Path}) failed.")]
    public static partial void UpstreamFailed(ILogger logger, string shape, string path, Exception exception);

    [LoggerMessage(8, LogLevel.Warning, "Electric did not respond for shape '{Shape}' ({Path}) within {Timeout}.")]
    public static partial void UpstreamTimedOut(ILogger logger, string shape, string path, TimeSpan timeout);

    [LoggerMessage(9, LogLevel.Debug, "The client disconnected from shape '{Shape}'.")]
    public static partial void ClientDisconnected(ILogger logger, string shape);

    [LoggerMessage(10, LogLevel.Debug, "Dropped browser parameter '{Name}'.")]
    public static partial void DroppedParameter(ILogger logger, string name);

    [LoggerMessage(11, LogLevel.Warning, "Streaming shape '{Shape}' from {Path} stopped: {Reason}. The response was aborted.")]
    public static partial void StreamAborted(ILogger logger, string shape, string path, string reason);

    [LoggerMessage(12, LogLevel.Error, "The proxy's upstream ElectricClientOptions are invalid: {Reason}")]
    public static partial void InvalidUpstream(ILogger logger, string reason);

    [LoggerMessage(13, LogLevel.Debug, "Sending shape '{Shape}' to {Url}.")]
    public static partial void UpstreamRequest(ILogger logger, string shape, Uri url);
}

/// <summary>Traces and metrics, under the name <c>ElectricSql.AspNetCore</c>.</summary>
internal static class ProxyTelemetry
{
    public const string Name = "ElectricSql.AspNetCore";

    public static readonly ActivitySource Source = new(Name);

    private static readonly Meter Meter = new(Name);

    public static readonly Counter<long> Requests = Meter.CreateCounter<long>("electric.proxy.requests", description: "Shape proxy requests.");

    public static readonly UpDownCounter<long> ActiveLiveRequests = Meter.CreateUpDownCounter<long>(
        "electric.proxy.active_live_requests", description: "Live (long-poll or SSE) shape requests in progress.");

    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "electric.proxy.request.duration", unit: "s", description: "Shape proxy request duration.");
}
