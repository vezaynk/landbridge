using Microsoft.Extensions.Logging;

namespace ElectricSql.Internal;

internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Debug, "Shape {Table}: request {Url}")]
    public static partial void Request(ILogger logger, string? table, Uri url);

    [LoggerMessage(2, LogLevel.Warning, "Shape {Table}: transient failure (attempt {Attempt}); retrying in {DelayMs}ms")]
    public static partial void TransientFailure(ILogger logger, Exception exception, string? table, int attempt, long delayMs);

    [LoggerMessage(3, LogLevel.Information, "Shape {Table}: shape rotated (409/must-refetch); refetching with handle {Handle}")]
    public static partial void MustRefetch(ILogger logger, string? table, string? handle);

    [LoggerMessage(4, LogLevel.Warning, "Shape {Table}: error handler requested a retry (consecutive retry {Retry})")]
    public static partial void ErrorHandlerRetry(ILogger logger, Exception exception, string? table, int retry);

    [LoggerMessage(5, LogLevel.Error, "Shape {Table}: stream stopped")]
    public static partial void Stopped(ILogger logger, Exception exception, string? table);

    [LoggerMessage(6, LogLevel.Error, "Shape {Table}: a subscriber threw; the stream continues")]
    public static partial void SubscriberFailed(ILogger logger, Exception exception, string? table);

    [LoggerMessage(7, LogLevel.Warning, "Shape {Table}: SSE connections keep closing immediately; falling back to long polling. Proxies must stream SSE responses without buffering")]
    public static partial void SseFallback(ILogger logger, string? table);

    [LoggerMessage(8, LogLevel.Warning, "Shape {Table}: received stale cached response for expired handle {Handle}; retrying with a cache buster (attempt {Attempt}). Check that the proxy/CDN includes all query parameters in its cache key")]
    public static partial void StaleResponse(ILogger logger, string? table, string handle, int attempt);

    [LoggerMessage(9, LogLevel.Warning, "Shape {Table}: request loop is not making progress at offset {Offset}; resetting the shape")]
    public static partial void FastLoop(ILogger logger, string? table, string offset);

    [LoggerMessage(10, LogLevel.Error, "Shape {Table}: the error handler threw")]
    public static partial void ErrorHandlerFailed(ILogger logger, Exception exception, string? table);

    [LoggerMessage(11, LogLevel.Warning, "Shape {Table}: the error handler kept retrying without resolving the error; giving up after {Retries} retries")]
    public static partial void ErrorRetriesExhausted(ILogger logger, string? table, int retries);

    [LoggerMessage(12, LogLevel.Debug, "Shape {Table}: prefetching {Url}")]
    public static partial void Prefetch(ILogger logger, string? table, Uri url);

    [LoggerMessage(13, LogLevel.Information, "Shape {Table}: system wake detected; reconnecting")]
    public static partial void WakeDetected(ILogger logger, string? table);

    [LoggerMessage(14, LogLevel.Warning, "Shape {Table}: received 409 without an electric-handle header. A proxy or CDN is likely stripping required headers")]
    public static partial void ConflictWithoutHandle(ILogger logger, string? table);

    [LoggerMessage(15, LogLevel.Warning, "Using HTTP (not HTTPS) typically limits browsers to ~6 concurrent connections per origin under HTTP/1.1, which can stall apps with several shapes. Use HTTPS for HTTP/2. See https://electric-sql.com/r/electric-http2")]
    public static partial void HttpInBrowser(ILogger logger);

    [LoggerMessage(16, LogLevel.Error, "Shape {Table}: the self-healing refetch still received expired handle {Handle}; failing with 502. Include all query parameters (especially 'handle' and 'offset') in the proxy/CDN cache key")]
    public static partial void StaleAfterSelfHeal(ILogger logger, string? table, string handle);

    [LoggerMessage(17, LogLevel.Warning, "Shape of {RowType}: skipping row {Key}, which could not be deserialized")]
    public static partial void RowSkipped(ILogger logger, Exception exception, string rowType, string key);

    [LoggerMessage(18, LogLevel.Warning, "Shape of {RowType}: re-requesting a subset snapshot after the shape was rotated failed")]
    public static partial void SnapshotReexecuteFailed(ILogger logger, Exception exception, string rowType);
}
